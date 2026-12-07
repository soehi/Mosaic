package app.mosaic.tasks.ui.pairing

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import app.mosaic.tasks.AppContainer
import app.mosaic.tasks.BuildConfig
import app.mosaic.tasks.R
import app.mosaic.tasks.core.config.PairingDeepLink
import app.mosaic.tasks.core.config.PairingLink
import app.mosaic.tasks.ui.ErrorMessages
import app.mosaic.tasks.ui.UiMessage
import app.mosaic.tasks.ui.auth.ServerChoice
import app.mosaic.tasks.ui.auth.ServerChoices
import app.mosaic.tasks.core.wire.ApiException
import app.mosaic.tasks.core.wire.PairingPollDto
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull
import java.util.concurrent.TimeUnit

sealed interface PairingPhase {
    data object Idle : PairingPhase
    data object Claiming : PairingPhase

    data class Waiting(val shortCode: String) : PairingPhase

    data object Approved : PairingPhase
    data object Denied : PairingPhase
    data object Expired : PairingPhase
    data class Failed(val message: UiMessage) : PairingPhase
}

data class PairingUiState(
    val serverChoice: ServerChoice = ServerChoice.DEFAULT,
    val serverAddress: String = "",
    val reference: String = "",
    val phase: PairingPhase = PairingPhase.Idle,
)

/**
 * 配对：`/claim` 取 6 位确认码 → 轮询 `/poll` → 桌面端确认后拿到会话。
 * 服务器默认使用内置正式地址且界面不显示域名；扫码/深链带自定义服务器时切到
 * 「其他服务器」并预填。配对接口只走 HTTPS（回环 HTTP 明确拒绝）；reference 固定 43 位。
 */
class PairingViewModel(private val container: AppContainer) : ViewModel() {
    private val _state = MutableStateFlow(initialState(container.preferences.lastServer))
    val state: StateFlow<PairingUiState> = _state.asStateFlow()

    private var pairingJob: Job? = null
    private var appliedLink: PairingLink? = null

    fun setServerChoice(choice: ServerChoice) = _state.update { it.copy(serverChoice = choice) }

    fun onServerChanged(value: String) = _state.update { it.copy(serverAddress = value) }

    fun onReferenceChanged(value: String) {
        val cleaned = value.trim().take(43)
        _state.update { it.copy(reference = cleaned) }
    }

    fun prefillLink(link: PairingLink?) {
        if (link == null || link == appliedLink) return
        cancel()
        appliedLink = link
        _state.update { current ->
            val (choice, address) = link.selection(current.serverChoice, current.serverAddress)
            current.copy(
                reference = link.reference,
                serverAddress = address,
                serverChoice = choice,
            )
        }
    }

    /** 扫码结果：解析桌面二维码里的深链，填表并立即 claim。 */
    fun onScanned(raw: String) {
        if (_state.value.phase is PairingPhase.Claiming || _state.value.phase is PairingPhase.Waiting) return
        val link = PairingDeepLink.parseLink(raw)
        if (link == null) {
            _state.update {
                it.copy(phase = PairingPhase.Failed(UiMessage.code(R.string.pairing_invalid_qr)))
            }
            return
        }
        cancel()
        appliedLink = link
        _state.update { current ->
            val (choice, address) = link.selection(current.serverChoice, current.serverAddress)
            current.copy(
                reference = link.reference,
                serverAddress = address,
                serverChoice = choice,
                phase = PairingPhase.Idle,
            )
        }
        start()
    }

