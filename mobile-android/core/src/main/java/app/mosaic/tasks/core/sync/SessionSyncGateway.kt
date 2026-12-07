package app.mosaic.tasks.core.sync

import app.mosaic.tasks.core.auth.SessionAccount
import app.mosaic.tasks.core.auth.SessionManager
import app.mosaic.tasks.core.wire.ApiErrorDto
import app.mosaic.tasks.core.wire.ApiException
import app.mosaic.tasks.core.wire.SnapshotDto
import app.mosaic.tasks.core.wire.SyncCapabilitiesDto
import app.mosaic.tasks.core.wire.SyncPageDto
import app.mosaic.tasks.core.wire.SyncReceiptDto
import app.mosaic.tasks.core.wire.WireJson
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.serialization.Serializable
import okhttp3.OkHttpClient
import okhttp3.Request
import java.util.concurrent.TimeUnit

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

    /**
     * `GET /v1/sync/state`。请求仍包在 [SessionManager.withApi] 内：401 会触发既有的
     * 刷新令牌并只重试一次，最终仍无效则由会话状态机结束会话；网络失败原样抛出，
     * 由前台轮询/连接流程按现有退避重试，不弹错误提示。
     *
     * `MosaicApi` 不在本任务的写入范围内，因此这里用 OkHttp 直接发这一个只读请求；
     * 客户端是类内共享的单例，不随每次同步重建连接池。
     */
    override suspend fun getState(): SyncServerState = session.withApi(account) { api, token ->
        withContext(Dispatchers.IO) { fetchState(api.config.baseUrl, token) }
    }

    private fun fetchState(baseUrl: String, token: String): SyncServerState {
        val request = Request.Builder()
            .url(baseUrl.trimEnd('/') + PATH)
            .header("Authorization", "Bearer $token")
            .get()
            .build()
        stateClient.newCall(request).execute().use { response ->
            val text = response.body.string()
            if (!response.isSuccessful) throw stateError(response.code, text)
            val dto = runCatching { WireJson.json.decodeFromString<SyncStateDto>(text) }.getOrNull()
                ?: throw SyncProtocolException("sync.state_invalid", "同步状态响应无法解析。")
            val cursor = dto.cursor.toLongOrNull()
                ?: throw SyncProtocolException("sync.state_invalid", "同步状态响应 cursor 不是十进制整数。")
            return SyncServerState(
                protocol = dto.protocol,
                epoch = dto.epoch,
                cursor = cursor,
                lastChangeAtUtc = dto.lastChangeAtUtc,
            )
        }
    }

    /** 错误信封与 [app.mosaic.tasks.core.network.MosaicApi] 保持一致，便于 401 判定。 */
    private fun stateError(status: Int, text: String): ApiException {
        val parsed = runCatching { WireJson.json.decodeFromString<ApiErrorDto>(text) }.getOrNull()
        return ApiException(
            status = status,
            code = parsed?.code?.takeIf { it.isNotBlank() } ?: "http.$status",
            serverMessage = parsed?.message ?: text.take(200).takeIf { it.isNotBlank() },
            traceId = parsed?.traceId,
            details = parsed?.details,
        )
    }

    @Serializable
    private data class SyncStateDto(
        val protocol: Int = 0,
        val epoch: String = "",
        val cursor: String = "",
        val lastChangeAtUtc: String? = null,
    )

    private companion object {
        const val PATH = "/v1/sync/state"

        val stateClient: OkHttpClient by lazy {
            OkHttpClient.Builder()
                .connectTimeout(15, TimeUnit.SECONDS)
                .readTimeout(15, TimeUnit.SECONDS)
                .writeTimeout(15, TimeUnit.SECONDS)
                .retryOnConnectionFailure(true)
                .build()
        }
    }
}