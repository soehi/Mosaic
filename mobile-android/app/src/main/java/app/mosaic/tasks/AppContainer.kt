package app.mosaic.tasks

import android.content.Context
import app.mosaic.tasks.core.auth.DeviceIdentity
import app.mosaic.tasks.core.auth.KeystoreTokenStore
import app.mosaic.tasks.core.auth.SessionAccount
import app.mosaic.tasks.core.auth.SessionManager
import app.mosaic.tasks.core.auth.SessionState
import app.mosaic.tasks.core.config.ServerConfiguration
import app.mosaic.tasks.core.data.AttachmentService
import app.mosaic.tasks.core.data.RoomOutboxStore
import app.mosaic.tasks.core.data.RoomSyncStore
import app.mosaic.tasks.core.data.SessionAttachmentTransport
import app.mosaic.tasks.core.data.TaskRepository
import app.mosaic.tasks.core.data.TaskWriter
import app.mosaic.tasks.core.data.db.MosaicDatabase
import app.mosaic.tasks.core.data.db.OutboxDao
import app.mosaic.tasks.core.network.MosaicApi
import app.mosaic.tasks.core.network.MosaicApiFactory
import app.mosaic.tasks.core.sync.SyncCoordinator
import app.mosaic.tasks.core.sync.SyncRunner
import app.mosaic.tasks.prefs.AppPreferences
import app.mosaic.tasks.prefs.UiPreferences
import app.mosaic.tasks.sync.PeriodicSyncPolicy
import app.mosaic.tasks.sync.PeriodicSyncTarget
import app.mosaic.tasks.sync.PeriodicSyncWorker
import app.mosaic.tasks.widget.TaskWidgets
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.launch

class AccountCache(
    val account: SessionAccount,
    val repository: TaskRepository,
    val writer: TaskWriter,
    val outbox: OutboxDao,
    val syncRunner: SyncRunner,
    val attachments: AttachmentService,
)

/**
 * M1 的手工依赖装配。计划中的 Hilt 拆分为后续工作，这里保持构造顺序显式：
 * preferences → 网络/身份 → 会话 → Room → 同步。
 */
class AppContainer(context: Context) {
    private val appContext = context.applicationContext
    private val apiFactory = MosaicApiFactory()

    val preferences = AppPreferences(appContext)
    val deviceIdentity = DeviceIdentity(appContext, "android-${BuildConfig.VERSION_NAME}")
    val tokenStore = KeystoreTokenStore(appContext)

    fun apiFor(config: ServerConfiguration): MosaicApi = apiFactory.create(config)

    val session = SessionManager(
        tokenStore = tokenStore,
        deviceIdentity = deviceIdentity,
        apiFactory = ::apiFor,
    )

    private val accountCaches = mutableMapOf<SessionAccount, AccountCache>()

    @Synchronized
    fun cacheFor(account: SessionAccount): AccountCache = accountCaches.getOrPut(account) {
        val database = MosaicDatabase.build(appContext, account)
        val writer = TaskWriter(database, deviceIdentity.deviceId)
        // 上传与同步共用同一把锁：保证 PUT mirror 与推送 payload 互斥。
        val syncGate = kotlinx.coroutines.sync.Mutex()
        val attachments = AttachmentService(
            context = appContext,
            database = database,
            writer = writer,
            transport = SessionAttachmentTransport(session, account),
            account = account,
            gate = syncGate,
        )
        // 单项对账与前台同步共用 syncGate：冲突后自动对账不会和同步并发写回。
        val coordinator = SyncCoordinator(
            session = session,
            account = account,
            store = RoomSyncStore(database),
            deviceIdentity = deviceIdentity,
            outboxStore = RoomOutboxStore(database),
            // 在同步锁内补齐“PUT 成功但引用未落库”的附件，再推送任务命令。
            recoverAttachments = { attachments.recoverPending() },
            gate = syncGate,
        )
        AccountCache(
            account = account,
            repository = TaskRepository(database),
            writer = writer,
            outbox = database.outboxDao(),
            syncRunner = SyncRunner(coordinator = coordinator, mutex = syncGate),
            attachments = attachments,
        )
    }

    private val applicationScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val periodicSyncLock = Any()
    private var scheduledSync: PeriodicSyncTarget? = null
    private var periodicSyncReady = false

    /** 启动恢复只做一次：读 Keystore、按需刷新、`/auth/me` 校验（离线时保留本地会话）。 */
    fun start() {
        applicationScope.launch {
            session.restore(preferences.lastServer)
            refreshTaskWidget()
        }
        applicationScope.launch {
            combine(session.state, preferences.state) { state, prefs -> state to prefs }
                .collect { (state, prefs) ->
                    // 恢复完成前不碰周期任务；恢复后由状态机的真实结果决定调度或取消。
                    if (state !is SessionState.Initializing) {
                        reconcilePeriodicSync(state, prefs)
                    }
                }
        }
    }

    /**
     * 周期同步的唯一调度点：
     * - 自动模式且已登录 → 以当前账号/周期/仅 Wi-Fi 更新唯一周期任务；
     * - 仅手动、退出登录、会话过期或切换账号 → 取消旧任务。
     * [scheduledSync] 记录上次写入的目标，避免仅主题/语言变化时反复重建任务。
     */
    private fun reconcilePeriodicSync(state: SessionState, preferences: UiPreferences) {
        val target = PeriodicSyncPolicy.target(state, preferences)
        synchronized(periodicSyncLock) {
            if (periodicSyncReady && target == scheduledSync) return
            periodicSyncReady = true
            scheduledSync = target
            if (target == null) {
                PeriodicSyncWorker.cancel(appContext)
            } else {
                PeriodicSyncWorker.schedule(appContext, target)
            }
        }
    }

    /** 会话或任务数据变化后刷新桌面小组件；没有绑定的组件时立即返回。 */
    fun refreshTaskWidget() {
        TaskWidgets.refresh(appContext)
    }
}
