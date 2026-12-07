package app.mosaic.tasks

import android.view.inspector.WindowInspector
import androidx.activity.BackEventCompat
import androidx.activity.ComponentActivity
import androidx.activity.findViewTreeOnBackPressedDispatcherOwner
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.MotionScheme
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.test.assertTextContains
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithTag
import androidx.compose.ui.test.onNodeWithTag
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.filters.SdkSuppress
import app.mosaic.tasks.ui.tasks.TaskEditorDialog
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
@SdkSuppress(minSdkVersion = 34)
class TaskEditorBackInstrumentedTest {
    @get:Rule
    val compose = createAndroidComposeRule<ComponentActivity>()

    @Test
    fun cancelledBackPreservesDraftAndCommittedBackDismisses() {
        compose.setContent {
            var open by remember { mutableStateOf(true) }
            MaterialTheme(motionScheme = MotionScheme.expressive()) {
                if (open) {
                    TaskEditorDialog(
                        heading = "New task",
                        initialTitle = "Draft title",
                        initialNotes = "Draft notes",
                        onDismiss = { open = false },
                        onConfirm = { _, _ -> error("Back must not save the task") },
                    )
                }
            }
        }
        val title = compose.onNodeWithTag("task_editor_title")
        val notes = compose.onNodeWithTag("task_editor_notes")
        compose.waitForIdle()
        title.assertTextContains("Draft title")
        notes.assertTextContains("Draft notes")

        // 底部弹窗运行在独立窗口里；优先取该窗口的返回分派器。
        val dispatcher = compose.runOnIdle {
            val activity = compose.activity
            WindowInspector.getGlobalWindowViews()
                .mapNotNull { it.findViewTreeOnBackPressedDispatcherOwner() }
                .firstOrNull { it !== activity }
                ?.onBackPressedDispatcher
                ?: activity.onBackPressedDispatcher
        }

        compose.runOnUiThread {
            dispatcher.dispatchOnBackStarted(BackEventCompat(0f, 0f, 0f, BackEventCompat.EDGE_LEFT))
            dispatcher.dispatchOnBackProgressed(BackEventCompat(240f, 0f, 0.6f, BackEventCompat.EDGE_LEFT))
        }
        compose.waitForIdle()
        compose.runOnUiThread { dispatcher.dispatchOnBackCancelled() }
        compose.waitForIdle()

        // 取消返回手势后弹窗仍在，草稿原样保留。
        title.assertTextContains("Draft title")
        notes.assertTextContains("Draft notes")

        compose.runOnUiThread { dispatcher.onBackPressed() }
        compose.waitUntil(timeoutMillis = 5_000) {
            compose.onAllNodesWithTag("task_editor_title").fetchSemanticsNodes().isEmpty()
        }
        title.assertDoesNotExist()
        notes.assertDoesNotExist()
    }
}
