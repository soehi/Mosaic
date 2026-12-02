package app.mosaic.tasks

import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithText
import androidx.test.ext.junit.runners.AndroidJUnit4
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

/**
 * 旧版服务端（能力探测 epoch 固定为 "ready"）兼容回归：
 * 与 [LoginSyncInstrumentedTest] 相同的登录与只读同步，只把服务端换到 5090。
 *
 * 前置：旧版服务端 `http://127.0.0.1:5090`，测试用户 m1@example.com；
 * `adb reverse tcp:5090 tcp:5090`，并在运行前 `pm clear app.mosaic.tasks.debug`。
 */
@RunWith(AndroidJUnit4::class)
class LegacyServerInstrumentedTest {
    @get:Rule
    val compose = createAndroidComposeRule<MainActivity>()

    @Test
    fun legacyCapabilitiesEpochStillSyncsTasks() {
        compose.signInM1(server = "http://127.0.0.1:5090")

        compose.waitUntil(timeoutMillis = 20_000) {
            compose.onAllNodesWithText("Alpha release checklist").fetchSemanticsNodes().isNotEmpty()
        }
        compose.onNodeWithText("Alpha release checklist").assertIsDisplayed()
    }
}
