package app.mosaic.tasks

import android.content.Context
import android.content.Intent
import android.view.View
import android.widget.FrameLayout
import android.widget.TextView
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithTag
import androidx.compose.ui.test.onAllNodesWithText
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import app.mosaic.tasks.core.auth.SessionState
import app.mosaic.tasks.core.data.db.OutboxEntity
import app.mosaic.tasks.widget.TaskWidgetProvider
import app.mosaic.tasks.widget.TaskWidgetSizing
import app.mosaic.tasks.widget.TaskWidgets
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeoutOrNull
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

/**
 * 桌面小组件的数据与渲染验证：
 * 登录后读取当前账号缓存，未被相机或 Launcher 依赖。
 *
 * 行内「完成」「归档」通过向 [TaskWidgetProvider] 发广播触发（与应用里渲染的
 * PendingIntent 是同一条 Intent），验证写库、入队 outbox 与组件刷新。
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

    /** 组件尺寸：110dp 高时只显示 1 行，底部提示完整可见。 */
    @Test
    fun widgetStatusFitsOneCellHeightAt110Dp() {
        val view = renderAdaptive(180, 110)
        val height = (110 * context.resources.displayMetrics.density).toInt()

        assertEquals(View.VISIBLE, view.findViewById<View>(R.id.widget_row_1).visibility)
        assertEquals(View.GONE, view.findViewById<View>(R.id.widget_row_2).visibility)
        assertEquals(View.GONE, view.findViewById<View>(R.id.widget_row_3).visibility)

        val status = view.findViewById<TextView>(R.id.widget_status)
        assertEquals(View.VISIBLE, status.visibility)
        assertTrue("status 应有可见高度", status.height > 0)
        assertTrue("status 底边 ${status.bottom} 应不超出组件高度 $height", status.bottom <= height)
        assertEquals(context.getString(R.string.widget_open_hint_short), status.text.toString())
    }

    /** 组件尺寸：180dp 高、220dp 宽时显示 3 行，底部提示完整可见。 */
    @Test
    fun widgetStatusFitsThreeCellHeightAt180Dp() {
        val view = renderAdaptive(220, 180)
        val height = (180 * context.resources.displayMetrics.density).toInt()

        assertEquals(View.VISIBLE, view.findViewById<View>(R.id.widget_row_1).visibility)
        assertEquals(View.VISIBLE, view.findViewById<View>(R.id.widget_row_2).visibility)
        assertEquals(View.VISIBLE, view.findViewById<View>(R.id.widget_row_3).visibility)

        val status = view.findViewById<TextView>(R.id.widget_status)
        assertEquals(View.VISIBLE, status.visibility)
        assertTrue("status 应有可见高度", status.height > 0)
        assertTrue("status 底边 ${status.bottom} 应不超出组件高度 $height", status.bottom <= height)
        assertEquals(context.getString(R.string.widget_open_hint), status.text.toString())
    }

    private fun renderAdaptive(widthDp: Int, heightDp: Int): View {
        val snapshot = TaskWidgets.Snapshot(
            signedIn = true,
            pendingCount = 3,
            titles = listOf("任务一", "任务二", "任务三"),
            keys = listOf("key-1", "key-2", "key-3"),
        )
        val sizing = TaskWidgetSizing.sizingFor(widthDp, heightDp)
        val view = TaskWidgets.render(context, snapshot, sizing)
            .apply(context, FrameLayout(context))
        val density = context.resources.displayMetrics.density
        val width = (widthDp * density).toInt()
        val height = (heightDp * density).toInt()
        view.measure(
            View.MeasureSpec.makeMeasureSpec(width, View.MeasureSpec.EXACTLY),
            View.MeasureSpec.makeMeasureSpec(height, View.MeasureSpec.EXACTLY),
        )
        view.layout(0, 0, width, height)
        return view
    }

    /** 未登录：组件不渲染任何行内动作按钮。 */
    @Test
    fun signedOutWidgetHasNoActionButtons() {
        compose.signOutIfActive()
        compose.waitUntil(timeoutMillis = 20_000) {
            compose.onAllNodesWithTag("auth_email").fetchSemanticsNodes().isNotEmpty()
        }
        await(20_000) { !runBlocking { TaskWidgets.snapshot(context) }.signedIn }

        val snapshot = runBlocking { TaskWidgets.snapshot(context) }
        assertFalse(snapshot.signedIn)

        val rendered = TaskWidgets.render(context, snapshot).apply(context, FrameLayout(context))
        val ids = intArrayOf(
            R.id.widget_row_1,
            R.id.widget_row_2,
            R.id.widget_row_3,
            R.id.widget_complete_1,
            R.id.widget_complete_2,
            R.id.widget_complete_3,
            R.id.widget_archive_1,
            R.id.widget_archive_2,
            R.id.widget_archive_3,
        )
        ids.forEach { id ->
            assertEquals("视图 $id 应隐藏", View.GONE, rendered.findViewById<View>(id).visibility)
        }
    }

    /** 行内「完成」：写库入 outbox，组件刷新后该行消失。 */
    @Test
    fun completeActionFromWidgetWritesAndHidesRow() {
        compose.signOutIfActive()
        compose.signInM1()
        compose.waitUntil(timeoutMillis = 30_000) {
            compose.onAllNodesWithText("准备本周演示").fetchSemanticsNodes().isNotEmpty()
        }

        val cache = activeCache()
        val key = createPendingTask(cache, "组件完成-${System.currentTimeMillis()}")

        val before = runBlocking { TaskWidgets.snapshot(context) }
        assertTrue(before.keys.contains(key))

        val observed = runBlocking {
            sendActionAndObserveOutbox(cache, key, TaskWidgetProvider.ACTION_COMPLETE)
        }
        val task = runBlocking { cache.repository.task(key) }
        assertNotNull(task)
        assertEquals(true, task!!.isCompleted)
        assertNotNull(task.completedAtUtc)
        assertNotNull(
            "完成命令应进入 outbox（taskKey=$key）",
            observed,
        )

        val after = runBlocking { TaskWidgets.snapshot(context) }
        assertFalse("完成的任务行应从组件消失", after.keys.contains(key))
        assertFalse(after.titles.contains(task.title))
        assertTrue("待办计数应同步减少", after.pendingCount <= before.pendingCount - 1)

        val rendered = TaskWidgets.render(context, after).apply(context, FrameLayout(context))
        assertEquals(View.VISIBLE, rendered.findViewById<View>(R.id.widget_complete_1).visibility)
        assertEquals(View.VISIBLE, rendered.findViewById<View>(R.id.widget_archive_1).visibility)
    }

    /** 行内「归档」：写库入 outbox，组件刷新后该行消失。 */
    @Test
    fun archiveActionFromWidgetWritesAndHidesRow() {
        compose.signOutIfActive()
        compose.signInM1()
        compose.waitUntil(timeoutMillis = 30_000) {
            compose.onAllNodesWithText("准备本周演示").fetchSemanticsNodes().isNotEmpty()
        }

        val cache = activeCache()
        val key = createPendingTask(cache, "组件归档-${System.currentTimeMillis()}")

        val before = runBlocking { TaskWidgets.snapshot(context) }
        assertTrue(before.keys.contains(key))

        val observed = runBlocking {
            sendActionAndObserveOutbox(cache, key, TaskWidgetProvider.ACTION_ARCHIVE)
        }
        val task = runBlocking { cache.repository.task(key) }
        assertNotNull(task)
        assertNotNull("归档任务应写入 archivedAtUtc", task!!.archivedAtUtc)
        assertNotNull(
            "归档命令应进入 outbox（taskKey=$key）",
            observed,
        )

        val after = runBlocking { TaskWidgets.snapshot(context) }
        assertFalse("归档的任务行应从组件消失", after.keys.contains(key))
        assertTrue("待办计数应同步减少", after.pendingCount <= before.pendingCount - 1)
    }

    private fun activeCache(): AccountCache {
        val container = (context.applicationContext as MosaicApplication).container
        val deadline = System.currentTimeMillis() + 30_000
        while (System.currentTimeMillis() < deadline) {
            val state = container.session.state.value
            if (state is SessionState.Active) return container.cacheFor(state.identity.account)
            Thread.sleep(100)
        }
        throw AssertionError("等待登录会话超时")
    }

    /** 新建一条未完成任务并推送干净队列，使组件快照能看到它。 */
    private fun createPendingTask(cache: AccountCache, title: String): String {
        val key = runBlocking {
            val created = cache.writer.create(title, "") ?: throw AssertionError("创建任务失败")
            cache.syncRunner.run()
            created
        }
        await(20_000) {
            runBlocking { cache.repository.task(key) != null && cache.outbox.count() == 0 }
        }
        return key
    }

    /**
     * 发送与组件 PendingIntent 相同的广播，并在发送前订阅 outbox，
     * 以便在同步回执清空队列前捕获到该任务的操作。
     */
    private suspend fun sendActionAndObserveOutbox(
        cache: AccountCache,
        key: String,
        action: String,
    ): OutboxEntity? = coroutineScope {
        val deferred = async(Dispatchers.IO) {
            withTimeoutOrNull(20_000) {
                cache.outbox.observeAll().first { ops -> ops.any { it.taskKey == key } }
                    .firstOrNull { it.taskKey == key }
            }
        }
        delay(300)
        context.sendBroadcast(
            Intent(context, TaskWidgetProvider::class.java).apply {
                this.action = action
                putExtra(TaskWidgetProvider.EXTRA_TASK_KEY, key)
            },
        )
        deferred.await()
    }

    private fun await(timeoutMs: Long, condition: () -> Boolean) {
        val deadline = System.currentTimeMillis() + timeoutMs
        while (System.currentTimeMillis() < deadline) {
            if (condition()) return
            Thread.sleep(50)
        }
        throw AssertionError("等待条件超时")
    }
}
