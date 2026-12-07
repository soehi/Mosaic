package app.mosaic.tasks.ui.settings

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import app.mosaic.tasks.AccountCache
import app.mosaic.tasks.AppContainer
import app.mosaic.tasks.BuildConfig
import app.mosaic.tasks.LocalDataClearResult
import app.mosaic.tasks.R
import app.mosaic.tasks.core.auth.isLocal
import app.mosaic.tasks.core.data.db.SyncStateEntity
import app.mosaic.tasks.core.sync.SyncOutcome
import app.mosaic.tasks.prefs.LanguageMode
import app.mosaic.tasks.prefs.SyncMode
import app.mosaic.tasks.prefs.ThemeMode
import app.mosaic.tasks.prefs.UiPreferences
import app.mosaic.tasks.ui.UiMessage
import app.mosaic.tasks.ui.auth.ServerChoices
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch

/** 清除本地数据后的去向：保留登录并重新引导，或一并退出登录。 */
enum class LocalDataClearMode { KEEP_SESSION, SIGN_OUT }

class SettingsViewModel(
    private val container: AppContainer,
    private val cache: AccountCache,
) : ViewModel() {
    val preferences: StateFlow<UiPreferences> = container.preferences.state

    val syncState: StateFlow<SyncStateEntity?> = cache.repository.observeSyncState()
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), null)

    private val _message = MutableStateFlow<UiMessage?>(null)
    val message: StateFlow<UiMessage?> = _message

    val versionName: String = BuildConfig.VERSION_NAME
    val pairingHost: String = BuildConfig.PAIRING_HOST
    val serverUrl: String = cache.account.serverUrl

    /** 规范化后等于内置正式地址：设置页显示「默认服务器」而不是域名。 */
    val usesDefaultServer: Boolean =
        ServerChoices.isDefaultServer(cache.account.serverUrl, BuildConfig.DEFAULT_SERVER_URL)

    /** 本机（离线）账户：隐藏同步分区，服务器行显示“本机”，提供退出离线入口。 */
    val isLocal: Boolean = cache.account.isLocal

    fun exitLocalMode() {
        viewModelScope.launch {
            try {
                container.exitLocalMode()
            } catch (e: CancellationException) {
                throw e
            } catch (e: Throwable) {
                _message.value = UiMessage.detail(
                    R.string.error_generic_detail,
                    e.message ?: e::class.java.simpleName,
                )
            }
        }
    }

    fun setTheme(mode: ThemeMode) = container.preferences.setThemeMode(mode)

    fun setDynamicColor(enabled: Boolean) = container.preferences.setDynamicColor(enabled)

    fun setLanguage(mode: LanguageMode) = container.preferences.setLanguage(mode)

    fun setSyncMode(mode: SyncMode) = container.preferences.setSyncMode(mode)

    fun setSyncInterval(minutes: Int) = container.preferences.setSyncInterval(minutes)

    fun setSyncWifiOnly(enabled: Boolean) = container.preferences.setSyncWifiOnly(enabled)


    /**
     * 只清当前账号的任务投影、附件元数据与已下载文件、同步游标/epoch 和 outbox。
     * [LocalDataClearMode.KEEP_SESSION] 清完立即重新引导拉取；[LocalDataClearMode.SIGN_OUT]
     * 清完走既有退出流程。主题、取色、语言与关于页属于全局设置，不在清理范围。
     */
    fun clearLocalData(mode: LocalDataClearMode) {
        viewModelScope.launch {
            try {
                val result = when (mode) {
                    LocalDataClearMode.KEEP_SESSION -> container.clearLocalData(cache.account)
                    LocalDataClearMode.SIGN_OUT -> container.clearLocalDataAndSignOut(cache.account)
                }
                _message.value = resultMessage(mode, result)
            } catch (e: CancellationException) {
                throw e
            } catch (e: Throwable) {
                _message.value = UiMessage.detail(
                    R.string.error_generic_detail,
                    e.message ?: e::class.java.simpleName,
                )
            }
        }
    }

    private fun resultMessage(mode: LocalDataClearMode, result: LocalDataClearResult): UiMessage = when {
        result.failedPaths.isNotEmpty() -> UiMessage.detail(
            R.string.settings_clear_partial,
            summarize(result.failedPaths),
        )
        result.rebootstrapError != null -> UiMessage.detail(
            R.string.settings_clear_rebootstrap_failed,
            result.rebootstrapError,
        )
        // 本机模式清库没有服务端可引导，也不能用“同步待办”误导用户。
        cache.account.isLocal -> UiMessage.code(R.string.settings_local_cleared)
        mode == LocalDataClearMode.SIGN_OUT && result.signedOut ->
            UiMessage.code(R.string.settings_clear_signed_out)
        mode == LocalDataClearMode.SIGN_OUT ->
            UiMessage.code(R.string.settings_cache_cleared)
        result.rebootstrap is SyncOutcome.Success ->
            UiMessage.code(R.string.settings_clear_kept)
        else ->
            UiMessage.code(R.string.settings_clear_sync_pending)
    }

    /** 失败路径可能很多，界面只列前几条并注明总数，完整路径留在日志与返回值里。 */
    private fun summarize(paths: List<String>): String {
        val shown = paths.take(MAX_SHOWN_PATHS).joinToString("、")
        val hidden = paths.size - MAX_SHOWN_PATHS
        return if (hidden <= 0) shown else "$shown …(+$hidden)"
    }

    fun consumeMessage() {
        _message.value = null
    }

    private companion object {
        const val MAX_SHOWN_PATHS = 3
    }
}
