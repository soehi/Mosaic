package app.mosaic.tasks.core.sync

import app.mosaic.tasks.core.auth.SessionAccount
import app.mosaic.tasks.core.auth.SessionManager
import app.mosaic.tasks.core.wire.SnapshotDto
import app.mosaic.tasks.core.wire.SyncCapabilitiesDto
import app.mosaic.tasks.core.wire.SyncPageDto
import app.mosaic.tasks.core.wire.SyncReceiptDto

/** 把 [SessionManager] 的令牌刷新/401 重试接到同步端口上。 */
class SessionSyncGateway(
    private val session: SessionManager,
    private val account: SessionAccount,
) : SyncGateway, OutboxGateway {

    override suspend fun push(commandJson: String): SyncReceiptDto =
        session.withApi(account) { api, token -> api.push(token, commandJson) }

    override suspend fun capabilities(): SyncCapabilitiesDto =
        session.withApi(account) { api, token -> api.capabilities(token) }

    override suspend fun createSnapshot(deviceId: String): SnapshotDto =
        session.withApi(account) { api, token -> api.createSnapshot(token, deviceId) }

    override suspend fun pull(
        deviceId: String,
        cursor: String,
        epoch: String,
        limit: Int,
    ): SyncPageDto = session.withApi(account) { api, token ->
        api.pull(token = token, deviceId = deviceId, cursor = cursor, epoch = epoch, limit = limit)
    }

    override suspend fun currentItem(kind: String, key: String): ServerItem =
        session.withApi(account) { api, token ->
            val lookup = api.currentItem(token = token, kind = kind, key = key)
            val item = lookup.item
                ?: throw SyncProtocolException("sync.item_invalid", "单项对账响应缺少 item。")
            ServerItem(
                kind = item.kind.ifBlank { kind },
                key = item.key.ifBlank { key },
                serverRevision = item.serverRevision,
                deleted = item.deleted,
                payload = item.payload,
                epoch = lookup.epoch,
            )
        }
}
