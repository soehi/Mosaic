package app.mosaic.tasks

import android.app.Activity
import android.app.Application
import android.content.Context
import android.os.Bundle
import android.util.Log
import app.mosaic.tasks.core.auth.DeviceIdentity
import app.mosaic.tasks.core.auth.KeystoreTokenStore
import app.mosaic.tasks.core.auth.SessionAccount
import app.mosaic.tasks.core.auth.SessionManager
import app.mosaic.tasks.core.auth.SessionState
import app.mosaic.tasks.core.auth.isLocal
import app.mosaic.tasks.core.config.ServerAddress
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
import app.mosaic.tasks.core.network.UpdateChecker
import app.mosaic.tasks.core.network.UpdatePrompt
import app.mosaic.tasks.core.sync.OkHttpSyncStreamTransport
import app.mosaic.tasks.core.sync.SessionSyncGateway
import app.mosaic.tasks.core.sync.SyncCoordinator
import app.mosaic.tasks.core.sync.SyncOutcome
import app.mosaic.tasks.core.sync.SyncRunner
import app.mosaic.tasks.core.sync.SyncStreamController
import app.mosaic.tasks.core.sync.SyncStreamTransport
import app.mosaic.tasks.core.wire.SyncCapabilitiesDto
import app.mosaic.tasks.prefs.AppPreferences
import app.mosaic.tasks.prefs.SyncMode
import app.mosaic.tasks.prefs.UiPreferences
import app.mosaic.tasks.sync.PeriodicSyncPolicy
import app.mosaic.tasks.sync.PeriodicSyncTarget
import app.mosaic.tasks.sync.PeriodicSyncWorker
import app.mosaic.tasks.ui.tasks.AttachmentDownloads
import app.mosaic.tasks.widget.TaskWidgets
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import java.util.concurrent.atomic.AtomicInteger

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

    /**
     * 前台判定：有 Activity 处于 started 即视为前台。用系统 Activity 生命周期回调计数，
     * 不新增进程生命周期依赖；配置变更引起的 stop/start 短暂归零最多推迟一个轮询窗口。
     */
    private val foregroundCount = AtomicInteger(0)

    init {
        (appContext as? Application)?.registerActivityLifecycleCallbacks(
            object : Application.ActivityLifecycleCallbacks {
                override fun onActivityStarted(activity: Activity) {
                    foregroundCount.incrementAndGet()
                }

                override fun onActivityStopped(activity: Activity) {
                    foregroundCount.decrementAndGet()
                }

                override fun onActivityCreated(activity: Activity, savedInstanceState: Bundle?) = Unit

                override fun onActivityResumed(activity: Activity) = Unit

                override fun onActivityPaused(activity: Activity) = Unit

                override fun onActivitySaveInstanceState(activity: Activity, outState: Bundle) = Unit

                override fun onActivityDestroyed(activity: Activity) = Unit
            },
        )
    }

    private fun isForeground(): Boolean = foregroundCount.get() > 0

    val preferences = AppPreferences(appContext)
    val deviceIdentity = DeviceIdentity(appContext, "android-${BuildConfig.VERSION_NAME}")
    val tokenStore = KeystoreTokenStore(appContext)

    fun apiFor(config: ServerConfiguration): MosaicApi = apiFactory.create(config)

    /**
     * 进程级更新检查器：以当前安装包的 versionCode/versionName 比较服务端
     * `GET /v1/updates/latest`。检查器自身记录“本进程已提示”，不需要持久化标记。
     * 连接/超时/非 200/解析失败都在检查器内静默忽略。
     */
    private val updateChecker = UpdateChecker(
        currentVersionCode = BuildConfig.VERSION_CODE,
        currentVersionName = BuildConfig.VERSION_NAME,
    ) { serverUrl ->
        ServerAddress.normalize(serverUrl)?.let { config -> apiFor(config).updateLatest() }
    }

    val session = SessionManager(
        tokenStore = tokenStore,
        deviceIdentity = deviceIdentity,
        apiFactory = ::apiFor,
        // 登录/注册/配对共用 adopt：接管服务端会话即离开本机模式。
        onServerSessionAdopted = { preferences.localMode = false },
    )

    private val accountCaches = mutableMapOf<SessionAccount, AccountCache>()

    @Synchronized
    fun cacheFor(account: SessionAccount): AccountCache = accountCaches.getOrPut(account) {
        val database = MosaicDatabase.build(appContext, account)
        // 本机账户不产生 outbox：任务变更只落 Room，不会触发推送或同步。
        val writer = TaskWriter(database, deviceIdentity.deviceId, enqueueOutbox = !account.isLocal)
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

    // 实时同步订阅（契约 sync.stream）：进程存活期间保持连接，进程被杀后由周期任务兜底。
    private val syncStreamLock = Any()
    private val syncStreamTransport: SyncStreamTransport = OkHttpSyncStreamTransport()
    private var syncStreamController: SyncStreamController? = null
    private var syncStreamJob: Job? = null

    /** 启动恢复：本机模式优先于 lastServer，且不读令牌、不访问网络。 */
    fun start() {
        applicationScope.launch {
            if (preferences.localMode) {
                session.enterLocalMode()
            } else {
                session.restore(preferences.lastServer)
            }
            refreshTaskWidget()
        }
        applicationScope.launch {
            combine(session.state, preferences.state) { state, prefs -> state to prefs }
                .collect { (state, prefs) -> reconcileSyncStream(state, prefs) }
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
     * 启动时的更新检查，供界面在后台协程（首帧之后）调用。
     * 等待会话状态离开 Initializing 再选服务器：Active 用当前账号的服务端地址，
     * Local 不检查，未登录/过期用内置默认服务器。返回值只在确有新版本时非 null。
     */
    suspend fun checkForUpdate(): UpdatePrompt? {
        val state = session.state.first { it !is SessionState.Initializing }
        val serverUrl = when (state) {
            is SessionState.Active -> state.identity.serverUrl
            is SessionState.Local -> return null
            else -> BuildConfig.DEFAULT_SERVER_URL
        }
        return updateChecker.check(serverUrl)
    }

    /**
     * 实时同步订阅的唯一开关点：
     * - 会话 Active 且自动同步模式 → 为该账号启动 [SyncStreamController]
     *   （是否连接由服务端 capabilities 决定）；
     * - 退出登录、会话过期、切换账号或切到仅手动模式 → 取消旧协程并立即关闭连接，
     *   同时停掉前台状态轮询。
     * 恢复阶段（Initializing）不连接：还没有可信令牌。
     */
    private fun reconcileSyncStream(state: SessionState, uiPreferences: UiPreferences) {
        val active = state as? SessionState.Active
        val automatic = uiPreferences.sync.mode == SyncMode.AUTOMATIC
        synchronized(syncStreamLock) {
            val current = syncStreamController
            if (active != null && automatic && current != null &&
                current.account == active.identity.account && syncStreamJob?.isActive == true
            ) {
                return
            }
            syncStreamJob?.cancel()
            syncStreamJob = null
            syncStreamController = null
            if (active == null || !automatic) return
            val account = active.identity.account
            val cache = cacheFor(account)
            // N26：前台且流未连通时的轻量状态探测；与服务端 N24 的 /v1/sync/state 对齐。
            val stateGateway = SessionSyncGateway(session, account)
            val controller = SyncStreamController(
                scope = applicationScope,
                account = account,
                serverUrl = account.serverUrl,
                deviceId = deviceIdentity.deviceId,
                transport = syncStreamTransport,
                tokenProvider = { forceRefresh -> syncStreamToken(account, forceRefresh) },
                capabilitiesProvider = { syncStreamCapabilities(account) },
                localStateProvider = { RoomSyncStore(cache.database).load(account.serverUrl) },
                // 复用既有常规同步入口；流异常不会改动它。
                sync = { cache.syncRunner.run() },
                stateProvider = { stateGateway.getState() },
                isForeground = ::isForeground,
                // 偏好变化会重启/取消协程，这里再读一次实时值，切到手动模式后立即停止轮询。
                pollingEnabled = { preferences.state.value.sync.mode == SyncMode.AUTOMATIC },
            )
            syncStreamController = controller
            syncStreamJob = applicationScope.launch { controller.run() }
        }
    }

    /** 取当前访问令牌；[forceRefresh] 为 true 时先发一次鉴权请求，让 401 触发会话强制刷新。 */
    private suspend fun syncStreamToken(account: SessionAccount, forceRefresh: Boolean): String? = try {
        session.withApi(account) { api, token ->
            // 关闭码 4001 说明服务端已判该令牌失效，`/auth/me` 会 401，
            // withApi 随即刷新令牌并只重试一次；若令牌仍有效则返回原令牌。
            if (forceRefresh) api.me(token)
            token
        }
    } catch (e: CancellationException) {
        throw e
    } catch (e: Throwable) {
        Log.w(TAG, "实时同步取令牌失败", e)
        null
    }

    private suspend fun syncStreamCapabilities(account: SessionAccount): SyncCapabilitiesDto? = try {
        session.withApi(account) { api, token -> api.capabilities(token) }
    } catch (e: CancellationException) {
        throw e
    } catch (e: Throwable) {
        Log.w(TAG, "实时同步能力探测失败", e)
        null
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
        if (account.isLocal) {
            // 本机账户没有服务端可引导：清库后保持空的本机库，不调用同步、不产生请求。
            return LocalDataClearResult(
                deletedFiles = files.deletedFiles,
                failedPaths = files.failedPaths,
                signedOut = false,
                rebootstrap = null,
                rebootstrapError = null,
            )
        }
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
        if (account.isLocal) {
            // 本机账户没有令牌可清：退出本机模式即可回到登录页，库已在上面清空。
            exitLocalMode()
        } else {
            session.signOut(account)
        }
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

    /** 登录页“离线使用”：先持久化标记再切状态，进程重建后仍停留本机模式。 */
    suspend fun enterLocalMode() {
        preferences.localMode = true
        session.enterLocalMode()
        refreshTaskWidget()
    }

    /** 设置页“退出离线模式”：清除标记并回到登录页；本机库保留，再次离线仍可读。 */
    suspend fun exitLocalMode() {
        preferences.localMode = false
        session.exitLocalMode()
        refreshTaskWidget()
    }

    private companion object {
        const val TAG = "MosaicLocalData"
    }
}
