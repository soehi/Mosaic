package app.mosaic.tasks.core.sync

import app.mosaic.tasks.core.auth.DeviceIdentity
import app.mosaic.tasks.core.auth.SessionAccount
import app.mosaic.tasks.core.auth.SessionManager

/** 用相同账号绑定网络请求与本地缓存。 */
class SyncCoordinator(
    private val session: SessionManager,
    private val account: SessionAccount,
    private val store: SyncStore,
    private val deviceIdentity: DeviceIdentity,
    private val outboxStore: OutboxStore? = null,
    private val clock: () -> Long = System::currentTimeMillis,
    private val recoverAttachments: suspend () -> Unit = {},
) {
    suspend fun sync(): SyncOutcome {
        val gateway = SessionSyncGateway(session, account)
        return SyncEngine(
            gateway = gateway,
            store = store,
            serverUrl = account.serverUrl,
            deviceId = deviceIdentity.deviceId,
            clock = clock,
            recoverAttachments = recoverAttachments,
            outbox = outboxStore?.let { store ->
                RoomOutboxPusher(
                    store = store,
                    gateway = gateway,
                    deviceId = deviceIdentity.deviceId,
                    clock = clock,
                )
            },
        ).sync()
    }
}
