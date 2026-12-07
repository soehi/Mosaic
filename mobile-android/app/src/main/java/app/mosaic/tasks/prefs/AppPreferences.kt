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

/** 自动周期同步模式。 */
enum class SyncMode(val storage: String) {
    AUTOMATIC("automatic"),
    MANUAL("manual");

    companion object {
        fun from(value: String?): SyncMode = entries.firstOrNull { it.storage == value } ?: AUTOMATIC
    }
}

/**
 * 周期同步偏好。默认自动、15 分钟、仅 Wi-Fi；
 * [intervalMinutes] 只接受 [INTERVAL_MINUTES]，其他值回落默认周期。
 */
data class SyncPreferences(
    val mode: SyncMode = SyncMode.AUTOMATIC,
    val intervalMinutes: Int = DEFAULT_INTERVAL_MINUTES,
    val wifiOnly: Boolean = true,
) {
    companion object {
        val INTERVAL_MINUTES = listOf(15, 30, 60)
        const val DEFAULT_INTERVAL_MINUTES = 15

        fun normalizeInterval(value: Int?): Int =
            value?.takeIf { it in INTERVAL_MINUTES } ?: DEFAULT_INTERVAL_MINUTES
    }
}

data class UiPreferences(
    val themeMode: ThemeMode = ThemeMode.SYSTEM,
    val dynamicColor: Boolean = true,
    val language: LanguageMode = LanguageMode.SYSTEM,
    val sync: SyncPreferences = SyncPreferences(),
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
            sync = SyncPreferences(
                mode = SyncMode.from(prefs.getString(KEY_SYNC_MODE, null)),
                intervalMinutes = SyncPreferences.normalizeInterval(
                    if (prefs.contains(KEY_SYNC_INTERVAL)) prefs.getInt(KEY_SYNC_INTERVAL, 0) else null,
                ),
                wifiOnly = prefs.getBoolean(KEY_SYNC_WIFI_ONLY, true),
            ),
        ),
    )
    val state: StateFlow<UiPreferences> = _state.asStateFlow()

    var lastServer: String
        get() = prefs.getString(KEY_LAST_SERVER, "") ?: ""
        set(value) {
            prefs.edit().putString(KEY_LAST_SERVER, value.trim()).apply()
        }

    /**
     * 本机（离线）模式标记。启动时优先于 [lastServer] 恢复；进程重建后仍停留本机模式。
     * 登录/注册/配对成功接管会话或用户主动退出离线时清除。
     * 不进入 [state]：同步编排只依赖会话状态，本机模式本身不触发界面偏好刷新。
     */
    var localMode: Boolean
        get() = prefs.getBoolean(KEY_LOCAL_MODE, false)
        set(value) {
            prefs.edit().putBoolean(KEY_LOCAL_MODE, value).apply()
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

    fun setSyncMode(mode: SyncMode) {
        prefs.edit().putString(KEY_SYNC_MODE, mode.storage).apply()
        _state.value = _state.value.copy(sync = _state.value.sync.copy(mode = mode))
    }

    fun setSyncInterval(minutes: Int) {
        val normalized = SyncPreferences.normalizeInterval(minutes)
        prefs.edit().putInt(KEY_SYNC_INTERVAL, normalized).apply()
        _state.value = _state.value.copy(sync = _state.value.sync.copy(intervalMinutes = normalized))
    }

    fun setSyncWifiOnly(enabled: Boolean) {
        prefs.edit().putBoolean(KEY_SYNC_WIFI_ONLY, enabled).apply()
        _state.value = _state.value.copy(sync = _state.value.sync.copy(wifiOnly = enabled))
    }

    companion object {
        private const val PREFS_NAME = "mosaic.ui.v1"
        private const val KEY_THEME = "themeMode"
        private const val KEY_DYNAMIC_COLOR = "dynamicColor"
        private const val KEY_LANGUAGE = "language"
        private const val KEY_LAST_SERVER = "lastServer"
        private const val KEY_LOCAL_MODE = "localMode"
        private const val KEY_SYNC_MODE = "syncMode"
        private const val KEY_SYNC_INTERVAL = "syncIntervalMinutes"
        private const val KEY_SYNC_WIFI_ONLY = "syncWifiOnly"
    }
}
