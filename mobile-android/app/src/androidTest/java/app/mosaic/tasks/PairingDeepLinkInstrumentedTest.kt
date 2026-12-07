package app.mosaic.tasks

import android.content.Intent
import android.net.Uri
import androidx.compose.ui.test.assertCountEquals
import androidx.compose.ui.test.assertIsSelected
import androidx.compose.ui.test.assertTextContains
import androidx.compose.ui.test.junit4.createEmptyComposeRule
import androidx.compose.ui.test.onAllNodesWithTag
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithTag
import androidx.test.core.app.ActivityScenario
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import org.junit.Assert.assertEquals
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

/**
 * 配对深链的服务器归属：
 * - 官方桌面二维码（内置正式 host）→ 配对页默认服务器选中、不显示地址输入框、语义树无域名；
 * - 自定义 host → 切「其他服务器」并预填。
 *
 * 运行前 `adb shell pm clear app.mosaic.tasks.debug`，保证停留在未登录的登录页。
 */
@RunWith(AndroidJUnit4::class)
class PairingDeepLinkInstrumentedTest {
    @get:Rule
    val compose = createEmptyComposeRule()

    @Test
    fun officialPairingDeepLinkUsesDefaultServerWithoutDomain() {
        val reference = "A".repeat(43)
        val url = "https://${BuildConfig.PAIRING_HOST}/device/mobile/connect#$reference"
        launch(url).use {
            compose.waitUntil(timeoutMillis = 15_000) {
                compose.onAllNodesWithTag("pairing_server_default").fetchSemanticsNodes().isNotEmpty()
            }

            compose.onNodeWithTag("pairing_server_default").assertIsSelected()
            compose.onAllNodesWithTag("pairing_server").assertCountEquals(0)
            compose.onAllNodesWithTag("auth_server").assertCountEquals(0)
            compose.onAllNodesWithText(BuildConfig.PAIRING_HOST, substring = true)
                .assertCountEquals(0)
            val defaultHost = Uri.parse(BuildConfig.DEFAULT_SERVER_URL).host.orEmpty()
            assertEquals(true, defaultHost.isNotEmpty())
            compose.onAllNodesWithText(defaultHost, substring = true).assertCountEquals(0)
        }
    }

    @Test
    fun customPairingDeepLinkSelectsOtherServerAndPrefills() {
        val reference = "B".repeat(43)
        val url = "https://staging.example.com/device/mobile/connect#$reference"
        launch(url).use {
            compose.waitUntil(timeoutMillis = 15_000) {
                compose.onAllNodesWithTag("pairing_server_other").fetchSemanticsNodes().isNotEmpty()
            }

            compose.onNodeWithTag("pairing_server_other").assertIsSelected()
            compose.onNodeWithTag("pairing_server")
                .assertTextContains("https://staging.example.com", substring = true)
        }
    }

    private fun launch(url: String): ActivityScenario<MainActivity> {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val intent = Intent(Intent.ACTION_VIEW, Uri.parse(url)).apply {
            setClassName(context, MainActivity::class.java.name)
        }
        return ActivityScenario.launch(intent)
    }
}
