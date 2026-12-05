package app.mosaic.tasks.prefs

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test
import java.util.Locale

class PreferencesTest {
    @Test
    fun themeModeFallsBackToSystem() {
        assertEquals(ThemeMode.SYSTEM, ThemeMode.from(null))
        assertEquals(ThemeMode.SYSTEM, ThemeMode.from("unexpected"))
        assertEquals(ThemeMode.DARK, ThemeMode.from("dark"))
        assertEquals(ThemeMode.LIGHT, ThemeMode.from("light"))
    }

    @Test
    fun languageModeMapsToLocales() {
        assertEquals(LanguageMode.SYSTEM, LanguageMode.from(null))
        assertEquals(LanguageMode.CHINESE, LanguageMode.from("zh"))
        assertEquals(LanguageMode.ENGLISH, LanguageMode.from("en"))
        assertNull(LanguageMode.localeOf(LanguageMode.SYSTEM))
        assertEquals(Locale.SIMPLIFIED_CHINESE, LanguageMode.localeOf(LanguageMode.CHINESE))
        assertEquals(Locale.ENGLISH, LanguageMode.localeOf(LanguageMode.ENGLISH))
    }
}
