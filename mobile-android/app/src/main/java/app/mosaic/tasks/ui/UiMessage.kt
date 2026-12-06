package app.mosaic.tasks.ui

import androidx.annotation.StringRes
import app.mosaic.tasks.R
import app.mosaic.tasks.core.auth.SessionExpiredException
import app.mosaic.tasks.core.auth.TokenStoreException
import app.mosaic.tasks.core.sync.SyncOutcome
import app.mosaic.tasks.core.wire.ApiException
import java.io.IOException

/** 文案只携带资源 ID 与参数，Composable 负责 `stringResource`。 */
data class UiMessage(
    @StringRes val resId: Int,
    val detail: String? = null,
    val number: Int? = null,
) {
    companion object {
        fun code(@StringRes resId: Int) = UiMessage(resId)
        fun detail(@StringRes resId: Int, detail: String?) = UiMessage(resId, detail)
        fun number(@StringRes resId: Int, number: Int) = UiMessage(resId, number = number)
    }
}

object ErrorMessages {
    fun of(error: Throwable): UiMessage = when (error) {
        is ApiException -> ofApi(error)
        is SessionExpiredException -> UiMessage.code(R.string.error_session_expired)
        is TokenStoreException -> UiMessage.code(R.string.error_token_store)
        is IOException -> UiMessage.code(R.string.error_offline)
        else -> UiMessage.detail(R.string.error_generic_detail, error.message)
    }

    fun ofApi(error: ApiException): UiMessage = when {
        // 反向代理在后端不可达时会返回不带 JSON 信封的 502/503/504；对用户按离线处理。
        error.code in GATEWAY_CODES -> UiMessage.code(R.string.error_offline)
        error.code == "auth.invalid_credentials" -> UiMessage.code(R.string.error_invalid_credentials)
        error.code == "auth.rate_limited" || error.code == "device.rate_limited" ->
            UiMessage.code(R.string.error_rate_limited)

        error.code == "auth.registration_closed" -> UiMessage.code(R.string.error_registration_closed)
        error.code == "auth.weak_password" -> UiMessage.code(R.string.error_weak_password)
        error.code == "auth.invalid_code" || error.code == "auth.code_expired" ||
            error.code == "auth.code_attempts_exceeded" -> UiMessage.code(R.string.error_code_invalid)

        error.code == "email.not_configured" || error.code == "email.delivery_failed" ->
            UiMessage.code(R.string.error_email_delivery)

        error.code == "auth.invalid_session" -> UiMessage.code(R.string.error_invalid_session)
        error.isAuthFailure -> UiMessage.detail(R.string.error_auth_failed, error.code)
        error.status >= 500 -> UiMessage.detail(R.string.error_server, error.code)
        else -> UiMessage.detail(R.string.error_generic_detail, error.serverMessage ?: error.code)
    }

    fun ofSync(outcome: SyncOutcome): UiMessage? = when (outcome) {
        is SyncOutcome.Success -> null
        SyncOutcome.AuthRequired -> UiMessage.code(R.string.error_session_expired)
        is SyncOutcome.Offline -> UiMessage.code(R.string.error_offline)
        is SyncOutcome.Failed -> if (outcome.code in GATEWAY_CODES) {
            UiMessage.code(R.string.error_offline)
        } else {
            UiMessage.detail(R.string.error_sync_failed, outcome.code)
        }
    }

    /**
     * 同步结果是否只是暂时不可达（离线或反代 502/503/504），命令仍留在 outbox 可重试。
     * 这类结果对用户按「已保存在本机，联网后自动同步」处理，而不是同步失败。
     */
    fun isTransient(outcome: SyncOutcome): Boolean = when (outcome) {
        is SyncOutcome.Offline -> true
        is SyncOutcome.Failed -> outcome.code in GATEWAY_CODES
        else -> false
    }

    private val GATEWAY_CODES = setOf("http.502", "http.503", "http.504")
}
