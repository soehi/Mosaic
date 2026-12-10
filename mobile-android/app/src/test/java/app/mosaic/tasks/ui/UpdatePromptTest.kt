package app.mosaic.tasks.ui

import app.mosaic.tasks.core.network.UpdateChecker
import app.mosaic.tasks.core.wire.AndroidReleaseDto
import app.mosaic.tasks.core.wire.UpdateLatestDto
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test
import java.io.IOException

/** App 侧更新检查入口：失败静默与「每个进程最多提示一次」。 */
class UpdatePromptTest {
    private val server = "https://mosaic.bansonic.top/"
    private val newer = UpdateLatestDto(
        android = AndroidReleaseDto(version = "0.6.0", versionCode = 26),
    )

    private fun checker(fetch: suspend (String) -> UpdateLatestDto?) = UpdateChecker(
        currentVersionCode = 25,
        currentVersionName = "0.5.0",
        fetch = fetch,
    )

    @Test
    fun `network failure is silent`() = runTest {
        val check = checker { throw IOException("down") }
        assertNull(check.check(server))
    }

    @Test
    fun `parse failure is silent`() = runTest {
        val check = checker { throw IllegalArgumentException("unexpected JSON") }
        assertNull(check.check(server))
    }

    @Test
    fun `same process prompts at most once`() = runTest {
        var calls = 0
        val check = checker {
            calls++
            newer
        }

        val first = check.check(server)
        assertEquals("0.6.0", first?.versionName)
        assertEquals("https://mosaic.bansonic.top/device/mobile.apk", first?.downloadUrl)

        // 已提示后再次调用：不再抓取，也不再返回提示（对应返回键/稍后/关闭后不重复弹出）。
        assertNull(check.check(server))
        assertNull(check.check(server))
        assertEquals(1, calls)
    }

    @Test
    fun `failed check does not consume the prompt`() = runTest {
        var fail = true
        val check = checker {
            if (fail) throw IOException("down") else newer
        }

        assertNull(check.check(server))
        fail = false
        assertEquals("0.6.0", check.check(server)?.versionName)
        // 成功提示后仍保持“每进程一次”。
        assertNull(check.check(server))
    }

    @Test
    fun `up to date server yields no prompt`() = runTest {
        val current = UpdateLatestDto(
            android = AndroidReleaseDto(version = "0.5.0", versionCode = 25),
        )
        assertNull(checker { current }.check(server))
    }
}
