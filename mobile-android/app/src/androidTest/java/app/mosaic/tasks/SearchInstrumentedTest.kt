package app.mosaic.tasks

import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithTag
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performTextReplacement
import androidx.test.ext.junit.runners.AndroidJUnit4
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

/** 搜索只读缓存：输入 ASCII 关键字后只保留匹配任务，清空后恢复。 */
@RunWith(AndroidJUnit4::class)
class SearchInstrumentedTest {
    @get:Rule
    val compose = createAndroidComposeRule<MainActivity>()

    @Test
    fun searchFiltersCachedTasks() {
        signInIfNeeded()
        compose.waitUntil(timeoutMillis = 20_000) {
            compose.onAllNodesWithText("准备本周演示").fetchSemanticsNodes().isNotEmpty()
        }

        compose.onNodeWithTag("tasks_search").performTextReplacement("Alpha")
        compose.waitUntil(timeoutMillis = 10_000) {
            compose.onAllNodesWithText("Alpha release checklist").fetchSemanticsNodes().isNotEmpty()
        }
        assert(compose.onAllNodesWithText("准备本周演示").fetchSemanticsNodes().isEmpty()) {
            "不匹配的任务应被过滤"
        }

        compose.onNodeWithTag("tasks_search").performTextReplacement("")
        compose.waitUntil(timeoutMillis = 10_000) {
            compose.onAllNodesWithText("准备本周演示").fetchSemanticsNodes().isNotEmpty()
        }
    }

    private fun signInIfNeeded() {
        compose.waitUntil(timeoutMillis = 20_000) {
            compose.onAllNodesWithTag("auth_server_default").fetchSemanticsNodes().isNotEmpty() ||
                compose.onAllNodesWithTag("tasks_search").fetchSemanticsNodes().isNotEmpty()
        }
        if (compose.onAllNodesWithTag("tasks_search").fetchSemanticsNodes().isNotEmpty()) return
        // 登录页默认使用内置正式服务器；测试服务端先切到「其他服务器」。
        compose.onNodeWithTag("auth_server_other").performClick()
        compose.waitUntil(timeoutMillis = 5_000) {
            compose.onAllNodesWithTag("auth_server").fetchSemanticsNodes().isNotEmpty()
        }
        compose.onNodeWithTag("auth_server").performTextReplacement("http://127.0.0.1:5080")
        compose.onNodeWithTag("auth_email").performTextReplacement("m1@example.com")
        compose.onNodeWithTag("auth_password").performTextReplacement("Mosaic-M1-Password")
        compose.onNodeWithTag("auth_submit").performClick()
    }
}
