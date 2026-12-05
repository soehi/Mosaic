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
import app.mosaic.tasks.ui.tasks.AttachmentDownloads
import app.mosaic.tasks.widget.TaskWidgets
import kotlinx.coroutines.CancellationException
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
    val attachments: AttachmentService,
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
        AccountCache(
            account = account,
            repository = TaskRepository(database),
            writer = writer,
            outbox = database.outboxDao(),
            syncRunner = SyncRunner(
                coordinator = SyncCoordinator(
                    session = session,
                    account = account,
                    store = RoomSyncStore(database),
                    deviceIdentity = deviceIdentity,
                    outboxStore = RoomOutboxStore(database),
                    // 在同步锁内补齐“PUT 成功但引用未落库”的附件，再推送任务命令。
                    recoverAttachments = { attachments.recoverPending() },
                ),
                mutex = syncGate,
            ),
            attachments = attachments,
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

    /**
     * 清除 [account] 的本地数据并保留其会话，清理后立即做一次快照引导拉取。
     * 范围仅当前账号：Room 库按账号分文件，已下载附件按账号摘要分目录；
     * 其他账号、主题/动态取色/语言/关于页等全局设置与令牌都不动。
     * 单文件删除失败或引导异常不静默，随结果返回给界面。
     */
    suspend fun clearLocalData(account: SessionAccount): LocalDataClearResult {
        val cache = cacheFor(account)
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

    /** 只清 [account] 自己的库与下载目录；返回文件删除明细。 */
    private suspend fun clearAccountLocalData(
        cache: AccountCache,
        account: SessionAccount,
    ): AttachmentDownloads.Outcome {
        cache.repository.clearLocalData()
        val outcome = AttachmentDownloads.clear(appContext, account)
        if (outcome.failedPaths.isNotEmpty()) {
            Log.w(TAG, "下载附件未能全部删除: " + outcome.failedPaths.joinToString())
        }
        return outcome
    }

    /** 会话或任务数据变化后刷新桌面小组件；没有绑定的组件时立即返回。 */
    fun refreshTaskWidget() {
        TaskWidgets.refresh(appContext)
    }

    private companion object {
        const val TAG = "MosaicLocalData"
    }
}
