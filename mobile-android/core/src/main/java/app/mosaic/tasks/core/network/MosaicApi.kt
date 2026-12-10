package app.mosaic.tasks.core.network

import app.mosaic.tasks.core.config.ServerConfiguration
import app.mosaic.tasks.core.wire.AccountDto
import app.mosaic.tasks.core.wire.ApiErrorDto
import app.mosaic.tasks.core.wire.ApiException
import app.mosaic.tasks.core.wire.AttachmentDto
import app.mosaic.tasks.core.wire.AttachmentManifestDto
import app.mosaic.tasks.core.wire.AuthPolicyDto
import app.mosaic.tasks.core.wire.EmailCodeRequest
import app.mosaic.tasks.core.wire.ForgotPasswordRequest
import app.mosaic.tasks.core.wire.ItemLookupDto
import app.mosaic.tasks.core.wire.LoginRequest
import app.mosaic.tasks.core.wire.LogoutRequest
import app.mosaic.tasks.core.wire.PairingClaimDto
import app.mosaic.tasks.core.wire.PairingClaimRequest
import app.mosaic.tasks.core.wire.PairingPollDto
import app.mosaic.tasks.core.wire.PairingPollRequest
import app.mosaic.tasks.core.wire.RefreshRequest
import app.mosaic.tasks.core.wire.RegisterRequest
import app.mosaic.tasks.core.wire.ResetPasswordRequest
import app.mosaic.tasks.core.wire.SessionDto
import app.mosaic.tasks.core.wire.SnapshotDto
import app.mosaic.tasks.core.wire.SnapshotRequest
import app.mosaic.tasks.core.wire.StatusResponse
import app.mosaic.tasks.core.wire.SyncCapabilitiesDto
import app.mosaic.tasks.core.wire.SyncPageDto
import app.mosaic.tasks.core.wire.SyncReceiptDto
import app.mosaic.tasks.core.wire.UpdateLatestDto
import app.mosaic.tasks.core.wire.WireJson
import io.ktor.client.HttpClient
import io.ktor.client.plugins.timeout
import io.ktor.client.request.get
import io.ktor.client.request.header
import io.ktor.client.request.post
import io.ktor.client.request.put
import io.ktor.client.request.setBody
import io.ktor.client.statement.HttpResponse
import io.ktor.client.statement.bodyAsText
import io.ktor.client.statement.readRawBytes
import io.ktor.http.ContentType
import io.ktor.http.HttpHeaders
import io.ktor.http.content.OutgoingContent
import io.ktor.http.contentType
import io.ktor.http.URLBuilder
import io.ktor.http.appendPathSegments
import io.ktor.http.takeFrom
import io.ktor.utils.io.ByteWriteChannel
import io.ktor.utils.io.writeFully
import java.io.File

/**
 * `/v1` 客户端。所有方法只做协议映射，不持有会话状态；
 * token 由 [app.mosaic.tasks.core.auth.SessionManager] 注入。
 */
