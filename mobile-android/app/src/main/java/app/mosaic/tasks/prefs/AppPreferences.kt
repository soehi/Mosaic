package app.mosaic.tasks.prefs

import android.content.Context
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import java.util.Locale

enum class ThemeMode(val storage: String) {
    SYSTEM("system"),
    LIGHT("light"),
    DARK("dark");

    companion object {
        fun from(value: String?): ThemeMode = entries.firstOrNull { it.storage == value } ?: SYSTEM
    }
}

enum class LanguageMode(val storage: String) {
    SYSTEM("system"),
    CHINESE("zh"),
    ENGLISH("en");

    companion object {
        fun from(value: String?): LanguageMode = entries.firstOrNull { it.storage == value } ?: SYSTEM

        fun localeOf(mode: LanguageMode): Locale? = when (mode) {
            SYSTEM -> null
            CHINESE -> Locale.SIMPLIFIED_CHINESE
            ENGLISH -> Locale.ENGLISH
        }
    }
}

data class UiPreferences(
    val themeMode: ThemeMode = ThemeMode.SYSTEM,
    val dynamicColor: Boolean = true,
    val language: LanguageMode = LanguageMode.SYSTEM,
)

/**
 * 界面偏好与“上次服务器地址”。地址只用于预填输入框，不代表自动连接；
 * 令牌不在这里，见 core 的 KeystoreTokenStore。
 */
class AppPreferences(context: Context) {
    private val prefs = context.applicationContext
        .getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

    private val _state = MutableStateFlow(
        UiPreferences(
            themeMode = ThemeMode.from(prefs.getString(KEY_THEME, null)),
            dynamicColor = prefs.getBoolean(KEY_DYNAMIC_COLOR, true),
            language = LanguageMode.from(prefs.getString(KEY_LANGUAGE, null)),
        ),
    )
    val state: StateFlow<UiPreferences> = _state.asStateFlow()

    var lastServer: String
        get() = prefs.getString(KEY_LAST_SERVER, "") ?: ""
        set(value) {
            prefs.edit().putString(KEY_LAST_SERVER, value.trim()).apply()
        }

    fun setThemeMode(mode: ThemeMode) {
        prefs.edit().putString(KEY_THEME, mode.storage).apply()
        _state.value = _state.value.copy(themeMode = mode)
    }

    fun setDynamicColor(enabled: Boolean) {
        prefs.edit().putBoolean(KEY_DYNAMIC_COLOR, enabled).apply()
        _state.value = _state.value.copy(dynamicColor = enabled)
    }

    fun setLanguage(mode: LanguageMode) {
        prefs.edit().putString(KEY_LANGUAGE, mode.storage).apply()
        _state.value = _state.value.copy(language = mode)
    }

    companion object {
        private const val PREFS_NAME = "mosaic.ui.v1"
        private const val KEY_THEME = "themeMode"
        private const val KEY_DYNAMIC_COLOR = "dynamicColor"
        private const val KEY_LANGUAGE = "language"
        private const val KEY_LAST_SERVER = "lastServer"
    }
}
