package app.mosaic.tasks

import android.content.Intent
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.hasScrollAction
import androidx.compose.ui.test.hasTestTag
import androidx.compose.ui.test.hasText
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithTag
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performScrollToNode
import androidx.compose.ui.test.performTextReplacement
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import app.mosaic.tasks.core.auth.SessionState
import app.mosaic.tasks.widget.TaskWidgetProvider
import app.mosaic.tasks.widget.TaskWidgets
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

/**
 * 本机（离线）模式端到端验证：无登录、无服务端时进入任务空间。
 *
 * 覆盖契约 N31：
 * - 登录页出现“离线使用”入口，点击直达任务页且不访问网络；
 * - 任务页只有“任务 / 设置”两个标签，常驻本机模式说明，无同步入口与错误横幅；
 * - 新建任务落本机库，Activity 重建后仍在本机模式且任务仍在；
 * - 设置页显示本机卡片与“本机”服务器行、无同步分区、可退出离线模式回登录页。
 *
 * 测试不写入任何服务端地址，也不应出现登录/网络错误横幅。
 */
@RunWith(AndroidJUnit4::class)
class OfflineModeInstrumentedTest {
    @get:Rule
    val compose = createAndroidComposeRule<MainActivity>()

    private val context = InstrumentationRegistry.getInstrumentation().targetContext
    private val container get() = (context.applicationContext as MosaicApplication).container

    @Test
    fun useOfflineCreatesTasksAndSurvivesRecreationWithoutServer() {
        enterAuthFromAnyState()

        compose.waitUntil(15_000) {
            compose.onAllNodesWithTag("auth_offline").fetchSemanticsNodes().isNotEmpty()
        }
        assertTrue(
            compose.onAllNodesWithText(context.getString(R.string.auth_offline_note))
                .fetchSemanticsNodes().isNotEmpty(),
        )
        compose.onNode(hasScrollAction()).performScrollToNode(hasTestTag("auth_offline"))
        compose.onNodeWithTag("auth_offline").performClick()

        compose.waitUntil(15_000) {
            container.session.state.value is SessionState.Local &&
                compose.onAllNodesWithTag("tasks_add").fetchSemanticsNodes().isNotEmpty()
        }
        // 只有“任务 / 设置”两个标签：账户页不可达。
        assertTrue(compose.onAllNodesWithText(tabTasks).fetchSemanticsNodes().isNotEmpty())
        assertTrue(compose.onAllNodesWithText(tabSettings).fetchSemanticsNodes().isNotEmpty())
        assertEquals(0, compose.onAllNodesWithText(tabAccount).fetchSemanticsNodes().size)
        assertTrue(
            compose.onAllNodesWithText(context.getString(R.string.tasks_local_mode_banner))
                .fetchSemanticsNodes().isNotEmpty(),
        )
        assertNoNetworkErrorBanner()

        // 本机任务 CRUD：新建“离线任务”并立即可见。
        compose.onNodeWithTag("tasks_add").performClick()
        compose.waitUntil(10_000) {
            compose.onAllNodesWithTag("task_editor_title").fetchSemanticsNodes().isNotEmpty()
        }
        // 本机模式的保存说明必须明说“不上传/同步”，不得沿用服务端自动同步文案。
        assertTrue(
            compose.onAllNodesWithText(context.getString(R.string.task_editor_supporting_local))
                .fetchSemanticsNodes().isNotEmpty(),
        )
        assertEquals(
            0,
            compose.onAllNodesWithText(context.getString(R.string.task_editor_supporting))
                .fetchSemanticsNodes().size,
        )
        compose.onNodeWithTag("task_editor_title").performTextReplacement(OFFLINE_TASK)
        compose.onNodeWithTag("task_editor_confirm").performClick()
        compose.waitUntil(15_000) {
            compose.onAllNodesWithText(OFFLINE_TASK).fetchSemanticsNodes().isNotEmpty()
        }
        assertTrue(compose.onAllNodesWithText(OFFLINE_TASK).fetchSemanticsNodes().isNotEmpty())
        assertNoNetworkErrorBanner()

        // Activity 重建后仍停留本机模式，任务留在本机库。
        compose.activityRule.scenario.recreate()
        compose.waitUntil(15_000) {
            container.session.state.value is SessionState.Local &&
                compose.onAllNodesWithText(OFFLINE_TASK).fetchSemanticsNodes().isNotEmpty()
        }
        assertTrue(compose.onAllNodesWithText(OFFLINE_TASK).fetchSemanticsNodes().isNotEmpty())

        // 本机小组件：可读本机库、动作只改本机库，全程不产生 outbox（即不触发同步）。
        val localAccount = (container.session.state.value as SessionState.Local).identity.account
        val localCache = container.cacheFor(localAccount)
        assertEquals(0, runBlocking { localCache.outbox.count() })
        // 用一条独立任务验证组件动作，保留“离线任务”待办给界面/截图断言。
        val widgetKey = runBlocking {
            localCache.writer.create(WIDGET_TASK, "") ?: throw AssertionError("创建本机任务失败")
        }
        assertEquals("本机任务写入不得产生 outbox", 0, runBlocking { localCache.outbox.count() })
        val seeded = runBlocking { TaskWidgets.snapshot(context) }
        assertTrue("本机模式小组件应视为已登录", seeded.signedIn)
        assertTrue("本机任务应进入小组件快照", seeded.keys.contains(widgetKey))
        context.sendBroadcast(
            Intent(context, TaskWidgetProvider::class.java).apply {
                action = TaskWidgetProvider.ACTION_COMPLETE
                putExtra(TaskWidgetProvider.EXTRA_TASK_KEY, widgetKey)
            },
        )
        await(15_000) {
            runBlocking { localCache.repository.task(widgetKey)?.isCompleted == true }
        }
        assertEquals("本机小组件动作不得产生 outbox", 0, runBlocking { localCache.outbox.count() })
        val afterWidget = runBlocking { TaskWidgets.snapshot(context) }
        assertFalse("完成的本机任务应从小组件消失", afterWidget.keys.contains(widgetKey))
        assertTrue("界面任务仍应待办", afterWidget.keys.any { it != widgetKey })

        // 设置页：本机卡片、服务器行“本机”，无同步分区。
        compose.onNodeWithText(tabSettings).performClick()
        compose.waitUntil(10_000) {
            compose.onAllNodesWithTag("settings_local_card").fetchSemanticsNodes().isNotEmpty()
        }
        compose.onNodeWithText(context.getString(R.string.settings_local_mode_title)).assertIsDisplayed()
        assertEquals(
            0,
            compose.onAllNodesWithText(context.getString(R.string.settings_sync)).fetchSemanticsNodes().size,
        )
        compose.onNode(hasScrollAction()).performScrollToNode(hasText(serverLabel))
        assertTrue(
            compose.onAllNodesWithText(context.getString(R.string.settings_local_server_value))
                .fetchSemanticsNodes().isNotEmpty(),
        )

        // 退出离线模式回到登录页，持久化标记被清除。
        compose.onNode(hasScrollAction()).performScrollToNode(hasTestTag("settings_exit_local"))
        compose.onNodeWithTag("settings_exit_local").performClick()
        compose.waitUntil(15_000) {
            container.session.state.value is SessionState.SignedOut &&
                compose.onAllNodesWithTag("auth_email").fetchSemanticsNodes().isNotEmpty()
        }
        assertFalse(container.preferences.localMode)
    }

