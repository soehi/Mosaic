package app.mosaic.tasks

import android.content.Context
import app.mosaic.tasks.core.auth.DeviceIdentity
import app.mosaic.tasks.core.auth.KeystoreTokenStore
import app.mosaic.tasks.core.auth.SessionAccount
import app.mosaic.tasks.core.auth.SessionManager
import app.mosaic.tasks.core.config.ServerConfiguration
import app.mosaic.tasks.core.data.RoomOutboxStore
import app.mosaic.tasks.core.data.RoomSyncStore
import app.mosaic.tasks.core.data.TaskRepository
import app.mosaic.tasks.core.data.TaskWriter
import app.mosaic.tasks.core.data.db.MosaicDatabase
import app.mosaic.tasks.core.data.db.OutboxDao
import app.mosaic.tasks.core.network.MosaicApi
import app.mosaic.tasks.core.network.MosaicApiFactory
import app.mosaic.tasks.core.sync.SyncCoordinator
import app.mosaic.tasks.core.sync.SyncRunner
import app.mosaic.tasks.prefs.AppPreferences
import app.mosaic.tasks.widget.TaskWidgets
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.launch

class AccountCache(
    val account: SessionAccount,
    val repository: TaskRepository,
    val writer: TaskWriter,
    val outbox: OutboxDao,
    val syncRunner: SyncRunner,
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
        AccountCache(
            account = account,
            repository = TaskRepository(database),
            writer = TaskWriter(database, deviceIdentity.deviceId),
            outbox = database.outboxDao(),
            syncRunner = SyncRunner(
                SyncCoordinator(
                    session = session,
                    account = account,
                    store = RoomSyncStore(database),
                    deviceIdentity = deviceIdentity,
                    outboxStore = RoomOutboxStore(database),
                ),
            ),
        )
    }

    private val applicationScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)

    /** 启动恢复只做一次：读 Keystore、按需刷新、`/auth/me` 校验（离线时保留本地会话）。 */
    fun start() {
        applicationScope.launch {
            session.restore(preferences.lastServer)
            refreshTaskWidget()
        }
    }

    /** 会话或任务数据变化后刷新桌面小组件；没有绑定的组件时立即返回。 */
    fun refreshTaskWidget() {
        TaskWidgets.refresh(appContext)
    }
}
