package app.mosaic.tasks.ui.auth

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import app.mosaic.tasks.AppContainer
import app.mosaic.tasks.BuildConfig
import app.mosaic.tasks.R
import app.mosaic.tasks.core.config.ServerConfiguration
import app.mosaic.tasks.core.wire.LoginRequest
import app.mosaic.tasks.core.wire.RegisterRequest
import app.mosaic.tasks.ui.ErrorMessages
import app.mosaic.tasks.ui.UiMessage
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch

enum class AuthMode { LOGIN, REGISTER, FORGOT }

data class AuthUiState(
    val mode: AuthMode = AuthMode.LOGIN,
    val serverChoice: ServerChoice = ServerChoice.DEFAULT,
    val serverAddress: String = "",
    val email: String = "",
    val password: String = "",
    val confirmPassword: String = "",
    val code: String = "",
    val busy: Boolean = false,
    val error: UiMessage? = null,
    val info: UiMessage? = null,
)

/**
 * 登录 / 注册 / 忘记密码。服务器默认使用内置正式地址且界面不显示域名；
 * 「其他服务器」才读取上次成功地址做预填。所有网络调用都由用户点击触发，
 * 不存在启动即连接。
 */
class AuthViewModel(private val container: AppContainer) : ViewModel() {
    private val _state = MutableStateFlow(initialState(container.preferences.lastServer))
    val state: StateFlow<AuthUiState> = _state.asStateFlow()

    fun setServerChoice(choice: ServerChoice) {
        _state.update { it.copy(serverChoice = choice, error = null) }
        if (choice == ServerChoice.DEFAULT) {
            // 记住选择本身，下次启动仍停在默认项；该值只用于预填，不触发连接。
            container.preferences.lastServer = BuildConfig.DEFAULT_SERVER_URL
        }
    }

    fun onServerChanged(value: String) {
        _state.update { it.copy(serverAddress = value, error = null) }
        if (_state.value.serverChoice == ServerChoice.OTHER) {
            // 与其他偏好一样只做本机预填，不发起连接；清空后下次启动回到默认项。
            container.preferences.lastServer = value.trim()
        }
    }

    fun onEmailChanged(value: String) = _state.update { it.copy(email = value, error = null) }

    fun onPasswordChanged(value: String) = _state.update { it.copy(password = value, error = null) }

    fun onConfirmPasswordChanged(value: String) =
        _state.update { it.copy(confirmPassword = value, error = null) }

    fun onCodeChanged(value: String) = _state.update { it.copy(code = value, error = null) }

    fun setMode(mode: AuthMode) = _state.update {
        it.copy(
            mode = mode,
            password = "",
            confirmPassword = "",
            code = "",
            error = null,
            info = null,
        )
    }

    fun signIn() {
        val config = validatedConfig() ?: return
        val email = validatedEmail() ?: return
        val password = _state.value.password
        if (password.isBlank()) {
            showError(UiMessage.code(R.string.error_password_required))
            return
        }
        launchAuth {
            val session = container.apiFor(config).login(
                LoginRequest(
                    email = email,
                    password = password,
                    deviceLabel = container.deviceIdentity.deviceLabel,
                    platform = container.deviceIdentity.platform,
                ),
            )
            container.session.adopt(config, session)
            container.preferences.lastServer = config.baseUrl
            _state.value = initialState(config.baseUrl)
        }
    }

    fun requestRegisterCode() {
        val config = validatedConfig() ?: return
        val email = validatedEmail() ?: return
        launchAuth {
            val result = container.apiFor(config).requestEmailCode(email, purpose = "register")
            val seconds = result.resendAfterSeconds ?: 0
            _state.update {
                it.copy(
                    info = if (seconds > 0) UiMessage.number(R.string.auth_code_sent, seconds)
                    else UiMessage.code(R.string.auth_code_sent_no_wait),
                )
            }
        }
    }