    fun start() {
        val state = _state.value
        if (state.phase is PairingPhase.Claiming || state.phase is PairingPhase.Waiting) return

        val config = ServerChoices.resolveAddress(
            choice = state.serverChoice,
            typedAddress = state.serverAddress,
            defaultUrl = BuildConfig.DEFAULT_SERVER_URL,
        )
        if (config == null) {
            _state.update { it.copy(phase = PairingPhase.Failed(UiMessage.code(R.string.error_server_invalid))) }
            return
        }
        if (config.loopbackHttp) {
            _state.update {
                it.copy(phase = PairingPhase.Failed(UiMessage.code(R.string.pairing_https_required)))
            }
            return
        }
        if (!PairingDeepLink.isReference(state.reference)) {
            _state.update {
                it.copy(phase = PairingPhase.Failed(UiMessage.code(R.string.pairing_invalid_reference)))
            }
            return
        }

        _state.update { it.copy(phase = PairingPhase.Claiming) }
        pairingJob = viewModelScope.launch {
            try {
                val api = container.apiFor(config)
                val claim = api.claimPairing(
                    reference = state.reference,
                    deviceLabel = container.deviceIdentity.deviceLabel,
                    appVersion = container.deviceIdentity.appVersion,
                )
                val shortCode = claim.shortCode
                if (shortCode.length != 6 || shortCode.any { it !in '0'..'9' } || claim.deviceCode.isBlank()) {
                    _state.update {
                        it.copy(phase = PairingPhase.Failed(UiMessage.code(R.string.error_invalid_session)))
                    }
                    return@launch
                }
                if (claim.expiresIn <= 0) {
                    _state.update { it.copy(phase = PairingPhase.Expired) }
                    return@launch
                }
                _state.update { it.copy(phase = PairingPhase.Waiting(shortCode)) }
                val result = awaitPairing(claim.expiresIn, claim.interval) { api.pollPairing(claim.deviceCode) }
                val phase = when (result?.status) {
                    null, "expired" -> PairingPhase.Expired
                    "denied", "cancelled" -> PairingPhase.Denied
                    "approved" -> {
                        val session = result.session
                        if (session == null) {
                            PairingPhase.Failed(UiMessage.code(R.string.error_invalid_session))
                        } else {
                            container.session.adopt(config, session)
                            container.preferences.lastServer = config.baseUrl
                            PairingPhase.Approved
                        }
                    }
                    else -> PairingPhase.Failed(UiMessage.code(R.string.error_invalid_session))
                }
                _state.update { it.copy(phase = phase) }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                _state.update { it.copy(phase = PairingPhase.Failed(ErrorMessages.of(e))) }
            }
        }
    }

    fun cancel() {
        pairingJob?.cancel()
        pairingJob = null
        _state.update { it.copy(phase = PairingPhase.Idle) }
    }

    fun close() {
        cancel()
        appliedLink = null
        _state.value = initialState(container.preferences.lastServer)
    }

    private fun initialState(lastServer: String): PairingUiState {
        val choice = ServerChoices.initial(lastServer, BuildConfig.DEFAULT_SERVER_URL)
        return PairingUiState(
            serverChoice = choice,
            serverAddress = if (choice == ServerChoice.OTHER) lastServer else "",
        )
    }

    /**
     * 深链携带的服务器与输入框处理：
     * - 无服务器（`mosaic://pair`）→ 保持当前选择与地址；
     * - 官方正式服务器 → DEFAULT，清空地址，界面不显示域名；
     * - 其他服务器 → OTHER 并预填该地址。
     */
    private fun PairingLink.selection(
        currentChoice: ServerChoice,
        currentAddress: String,
    ): Pair<ServerChoice, String> {
        val url = serverUrl ?: return currentChoice to currentAddress
        return if (ServerChoices.isDefaultServer(url, BuildConfig.DEFAULT_SERVER_URL)) {
            ServerChoice.DEFAULT to ""
        } else {
            ServerChoice.OTHER to url
        }
    }
}

internal suspend fun awaitPairing(
    expiresInSeconds: Long,
    intervalSeconds: Int,
    poll: suspend () -> PairingPollDto,
): PairingPollDto? = withTimeoutOrNull(TimeUnit.SECONDS.toMillis(expiresInSeconds)) {
    var interval = intervalSeconds.coerceIn(1, 30)
    var result: PairingPollDto?
    do {
        delay(interval * 1_000L)
        result = try {
            val reply = poll()
            interval = reply.interval.coerceIn(1, 30)
            when (reply.status) {
                "pending", "slow_down" -> null
                else -> reply
            }
        } catch (e: ApiException) {
            if (e.code != "device.rate_limited") throw e
            interval = (interval * 2).coerceAtMost(30)
            null
        }
    } while (result == null)
    result
}
