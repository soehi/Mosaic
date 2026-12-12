package app.mosaic.tasks.ui.settings

import app.mosaic.tasks.R
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * 设置页「关于」不再显示客户端版本：
 * - `SettingsViewModel` 不再暴露 `versionName`；
 * - `settings_version` 字符串资源连同两套语言一起移除。
 * 版本号本身仍由 `BuildConfig.VERSION_NAME` 供更新检查、设备标识与 User-Agent 使用。
 */
class SettingsVersionTest {
    @Test
    fun `settings view model no longer exposes version name`() {
        val members = SettingsViewModel::class.java.declaredMethods.map { it.name } +
            SettingsViewModel::class.java.declaredFields.map { it.name }

        assertFalse("getVersionName" in members)
        assertFalse("versionName" in members)
    }

    @Test
    fun `settings version string resource is removed`() {
        val field = runCatching { R.string::class.java.getDeclaredField("settings_version") }

        assertTrue(field.isFailure)
    }
}
