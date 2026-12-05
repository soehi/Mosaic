package app.mosaic.tasks

import android.content.Context
import android.util.Log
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
import app.mosaic.tasks.core.sync.SyncOutcome
import app.mosaic.tasks.core.sync.SyncRunner
import app.mosaic.tasks.prefs.AppPreferences
import app.mosaic.tasks.prefs.UiPreferences
import app.mosaic.tasks.sync.PeriodicSyncPolicy
import app.mosaic.tasks.sync.PeriodicSyncTarget
import app.mosaic.tasks.sync.PeriodicSyncWorker
import app.mosaic.tasks.ui.tasks.AttachmentDownloads
import app.mosaic.tasks.widget.TaskWidgets
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext

class AccountCache(
    val account: SessionAccount,
    val database: MosaicDatabase,
    val repository: TaskRepository,
    val writer: TaskWriter,
    val outbox: OutboxDao,
    val syncRunner: SyncRunner,
    val attachments: AttachmentService,
    /**
     * 与 [SyncRunner]、附件上传/下载共用同一把锁；清理本地数据也在此锁内执行，
     * 因此清理与在途同步、上传、下载全部串行，清库/删目录之后不会有旧写入回填。
     */
    val syncGate: Mutex,
)

/**
 * 一次“清除本地数据”的结果，供界面如实告知成功与失败：
 * [failedPaths] 非空表示有下载文件删不掉；[rebootstrap] 为 null 时未做重新引导
 * （退出登录路径）；[rebootstrapError] 非空表示引导过程抛了异常本身。
 */
data class LocalDataClearResult(
    val deletedFiles: Int,
    val failedPaths: List<String>,
    val signedOut: Boolean,
    val rebootstrap: SyncOutcome?,
    val rebootstrapError: String?,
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
        // 上传、下载与同步共用同一把锁：保证 PUT mirror 与推送 payload 互斥，
        // 也让“清理本地数据”与在途同步/下载串行，不会在清库/删目录后又被回填。
        val syncGate = Mutex()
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
            database = database,
            repository = TaskRepository(database),
            writer = writer,
            outbox = database.outboxDao(),
            syncRunner = SyncRunner(coordinator = coordinator, mutex = syncGate),
            attachments = attachments,
            syncGate = syncGate,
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

    /**
     * 清除 [account] 的本地数据并保留其会话，清理后立即做一次快照引导拉取。
     * 范围仅当前账号：Room 库按账号分文件，已下载附件按账号摘要分目录；
     * 其他账号、主题/动态取色/语言/关于页等全局设置与令牌都不动。
     * 单文件删除失败或引导异常不静默，随结果返回给界面。
     */
    suspend fun clearLocalData(account: SessionAccount): LocalDataClearResult {
        val cache = cacheFor(account)
        // 持锁完成「删除下载目录 + 清库」：与 SyncRunner、上传、下载共用同一把锁，
        // 在途同步/下载要么先跑完再被清掉，要么在清理后才启动（则读到空库）。
        // 引导需重新进入 SyncRunner，故放到锁外，避免同一协程重入同一把锁而死锁。
        val files = clearAccountLocalData(cache, account)
        // 先让任务列表看到空库，再跑引导：清空的 sync_state 必然触发快照重建。
        refreshTaskWidget()
        var rebootstrap: SyncOutcome? = null
        var rebootstrapError: String? = null
        try {
            rebootstrap = cache.syncRunner.run()
        } catch (e: CancellationException) {
            throw e
        } catch (e: Throwable) {
            rebootstrapError = e.message?.takeIf { it.isNotBlank() } ?: e::class.java.simpleName
            Log.w(TAG, "清理后重新引导失败", e)
        }
        refreshTaskWidget()
        return LocalDataClearResult(
            deletedFiles = files.deletedFiles,
            failedPaths = files.failedPaths,
            signedOut = false,
            rebootstrap = rebootstrap,
            rebootstrapError = rebootstrapError,
        )
    }

    /**
     * 清除 [account] 的本地数据后退出登录：清理范围同上，随后走既有会话退出流程清令牌。
     * 同一时刻只保留一个活动会话，退出只对匹配账号生效，不误清其他账号的令牌。
     */
    suspend fun clearLocalDataAndSignOut(account: SessionAccount): LocalDataClearResult {
        val cache = cacheFor(account)
        val files = clearAccountLocalData(cache, account)
        refreshTaskWidget()
        session.signOut(account)
        refreshTaskWidget()
        return LocalDataClearResult(
            deletedFiles = files.deletedFiles,
            failedPaths = files.failedPaths,
            signedOut = session.state.value !is SessionState.Active,
            rebootstrap = null,
            rebootstrapError = null,
        )
    }

    /**
     * 在 [AccountCache.syncGate] 内清除 [account] 自己的下载目录与库，并与在途同步/上传/下载互斥。
     *
     * 顺序为「删下载目录 → 清库」：先删目录，使界面观察到“库已空”时目录必已删除，
     * 不再出现“任务已清空但下载文件还在”的中间态；整个块持锁，[SyncRunner.run] 与
     * [AttachmentService.download] 都无法在清理后写回。删除文件放在 [Dispatchers.IO]。
     */
    private suspend fun clearAccountLocalData(
        cache: AccountCache,
        account: SessionAccount,
    ): AttachmentDownloads.Outcome = cache.syncGate.withLock {
        val outcome = withContext(Dispatchers.IO) { AttachmentDownloads.clear(appContext, account) }
        if (outcome.failedPaths.isNotEmpty()) {
            Log.w(TAG, "下载附件未能全部删除: " + outcome.failedPaths.joinToString())
        }
        cache.repository.clearLocalData()
        outcome
    }

    /** 会话或任务数据变化后刷新桌面小组件；没有绑定的组件时立即返回。 */
    fun refreshTaskWidget() {
        TaskWidgets.refresh(appContext)
    }

    private companion object {
        const val TAG = "MosaicLocalData"
    }
}
