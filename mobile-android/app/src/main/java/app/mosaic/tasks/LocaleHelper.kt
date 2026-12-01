package app.mosaic.tasks

import android.content.Context
import android.content.res.Configuration
import android.os.LocaleList
import app.mosaic.tasks.prefs.LanguageMode

object LocaleHelper {
    /** 选择非“跟随系统”语言时，用该模式覆盖 Activity 的基础 Context。 */
    fun wrap(base: Context, mode: LanguageMode): Context {
        val locale = LanguageMode.localeOf(mode) ?: return base
        val configuration = Configuration(base.resources.configuration)
        configuration.setLocale(locale)
        configuration.setLocales(LocaleList(locale))
        return base.createConfigurationContext(configuration)
    }
}
