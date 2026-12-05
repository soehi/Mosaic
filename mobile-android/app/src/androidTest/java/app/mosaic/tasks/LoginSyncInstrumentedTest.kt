package app.mosaic.tasks

import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.test.ext.junit.runners.AndroidJUnit4
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

/**
 * 真机/模拟器端到端验证（M1）：
 * 登录 → 只读同步 → 三个分区 → 附件元数据。
 *
 * 前置：
 * - 本机服务端 `http://127.0.0.1:5080`，测试用户 m1@example.com；
 * - `adb reverse tcp:5080 tcp:5080`；
 * - 服务端已有 4 个任务（见 docs/implementation-status.md）。
 */
@RunWith(AndroidJUnit4::class)
class LoginSyncInstrumentedTest {
    @get:Rule
    val compose = createAndroidComposeRule<MainActivity>()

    @Test
    fun signsInSyncsAndShowsAllScopes() {
        compose.signOutIfActive()
        compose.signInM1()

        compose.waitUntil(timeoutMillis = 30_000) {
            compose.onAllNodesWithText("准备本周演示").fetchSemanticsNodes().isNotEmpty()
        }
        compose.onNodeWithText("准备本周演示").assertIsDisplayed()

        compose.onNodeWithText("已完成").performClick()
        compose.waitUntil(timeoutMillis = 10_000) {
            compose.onAllNodesWithText("整理同步契约").fetchSemanticsNodes().isNotEmpty()
        }
        compose.onNodeWithText("整理同步契约").assertIsDisplayed()

        compose.onNodeWithText("已归档").performClick()
        compose.waitUntil(timeoutMillis = 10_000) {
            compose.onAllNodesWithText("旧版迁移清单").fetchSemanticsNodes().isNotEmpty()
        }
        compose.onNodeWithText("旧版迁移清单").assertIsDisplayed()

        compose.onNodeWithText("未完成").performClick()
        compose.waitUntil(timeoutMillis = 10_000) {
            compose.onAllNodesWithText("带附件的任务").fetchSemanticsNodes().isNotEmpty()
        }
        compose.onNodeWithText("带附件的任务").performClick()
        compose.waitUntil(timeoutMillis = 10_000) {
            compose.onAllNodesWithText("weekly-report.pdf").fetchSemanticsNodes().isNotEmpty()
        }
        compose.onNodeWithText("weekly-report.pdf").assertIsDisplayed()
        compose.onNodeWithText("只读预览，编辑将在后续里程碑提供。").assertIsDisplayed()
    }
}
