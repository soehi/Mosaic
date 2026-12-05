package app.mosaic.tasks.ui.settings

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import app.mosaic.tasks.AccountCache
import app.mosaic.tasks.AppContainer
import app.mosaic.tasks.BuildConfig
import app.mosaic.tasks.R
import app.mosaic.tasks.core.data.db.SyncStateEntity
import app.mosaic.tasks.prefs.LanguageMode
import app.mosaic.tasks.prefs.SyncMode
import app.mosaic.tasks.prefs.ThemeMode
import app.mosaic.tasks.prefs.UiPreferences
import app.mosaic.tasks.ui.UiMessage
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch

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

    fun setTheme(mode: ThemeMode) = container.preferences.setThemeMode(mode)

    fun setDynamicColor(enabled: Boolean) = container.preferences.setDynamicColor(enabled)

    fun setLanguage(mode: LanguageMode) = container.preferences.setLanguage(mode)

    fun setSyncMode(mode: SyncMode) = container.preferences.setSyncMode(mode)

    fun setSyncInterval(minutes: Int) = container.preferences.setSyncInterval(minutes)

    fun setSyncWifiOnly(enabled: Boolean) = container.preferences.setSyncWifiOnly(enabled)

    fun clearCache() {
        viewModelScope.launch {
            try {
                cache.repository.clearCache()
                _message.value = UiMessage.code(R.string.settings_cache_cleared)
            } catch (e: CancellationException) {
                throw e
            } catch (e: Throwable) {
                _message.value = UiMessage.detail(R.string.error_generic_detail, e.message)
            }
        }
    }

    fun consumeMessage() {
        _message.value = null
    }
}