    /**
     * 测试进程可能沿用上一次运行留下的服务端会话或本机模式：
     * 已登录走既有 UI 退出；遗留本机模式则从设置页退出；最终停在登录页。
     */
    private fun enterAuthFromAnyState() {
        await(20_000) {
            container.session.state.value !is SessionState.Initializing
        }
        when (container.session.state.value) {
            is SessionState.Local -> {
                compose.waitUntil(15_000) {
                    compose.onAllNodesWithText(tabSettings).fetchSemanticsNodes().isNotEmpty()
                }
                compose.onNodeWithText(tabSettings).performClick()
                compose.waitUntil(15_000) {
                    compose.onAllNodesWithTag("settings_local_card").fetchSemanticsNodes().isNotEmpty()
                }
                compose.onNode(hasScrollAction()).performScrollToNode(hasTestTag("settings_exit_local"))
                compose.onNodeWithTag("settings_exit_local").performClick()
            }

            is SessionState.Active -> compose.signOutIfActive()
            else -> Unit
        }
        compose.waitUntil(15_000) {
            compose.onAllNodesWithTag("auth_email").fetchSemanticsNodes().isNotEmpty()
        }
    }

    private fun assertNoNetworkErrorBanner() {
        assertEquals(
            0,
            compose.onAllNodesWithText(context.getString(R.string.error_offline)).fetchSemanticsNodes().size,
        )
        assertEquals(
            0,
            compose.onAllNodesWithText(context.getString(R.string.error_generic)).fetchSemanticsNodes().size,
        )
    }

    private fun await(timeoutMs: Long, condition: () -> Boolean) {
        val deadline = System.currentTimeMillis() + timeoutMs
        while (System.currentTimeMillis() < deadline) {
            if (condition()) return
            Thread.sleep(50)
        }
        throw AssertionError("等待条件超时")
    }

    private val tabTasks: String get() = context.getString(R.string.tab_tasks)
    private val tabAccount: String get() = context.getString(R.string.tab_account)
    private val tabSettings: String get() = context.getString(R.string.tab_settings)
    private val serverLabel: String get() = context.getString(R.string.settings_server)

    private companion object {
        const val OFFLINE_TASK = "离线任务"
        const val WIDGET_TASK = "小组件完成任务"
    }
}