    fun register() {
        val config = validatedConfig() ?: return
        val email = validatedEmail() ?: return
        val state = _state.value
        if (state.code.isBlank()) {
            showError(UiMessage.code(R.string.error_code_required))
            return
        }
        if (!validatePassword(state.password)) return
        if (state.password != state.confirmPassword) {
            showError(UiMessage.code(R.string.error_password_mismatch))
            return
        }
        launchAuth {
            val session = container.apiFor(config).register(
                RegisterRequest(
                    email = email,
                    password = state.password,
                    code = state.code.trim(),
                    deviceLabel = container.deviceIdentity.deviceLabel,
                    platform = container.deviceIdentity.platform,
                ),
            )
            container.session.adopt(config, session)
            container.preferences.lastServer = config.baseUrl
            _state.value = initialState(config.baseUrl)
        }
    }

    /**
     * 离线使用：不校验服务器地址、不读令牌、不发网络请求，直接切到本机任务空间。
     * 本机库与任何服务端账号库独立，稍后可正常登录。
     */
    fun useOffline() {
        if (_state.value.busy) return
        viewModelScope.launch {
            try {
                container.enterLocalMode()
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                _state.update { it.copy(error = ErrorMessages.of(e)) }
            }
        }
    }

    fun requestResetCode() {
        val config = validatedConfig() ?: return
        val email = validatedEmail() ?: return
        launchAuth {
            container.apiFor(config).forgotPassword(email)
            _state.update { it.copy(info = UiMessage.code(R.string.auth_reset_sent)) }
        }
    }

    fun resetPassword() {
        val config = validatedConfig() ?: return
        val email = validatedEmail() ?: return
        val state = _state.value
        if (state.code.isBlank()) {
            showError(UiMessage.code(R.string.error_code_required))
            return
        }
        if (!validatePassword(state.password)) return
        if (state.password != state.confirmPassword) {
            showError(UiMessage.code(R.string.error_password_mismatch))
            return
        }
        launchAuth {
            container.apiFor(config).resetPassword(
                email = email,
                code = state.code.trim(),
                newPassword = state.password,
            )
            _state.update {
                it.copy(
                    mode = AuthMode.LOGIN,
                    password = "",
                    confirmPassword = "",
                    code = "",
                    info = UiMessage.code(R.string.auth_reset_done),
                )
            }
        }
    }

    // -----------------------------------------------------------------------

    private fun validatedConfig(): ServerConfiguration? {
        val state = _state.value
        val config = ServerChoices.resolveAddress(
            choice = state.serverChoice,
            typedAddress = state.serverAddress,
            defaultUrl = BuildConfig.DEFAULT_SERVER_URL,
        )
        if (config == null) showError(UiMessage.code(R.string.error_server_invalid))
        return config
    }

    private fun validatedEmail(): String? {
        val email = _state.value.email.trim()
        if (email.isEmpty() || !email.contains('@') || !email.substringAfterLast('@').contains('.')) {
            showError(UiMessage.code(R.string.error_email_required))
            return null
        }
        return email
    }

    private fun validatePassword(password: String): Boolean {
        if (password.length < MIN_PASSWORD_LENGTH) {
            showError(UiMessage.number(R.string.error_password_length, MIN_PASSWORD_LENGTH))
            return false
        }
        return true
    }

    private fun showError(message: UiMessage) {
        _state.update { it.copy(error = message, info = null) }
    }

    private fun launchAuth(block: suspend () -> Unit) {
        if (_state.value.busy) return
        _state.update { it.copy(busy = true, error = null, info = null) }
        viewModelScope.launch {
            try {
                block()
            } catch (e: CancellationException) {
                throw e
            } catch (e: Throwable) {
                _state.update { it.copy(error = ErrorMessages.of(e)) }
            } finally {
                _state.update { it.copy(busy = false) }
            }
        }
    }

    companion object {
        /** 与服务端 `PasswordPolicy.MinLength` 对齐。 */
        const val MIN_PASSWORD_LENGTH = 10
    }

    private fun initialState(lastServer: String): AuthUiState {
        val choice = ServerChoices.initial(lastServer, BuildConfig.DEFAULT_SERVER_URL)
        return AuthUiState(
            serverChoice = choice,
            serverAddress = if (choice == ServerChoice.OTHER) lastServer else "",
        )
    }
}