class MosaicApi(
    private val client: HttpClient,
    val config: ServerConfiguration,
) {
    suspend fun policy(): AuthPolicyDto = getJson("v1/auth/policy")

    /**
     * `GET /v1/updates/latest`：无认证的客户端版本探测，读取 `android.version` 与
     * `android.versionCode`。请求、连接与套接字超时都收紧到 3 秒：该调用只出现在启动路径，
     * 服务器慢或不可达时不应拖住界面。非 200 或 JSON 解析失败由 [read] 抛出，
     * 由 [UpdateChecker] 静默忽略。
     */
    suspend fun updateLatest(): UpdateLatestDto {
        val response = client.get(urlFor("v1/updates/latest")) {
            timeout {
                requestTimeoutMillis = UPDATE_TIMEOUT_MS
                connectTimeoutMillis = UPDATE_TIMEOUT_MS
                socketTimeoutMillis = UPDATE_TIMEOUT_MS
            }
        }
        return read(response)
    }

    suspend fun login(request: LoginRequest): SessionDto = postJson("v1/auth/login", request)

    suspend fun register(request: RegisterRequest): SessionDto = postJson("v1/auth/register", request)

    suspend fun requestEmailCode(email: String, purpose: String): StatusResponse =
        postJson("v1/auth/email-code", EmailCodeRequest(email = email, purpose = purpose))

    suspend fun forgotPassword(email: String): StatusResponse =
        postJson("v1/auth/forgot-password", ForgotPasswordRequest(email))

    suspend fun resetPassword(email: String, code: String, newPassword: String): StatusResponse =
        postJson(
            "v1/auth/reset-password",
            ResetPasswordRequest(email = email, code = code, newPassword = newPassword),
        )

    suspend fun me(token: String): AccountDto = getJson("v1/auth/me", token)

    suspend fun refresh(refreshToken: String): SessionDto =
        postJson("v1/auth/refresh", RefreshRequest(refreshToken))

    suspend fun logout(token: String, refreshToken: String) {
        val response = client.post(urlFor("v1/auth/logout")) {
            header(HttpHeaders.Authorization, "Bearer $token")
            setBody(LogoutRequest(refreshToken))
        }
        if (response.status.value !in 200..299) throw parseError(response)
    }

    suspend fun claimPairing(reference: String, deviceLabel: String, appVersion: String): PairingClaimDto =
        postJson(
            "v1/mobile/pairing/claim",
            PairingClaimRequest(reference = reference, deviceLabel = deviceLabel, appVersion = appVersion),
        )

    suspend fun pollPairing(deviceCode: String): PairingPollDto =
        postJson("v1/mobile/pairing/poll", PairingPollRequest(deviceCode))

    suspend fun capabilities(token: String): SyncCapabilitiesDto =
        getJson("v1/sync/capabilities", token)

    suspend fun createSnapshot(token: String, deviceId: String): SnapshotDto =
        postJson("v1/sync/snapshots", SnapshotRequest(deviceId), token)

    suspend fun pull(
        token: String,
        deviceId: String,
        cursor: String,
        epoch: String,
        limit: Int,
    ): SyncPageDto = getJson(
        path = "v1/sync/pull",
        token = token,
        params = mapOf(
            "deviceId" to deviceId,
            "cursor" to cursor,
            "limit" to limit.toString(),
            "epoch" to epoch,
        ),
    )

    /**
     * `GET /v1/sync/items/{kind}/{key}`：单项对账读取服务端当前项与当前 epoch。
     * 该项从未存在时服务端返回 404 `sync.item_not_found`（抛出 [ApiException]）；
     * 墓碑项以 `deleted=true` 正常返回。
     */
    suspend fun currentItem(token: String, kind: String, key: String): ItemLookupDto =
        getJson("v1/sync/items/${kind}/${key}", token)

    /**
     * `POST /v1/sync/changes`。body 由 [app.mosaic.tasks.core.sync.TaskCommands] 构造为
     * 固定形状的 JSON：`payload` 在删除命令里必须是显式 null，不能用序列化默认值省略。
     */
    suspend fun push(token: String, commandJson: String): SyncReceiptDto {
        val response = client.post(urlFor("v1/sync/changes")) {
            header(HttpHeaders.Authorization, "Bearer $token")
            contentType(ContentType.Application.Json)
            setBody(commandJson)
        }
        return read(response)
    }

    // -----------------------------------------------------------------------
    // 附件：清单 / 原始字节上传 / 下载。
    // 契约见 server/src/Mosaic.Server/Attachments/AttachmentEndpoints.cs。
    // 注意：服务端 DELETE 已禁用（409 version_required），故客户端不提供镜像删除。
    // -----------------------------------------------------------------------

    /** `GET /v1/attachments`：清单 + 用量/配额/单文件上限。 */
    suspend fun listAttachments(token: String): AttachmentManifestDto {
        val response = client.get(urlFor("v1/attachments")) {
            header(HttpHeaders.Authorization, "Bearer $token")
        }
        return read(response)
    }

    /**
     * `PUT /v1/attachments/{id}?taskId=..&fileName=..`，请求体为原始字节，
     * `X-Mosaic-Sha256` 为小写 hex。用已知长度、可重读的文件体，避免把大文件整体读进内存。
     * 成功 201（新建）/200（已存在同一份内容）。
     */
    suspend fun uploadAttachment(
        token: String,
        id: String,
        taskId: String,
        fileName: String,
        sha256: String,
        file: File,
    ): AttachmentDto {
        val response = client.put(
            urlFor("v1/attachments/$id", mapOf("taskId" to taskId, "fileName" to fileName)),
        ) {
            header(HttpHeaders.Authorization, "Bearer $token")
            header("X-Mosaic-Sha256", sha256)
            setBody(FileContent(file))
        }
        return read(response)
    }

    /** `GET /v1/attachments/{id}`，把响应字节写入 [destination]。 */
    suspend fun downloadAttachment(token: String, id: String, destination: File): File {
        val response = client.get(urlFor("v1/attachments/$id")) {
            header(HttpHeaders.Authorization, "Bearer $token")
        }
        if (response.status.value !in 200..299) throw parseError(response)
        val bytes = response.readRawBytes()
        destination.parentFile?.mkdirs()
        destination.writeBytes(bytes)
        return destination
    }

    /** 已知长度、每次写入都重新打开文件的请求体（可重读，适合重试）。 */
    private class FileContent(private val file: File) : OutgoingContent.WriteChannelContent() {
        override val contentType: ContentType = ContentType.Application.OctetStream
        override val contentLength: Long = file.length()

        override suspend fun writeTo(channel: ByteWriteChannel) {
            file.inputStream().use { input ->
                val buffer = ByteArray(DEFAULT_BUFFER_SIZE)
                while (true) {
                    val read = input.read(buffer)
                    if (read < 0) break
                    channel.writeFully(buffer, 0, read)
                }
            }
        }
    }

    // -----------------------------------------------------------------------

    private fun urlFor(path: String, params: Map<String, String> = emptyMap()): String {
        val builder = URLBuilder().takeFrom(config.baseUrl)
        builder.appendPathSegments(path.trimStart('/').split('/'))
        params.forEach { (name, value) -> builder.parameters.append(name, value) }
        return builder.buildString()
    }

    private suspend inline fun <reified Res> getJson(
        path: String,
        token: String? = null,
        params: Map<String, String> = emptyMap(),
    ): Res {
        val response = client.get(urlFor(path, params)) {
            if (token != null) header(HttpHeaders.Authorization, "Bearer $token")
        }
        return read(response)
    }

    private suspend inline fun <reified Req, reified Res> postJson(
        path: String,
        body: Req,
        token: String? = null,
    ): Res {
        val response = client.post(urlFor(path)) {
            if (token != null) header(HttpHeaders.Authorization, "Bearer $token")
            setBody(body)
        }
        return read(response)
    }

    private suspend inline fun <reified Res> read(response: HttpResponse): Res {
        val text = response.bodyAsText()
        if (response.status.value !in 200..299) throw errorFrom(response.status.value, text)
        if (text.isBlank()) error("服务端返回空响应：${response.call.request.url}")
        return WireJson.json.decodeFromString(text)
    }

    private suspend fun parseError(response: HttpResponse): ApiException =
        errorFrom(response.status.value, response.bodyAsText())

    private fun errorFrom(status: Int, text: String): ApiException {
        val parsed = runCatching { WireJson.json.decodeFromString<ApiErrorDto>(text) }.getOrNull()
        return ApiException(
            status = status,
            code = parsed?.code?.takeIf { it.isNotBlank() } ?: "http.$status",
            serverMessage = parsed?.message ?: text.take(200).takeIf { it.isNotBlank() },
            traceId = parsed?.traceId,
            details = parsed?.details,
        )
    }

    private companion object {
        /** 启动路径上的更新探测超时上限。 */
        const val UPDATE_TIMEOUT_MS = 3_000L
    }
}
