package app.mosaic.tasks

import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithText
import androidx.test.ext.junit.runners.AndroidJUnit4
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

/** 需要本地联调库中的 M1 样本账号和同一服务器上的空任务账号。 */
@RunWith(AndroidJUnit4::class)
class AccountCacheInstrumentedTest {
    @get:Rule
    val compose = createAndroidComposeRule<MainActivity>()

    @Test
    fun switchesAccountsWithoutSharingTasks() {
        compose.signOutIfActive()
        compose.signInM1()
        waitForText("准备本周演示")
        compose.signOutIfActive()
        compose.signInM1("m1-empty@example.com")
        waitForText("没有未完成任务。")
        compose.onNodeWithText("准备本周演示").assertDoesNotExist()
        compose.onNodeWithText("带附件的任务").assertDoesNotExist()

        compose.signOutIfActive()
        compose.signInM1()
        waitForText("准备本周演示")
    }

    private fun waitForText(text: String) {
        compose.waitUntil(timeoutMillis = 20_000) {
            compose.onAllNodesWithText(text).fetchSemanticsNodes().isNotEmpty()
        }
    }
}
