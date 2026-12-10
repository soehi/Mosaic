package app.mosaic.tasks.core.network

import app.mosaic.tasks.core.wire.AndroidReleaseDto
import app.mosaic.tasks.core.wire.UpdateLatestDto
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** N46 更新提示：versionCode 优先、versionName 回退与下载地址拼接的纯函数覆盖。 */
class UpdateCheckTest {
    private val currentCode = 25
    private val currentName = "0.5.0"
    private val server = "https://mosaic.bansonic.top/"

    private fun latest(version: String, versionCode: Int?): UpdateLatestDto =
        UpdateLatestDto(android = AndroidReleaseDto(version = version, versionCode = versionCode))

    private fun evaluate(version: String, versionCode: Int?, baseUrl: String = server): UpdatePrompt? =
        UpdateCheck.evaluate(
            latest = latest(version, versionCode),
            currentVersionCode = currentCode,
            currentVersionName = currentName,
            serverUrl = baseUrl,
        )

    @Test
    fun `higher versionCode prompts`() {
        val prompt = evaluate("0.6.0", currentCode + 1)
        assertEquals("0.6.0", prompt?.versionName)
        assertEquals("https://mosaic.bansonic.top/device/mobile.apk", prompt?.downloadUrl)
    }

    @Test
    fun `equal or lower versionCode never prompts even with higher versionName`() {
        // versionCode 存在时以它为准：名称更高也不提示。
        assertNull(evaluate("9.0.0", currentCode))
        assertNull(evaluate("9.0.0", currentCode - 1))
    }

    @Test
    fun `missing versionCode falls back to versionName comparison`() {
        val higher = evaluate("0.5.1", null)
        assertEquals("0.5.1", higher?.versionName)

        assertNull(evaluate("0.5.0", null))
        assertNull(evaluate("0.4.9", null))
        // 位数按数值而非字典序比较。
        assertEquals("0.10.0", evaluate("0.10.0", null)?.versionName)
    }

    @Test
    fun `missing versionCode ignores unparseable versionName`() {
        assertNull(evaluate("1.2", null))
        assertNull(evaluate("", null))
        assertNull(
            UpdateCheck.evaluate(
                latest = latest("0.6.0", null),
                currentVersionCode = currentCode,
                currentVersionName = "dev",
                serverUrl = server,
            ),
        )
    }

    @Test
    fun `null manifest or android section is skipped`() {
        assertNull(
            UpdateCheck.evaluate(
                latest = null,
                currentVersionCode = currentCode,
                currentVersionName = currentName,
                serverUrl = server,
            ),
        )
        assertNull(
            UpdateCheck.evaluate(
                latest = UpdateLatestDto(android = null),
                currentVersionCode = currentCode,
                currentVersionName = currentName,
                serverUrl = server,
            ),
        )
    }

    @Test
    fun `version name comparison keeps build suffix out of the numeric triple`() {
        assertEquals(true, UpdateCheck.isVersionNameNewer("0.5.1", "0.5.0-debug"))
        assertEquals(false, UpdateCheck.isVersionNameNewer("0.5.0", "0.5.0-debug"))
        assertEquals(false, UpdateCheck.isVersionNameNewer("0.4.9", "0.5.0+42"))
        assertNull(UpdateCheck.isVersionNameNewer("bad", "0.5.0"))
    }

    @Test
    fun `download url handles trailing slash and scheme`() {
        assertEquals(
            "https://host/device/mobile.apk",
            UpdateCheck.downloadUrl("https://host"),
        )
        assertEquals(
            "https://host/device/mobile.apk",
            UpdateCheck.downloadUrl("https://host/"),
        )
        assertEquals(
            "http://host:5080/device/mobile.apk",
            UpdateCheck.downloadUrl("http://host:5080/"),
        )
        // 部署路径前缀原样保留。
        assertEquals(
            "https://host/mosaic/device/mobile.apk",
            UpdateCheck.downloadUrl("https://host/mosaic/"),
        )
    }
}
