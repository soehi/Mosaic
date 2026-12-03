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
import androidx.compose.ui.test.onNodeWithTag
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.filters.SdkSuppress
import app.mosaic.tasks.ui.tasks.TaskEditorDialog
import kotlin.math.abs
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
@SdkSuppress(minSdkVersion = 34)
class TaskEditorBackInstrumentedTest {
    @get:Rule
    val compose = createAndroidComposeRule<ComponentActivity>()

    @Test
    fun dialogBackProgressMovesFormAndCancelPreservesDraft() {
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
        val initialBounds = title.fetchSemanticsNode().boundsInWindow
        val dispatcher = compose.runOnIdle {
            val activity = compose.activity
            WindowInspector.getGlobalWindowViews()
                .mapNotNull { it.findViewTreeOnBackPressedDispatcherOwner() }
                .single { it !== activity }
                .onBackPressedDispatcher
        }
        compose.runOnUiThread {
            dispatcher.dispatchOnBackStarted(BackEventCompat(0f, 0f, 0f, BackEventCompat.EDGE_LEFT))
            dispatcher.dispatchOnBackProgressed(BackEventCompat(240f, 0f, 0.6f, BackEventCompat.EDGE_LEFT))
        }
        compose.waitUntil(timeoutMillis = 5_000) {
            title.fetchSemanticsNode().boundsInWindow.center.x > initialBounds.center.x + 1f
        }
        compose.runOnUiThread { dispatcher.dispatchOnBackCancelled() }
        compose.waitUntil(timeoutMillis = 5_000) {
            val restoredBounds = title.fetchSemanticsNode().boundsInWindow
            abs(restoredBounds.center.x - initialBounds.center.x) < 1f
        }
        title.assertTextContains("Draft title")
        notes.assertTextContains("Draft notes")
        compose.runOnUiThread {
            dispatcher.dispatchOnBackStarted(BackEventCompat(0f, 0f, 0f, BackEventCompat.EDGE_RIGHT))
            dispatcher.dispatchOnBackProgressed(BackEventCompat(0f, 0f, 0.8f, BackEventCompat.EDGE_RIGHT))
        }
        compose.waitUntil(timeoutMillis = 5_000) {
            title.fetchSemanticsNode().boundsInWindow.center.x < initialBounds.center.x - 1f
        }
        compose.runOnUiThread { dispatcher.onBackPressed() }
        title.assertDoesNotExist()
        notes.assertDoesNotExist()
    }
}
