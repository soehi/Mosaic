package app.mosaic.tasks

import android.content.Context
import android.net.Uri
import androidx.compose.ui.test.assertCountEquals
import androidx.compose.ui.test.assertIsSelected
import androidx.compose.ui.test.assertTextContains
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithTag
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performTextReplacement
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import app.mosaic.tasks.ui.auth.AuthViewModel
import app.mosaic.tasks.ui.auth.ServerChoice
import org.junit.Assert.assertEquals
import org.junit.Rule
import org.junit.Test
import org.junit.rules.ExternalResource
import org.junit.runner.RunWith

/**
 * 「默认服务器 / 其他服务器」黑盒验收（M1 前置：仅登录页，不需要服务端）。
 *
 * 覆盖：首启默认选中且无地址输入框、语义树不出现默认域名；
 * 切「其他服务器」后输入框出现且空地址被拒绝；自填地址重启后仍为「其他服务器」并预填；
 * 切回默认后输入框消失。运行前建议 `adb shell pm clear app.mosaic.tasks.debug`。
 */
@RunWith(AndroidJUnit4::class)
class ServerChoiceInstrumentedTest {
    private val context: Context
        get() = InstrumentationRegistry.getInstrumentation().targetContext

    private val prefs
        get() = context.getSharedPreferences("mosaic.ui.v1", Context.MODE_PRIVATE)

    /** 必须在 Activity 启动前清掉上次服务器，保证「首启」语义。 */
    @get:Rule(order = 0)
    val resetLastServer = object : ExternalResource() {
        override fun before() {
            prefs.edit().remove("lastServer").commit()
        }
    }

    @get:Rule(order = 1)
    val compose = createAndroidComposeRule<MainActivity>()

    @Test
    fun defaultServerIsSelectedAndOtherServerValidatesAndPersists() {
        compose.waitUntil(timeoutMillis = 15_000) {
            compose.onAllNodesWithTag("auth_email").fetchSemanticsNodes().isNotEmpty()
        }

        // 1. 首启：默认服务器选中、没有地址输入框、语义树无域名。
        compose.onNodeWithTag("auth_server_default").assertIsSelected()
        compose.onAllNodesWithTag("auth_server").assertCountEquals(0)
        val defaultHost = Uri.parse(BuildConfig.DEFAULT_SERVER_URL).host.orEmpty()
        assertEquals(true, defaultHost.isNotEmpty())
        compose.onAllNodesWithText(defaultHost, substring = true).assertCountEquals(0)

        // 2. 切换保留邮箱与密码。
        compose.onNodeWithTag("auth_email").performTextReplacement("probe@example.com")
        compose.onNodeWithTag("auth_password").performTextReplacement("Mosaic-M1-Password")
        compose.onNodeWithTag("auth_server_other").performClick()
        compose.waitUntil(timeoutMillis = 5_000) {
            compose.onAllNodesWithTag("auth_server").fetchSemanticsNodes().isNotEmpty()
        }
        compose.onNodeWithTag("auth_server_other").assertIsSelected()
        compose.onNodeWithTag("auth_email").assertTextContains("probe@example.com")
        compose.onNodeWithTag("auth_password").assertTextContains("Mosaic-M1-Password")

        // 3. 空地址提交：显示 error_server_invalid，不发起连接。
        compose.onNodeWithTag("auth_submit").performClick()
        val invalid = context.getString(R.string.error_server_invalid)
        compose.waitUntil(timeoutMillis = 5_000) {
            compose.onAllNodesWithText(invalid).fetchSemanticsNodes().isNotEmpty()
        }

        // 4. 填回环地址后写入本机偏好（重启预填的依据）。
        val loopback = "http://127.0.0.1:5080/"
        compose.onNodeWithTag("auth_server").performTextReplacement(loopback)
        compose.waitForIdle()
        assertEquals(loopback, prefs.getString("lastServer", null))

        // 5. 新建 ViewModel 模拟进程重启：从持久化值恢复为 OTHER 并预填。
        val restarted = AuthViewModel((context.applicationContext as MosaicApplication).container)
        assertEquals(ServerChoice.OTHER, restarted.state.value.serverChoice)
        assertEquals(loopback, restarted.state.value.serverAddress)

        // 6. 重建 Activity 后 UI 仍为 OTHER 且预填。
        compose.activityRule.scenario.recreate()
        compose.waitUntil(timeoutMillis = 15_000) {
            compose.onAllNodesWithTag("auth_email").fetchSemanticsNodes().isNotEmpty()
        }
        compose.onNodeWithTag("auth_server_other").assertIsSelected()
        compose.onNodeWithTag("auth_server").assertTextContains(loopback)

        // 7. 切回默认：输入框消失、错误清空、默认选中。
        compose.onNodeWithTag("auth_server_default").performClick()
        compose.waitUntil(timeoutMillis = 5_000) {
            compose.onAllNodesWithTag("auth_server").fetchSemanticsNodes().isEmpty()
        }
        compose.onNodeWithTag("auth_server_default").assertIsSelected()
        compose.onAllNodesWithText(invalid).assertCountEquals(0)
    }
}
