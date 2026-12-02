package app.mosaic.tasks

import androidx.compose.ui.test.hasAnyAncestor
import androidx.compose.ui.test.hasScrollAction
import androidx.compose.ui.test.hasText
import androidx.compose.ui.test.isDialog
import androidx.compose.ui.test.junit4.ComposeTestRule
import androidx.compose.ui.test.onAllNodesWithTag
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performScrollToNode
import androidx.compose.ui.test.performTextReplacement

internal fun ComposeTestRule.signOutIfActive() {
    waitUntil(timeoutMillis = 15_000) {
        onAllNodesWithTag("auth_email").fetchSemanticsNodes().isNotEmpty() ||
            onAllNodesWithText("账户").fetchSemanticsNodes().isNotEmpty()
    }
    if (onAllNodesWithTag("auth_email").fetchSemanticsNodes().isNotEmpty()) return

    onNodeWithText("账户").performClick()
    onNode(hasScrollAction()).performScrollToNode(hasText("退出登录"))
    onNodeWithText("退出登录").performClick()
    waitUntil(timeoutMillis = 15_000) {
        onAllNodesWithText("确认退出登录？").fetchSemanticsNodes().isNotEmpty()
    }
    onNode(hasText("退出登录") and hasAnyAncestor(isDialog())).performClick()
}

internal fun ComposeTestRule.signInM1(
    email: String = "m1@example.com",
    server: String = "http://127.0.0.1:5080",
) {
    waitUntil(timeoutMillis = 15_000) {
        onAllNodesWithTag("auth_email").fetchSemanticsNodes().isNotEmpty()
    }
    onNodeWithTag("auth_server").performTextReplacement(server)
    onNodeWithTag("auth_email").performTextReplacement(email)
    onNodeWithTag("auth_password").performTextReplacement("Mosaic-M1-Password")
    onNodeWithTag("auth_submit").performClick()
}
