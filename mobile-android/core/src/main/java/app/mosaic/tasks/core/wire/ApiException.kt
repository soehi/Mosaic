package app.mosaic.tasks.core.wire

import kotlinx.serialization.json.JsonElement

/** 服务端 `{code,message,traceId,details}` 错误信封。 */
class ApiException(
    val status: Int,
    val code: String,
    val serverMessage: String?,
    val traceId: String? = null,
    val details: JsonElement? = null,
) : Exception(serverMessage ?: code) {
    val isUnauthorized: Boolean get() = status == 401

    val isAuthFailure: Boolean
        get() = status == 401 ||
            (status == 403 && code.startsWith("auth.")) ||
            code.startsWith("auth.session") ||
            code == "auth.required"

    val isCursorInvalid: Boolean
        get() = status == 409 && (code == WireErrorCodes.SyncCursorInvalid || code == "sync.epoch_mismatch")
}

object WireErrorCodes {
    const val AuthInvalidCredentials = "auth.invalid_credentials"
    const val AuthRateLimited = "auth.rate_limited"
    const val SyncCursorInvalid = "sync.cursor_invalid"
    const val SyncProtocolUnsupported = "sync.protocol_unsupported"
    const val SyncMigrating = "sync.migrating"
    const val SyncNotReady = "sync.not_ready"
    const val DeviceInvalidCode = "device.invalid_code"
    const val DeviceRateLimited = "device.rate_limited"
}
