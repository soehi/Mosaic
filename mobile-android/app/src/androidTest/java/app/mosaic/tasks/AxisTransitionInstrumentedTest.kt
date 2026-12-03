package app.mosaic.tasks

import androidx.activity.ComponentActivity
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.MotionScheme
import androidx.compose.material3.Text
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalLayoutDirection
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithTag
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.unit.LayoutDirection
import androidx.test.ext.junit.runners.AndroidJUnit4
import app.mosaic.tasks.ui.AxisTransitionHost
import app.mosaic.tasks.ui.rememberAxisTransition
import java.util.concurrent.atomic.AtomicBoolean
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.flow
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

/**
 * 设备 Compose 回归：在**组合作用域**内驱动生产 [app.mosaic.tasks.ui.AxisTransitionController.drivePredictiveBack]，
 * 让 Compose 测试时钟推进动画、waitForIdle 观察到静止（避免 runBlocking 阻塞主线程/时钟导致挂起）。
 *
 * 覆盖：0 → 中途 → 取消（不提交、留在详情）；0 → 中途 → 1 提交（详情移除、列表可见）；
 * RTL 下提交。
 */
@RunWith(AndroidJUnit4::class)
class AxisTransitionInstrumentedTest {
    @get:Rule
    val compose = createAndroidComposeRule<ComponentActivity>()

    private val committed = AtomicBoolean(false)
    private val effectDone = AtomicBoolean(false)
    private var requestScenario: ((Int) -> Unit)? = null

    private fun setContent(rtl: Boolean = false) {
        committed.set(false)
        effectDone.set(false)
        requestScenario = null
        compose.setContent {
            var openState by remember { mutableStateOf<String?>("task-1") }
            var scenario by remember { mutableStateOf(0) }
            val direction = if (rtl) LayoutDirection.Rtl else LayoutDirection.Ltr
            SideEffect { requestScenario = { scenario = it } }
            CompositionLocalProvider(LocalLayoutDirection provides direction) {
                MaterialTheme(motionScheme = MotionScheme.expressive()) {
                    val controller = rememberAxisTransition(detailOpen = openState != null)
                    LaunchedEffect(scenario) {
                        when (scenario) {
                            // 0 → 中途 → 取消：不得提交，外部状态不变。
                            1 -> runCatching {
                                controller.drivePredictiveBack(
                                    progress = flow {
                                        emit(0f)
                                        emit(0.4f)
                                        throw CancellationException("gesture cancelled")
                                    },
                                    onCommit = { committed.set(true) },
                                )
                            }.also { effectDone.set(true) }
                            // 0 → 中途 → 1 提交。
                            2 -> {
                                controller.drivePredictiveBack(
                                    progress = flow {
                                        emit(0f)
                                        emit(0.6f)
                                        emit(1f)
                                    },
                                    onCommit = {
                                        committed.set(true)
                                        openState = null
                                    },
                                )
                                effectDone.set(true)
                            }
                            // RTL 下直接提交。
                            3 -> {
                                controller.drivePredictiveBack(
                                    progress = flow { emit(1f) },
                                    onCommit = {
                                        committed.set(true)
                                        openState = null
                                    },
                                )
                                effectDone.set(true)
                            }
                        }
                    }
                    AxisTransitionHost(
                        controller = controller,
                        list = { Text("LIST", modifier = Modifier.testTag("list")) },
                        detail = {
                            openState?.let { Text("DETAIL", modifier = Modifier.testTag("detail")) }
                        },
                    )
                }
            }
        }
        compose.waitForIdle()
        assertTrue(compose.onAllNodesWithTag("detail").fetchSemanticsNodes().isNotEmpty())
    }

    /**
     * 在 UI 线程置入场景，然后用 Compose 测试时钟显式推进帧直到动画静止
     * （不在测试线程 runBlocking，避免阻塞 Compose 时钟导致挂起）。
     */
    private fun drive(scenario: Int) {
        compose.runOnUiThread { requireNotNull(requestScenario).invoke(scenario) }
        var guard = 0
        while (!effectDone.get() && guard++ < 120) {
            compose.mainClock.advanceTimeBy(16)
            compose.waitForIdle()
        }
        // 再推进一段时间让 animateTo 收尾到静止。
        repeat(8) {
            compose.mainClock.advanceTimeBy(16)
            compose.waitForIdle()
        }
        assertTrue("effect did not finish", effectDone.get())
    }

    @Test
    fun predictiveBack_cancelKeepsDetail() {
        setContent()
        drive(1)
        // 取消：未提交，详情仍在，列表不应成为主画面。
        assertFalse(committed.get())
        assertTrue(compose.onAllNodesWithTag("detail").fetchSemanticsNodes().isNotEmpty())
    }

    @Test
    fun predictiveBack_commitRemovesDetail() {
        setContent()
        drive(2)
        assertTrue(committed.get())
        assertTrue(compose.onAllNodesWithTag("detail").fetchSemanticsNodes().isEmpty())
        compose.onNodeWithTag("list").assertIsDisplayed()
    }

    @Test
    fun predictiveBack_rtlCommits() {
        setContent(rtl = true)
        drive(3)
        assertTrue(committed.get())
        assertTrue(compose.onAllNodesWithTag("detail").fetchSemanticsNodes().isEmpty())
    }
}
