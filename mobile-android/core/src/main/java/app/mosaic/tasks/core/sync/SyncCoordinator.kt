package app.mosaic.tasks.core.sync

import app.mosaic.tasks.core.auth.DeviceIdentity
import app.mosaic.tasks.core.auth.SessionAccount
import app.mosaic.tasks.core.auth.SessionManager
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock

/**
 * 用相同账号绑定网络请求与本地缓存。
 *
 * [gate] 与 [SyncRunner] 共用：前台同步、单项对账（含 409 冲突后的自动对账）与恢复流程
 * 串行执行，避免对账在同步写回过程中用旧 epoch 覆盖新基线。
 */
class SyncCoordinator(
    private val session: SessionManager,
    private val account: SessionAccount,
    private val store: SyncStore,
    private val deviceIdentity: DeviceIdentity,
    private val outboxStore: OutboxStore? = null,
    private val clock: () -> Long = System::currentTimeMillis,
    private val recoverAttachments: suspend () -> Unit = {},
    gate: Mutex = Mutex(),
) {
    /** 与 [SyncRunner] 共享的串行锁。 */
    val mutex: Mutex = gate

    suspend fun sync(): SyncOutcome {
        // 409 冲突回执落盘后、用户选择前，用同一把锁内的对账刷新该项当前版本。
        // 此时 [mutex] 已由 SyncRunner 持有，回调走不加锁的 [reconcileLocked]，避免重入死锁。
        return createEngine(
            onConflict = { kind, key -> reconcileLocked(kind, key) },
        ).sync()
    }

    /**
     * 单项对账的串行入口。
     *
     * 恢复流程（下载并替换本地投影）以及冲突处理之外需要校正单项时从此进入；
     * 与 [SyncRunner.run] 共用 [mutex]，不会与前台同步并发写回。
     */
    suspend fun reconcile(kind: String, key: String): ItemReconcileOutcome =
        mutex.withLock { reconcileLocked(kind, key) }

    private suspend fun reconcileLocked(kind: String, key: String): ItemReconcileOutcome =
        createEngine().reconcile(kind, key)

    private fun createEngine(
        onConflict: (suspend (kind: String, key: String) -> Unit)? = null,
    ): SyncEngine {
        val gateway = SessionSyncGateway(session, account)
        return SyncEngine(
            gateway = gateway,
            store = store,
            serverUrl = account.serverUrl,
            deviceId = deviceIdentity.deviceId,
            clock = clock,
            recoverAttachments = recoverAttachments,
            onConflict = onConflict,
            outbox = outboxStore?.let { store ->
                RoomOutboxPusher(
                    store = store,
                    gateway = gateway,
                    deviceId = deviceIdentity.deviceId,
                    clock = clock,
                )
            },
        )
    }
}
