package app.mosaic.tasks

import android.content.Context
import android.widget.FrameLayout
import android.widget.TextView
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithText
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import app.mosaic.tasks.widget.TaskWidgets
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

/**
 * 桌面小组件的数据与渲染验证：
 * 登录后读取当前账号缓存，未被相机或 Launcher 依赖。
 */
@RunWith(AndroidJUnit4::class)
class TaskWidgetInstrumentedTest {
    @get:Rule
    val compose = createAndroidComposeRule<MainActivity>()

    private val context: Context = InstrumentationRegistry.getInstrumentation().targetContext

    @Test
    fun widgetShowsCurrentAccountPendingTasks() {
        compose.signOutIfActive()
        compose.signInM1()
        compose.waitUntil(timeoutMillis = 30_000) {
            compose.onAllNodesWithText("准备本周演示").fetchSemanticsNodes().isNotEmpty()
        }

        val snapshot = runBlocking { TaskWidgets.snapshot(context) }
        assertTrue(snapshot.signedIn)
        assertTrue(snapshot.pendingCount >= 1)
        assertTrue(snapshot.titles.isNotEmpty())

        val rendered = TaskWidgets.render(context, snapshot).apply(context, FrameLayout(context))
        val count = rendered.findViewById<TextView>(R.id.widget_count).text.toString()
        assertTrue(count.contains(snapshot.pendingCount.toString()))
        assertEquals(
            snapshot.titles.first(),
            rendered.findViewById<TextView>(R.id.widget_task_1).text.toString(),
        )
        assertEquals(
            context.getString(R.string.widget_open_hint),
            rendered.findViewById<TextView>(R.id.widget_status).text.toString(),
        )
    }
}
