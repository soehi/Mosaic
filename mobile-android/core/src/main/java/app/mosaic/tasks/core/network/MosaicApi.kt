package app.mosaic.tasks.core.network

import app.mosaic.tasks.core.config.ServerConfiguration
import app.mosaic.tasks.core.wire.AccountDto
import app.mosaic.tasks.core.wire.ApiErrorDto
import app.mosaic.tasks.core.wire.ApiException
import app.mosaic.tasks.core.wire.AuthPolicyDto
import app.mosaic.tasks.core.wire.EmailCodeRequest
import app.mosaic.tasks.core.wire.ForgotPasswordRequest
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
import app.mosaic.tasks.core.wire.WireJson
import io.ktor.client.HttpClient
import io.ktor.client.request.get
import io.ktor.client.request.header
import io.ktor.client.request.post
import io.ktor.client.request.setBody
import io.ktor.client.statement.HttpResponse
import io.ktor.client.statement.bodyAsText
import io.ktor.http.ContentType
import io.ktor.http.HttpHeaders
import io.ktor.http.contentType
import io.ktor.http.URLBuilder
import io.ktor.http.appendPathSegments
import io.ktor.http.takeFrom

/**
 * `/v1` 客户端。所有方法只做协议映射，不持有会话状态；
 * token 由 [app.mosaic.tasks.core.auth.SessionManager] 注入。
 */
class MosaicApi(
    private val client: HttpClient,
    val config: ServerConfiguration,
) {
    suspend fun policy(): AuthPolicyDto = getJson("v1/auth/policy")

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
}
