package app.mosaic.tasks

import android.graphics.Bitmap
import androidx.activity.ComponentActivity
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.MotionScheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.asAndroidBitmap
import androidx.compose.ui.test.assertIsEnabled
import androidx.compose.ui.test.assertIsNotEnabled
import androidx.compose.ui.test.assertTextContains
import androidx.compose.ui.test.captureToImage
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithTag
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performImeAction
import androidx.compose.ui.test.performTextInput
import androidx.compose.ui.test.performTouchInput
import androidx.compose.ui.test.swipe
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import app.mosaic.tasks.ui.tasks.TaskEditorDialog
import java.io.File
import java.io.FileOutputStream
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class TaskEditorDialogInstrumentedTest {
    @get:Rule
    val compose = createAndroidComposeRule<ComponentActivity>()

    @Test
    fun blankTitleKeepsSaveDisabled() {
        showEditor()
        compose.onNodeWithTag("task_editor_title").assertExists()
        compose.onNodeWithTag("task_editor_notes").assertExists()
        compose.onNodeWithTag("task_editor_confirm").assertIsNotEnabled()
        compose.onNodeWithTag("task_editor_dismiss").assertIsEnabled()
    }

    @Test
    fun typedTitleEnablesSaveAndConfirmPassesTextOnce() {
        val confirmed = mutableListOf<Pair<String, String>>()
        showEditor(onConfirm = { title, notes -> confirmed += title to notes })

        compose.onNodeWithTag("task_editor_title").performTextInput("Buy milk")
        compose.onNodeWithTag("task_editor_notes").performTextInput("2 liters")
        compose.onNodeWithTag("task_editor_confirm").assertIsEnabled()
        compose.onNodeWithTag("task_editor_confirm").performClick()
        compose.waitForIdle()

        compose.runOnIdle {
            assertEquals(listOf("Buy milk" to "2 liters"), confirmed)
        }
    }

    @Test
    fun editModePrefillsExistingText() {
        showEditor(
            headingRes = R.string.task_edit_title,
            initialTitle = "Existing title",
            initialNotes = "Existing notes",
        )

        compose.onNodeWithTag("task_editor_title").assertTextContains("Existing title")
        compose.onNodeWithTag("task_editor_notes").assertTextContains("Existing notes")
        compose.onNodeWithTag("task_editor_confirm").assertIsEnabled()
    }

    @Test
    fun notesDoneActionSavesWhenTitleIsPresent() {
        val confirmed = mutableListOf<Pair<String, String>>()
        showEditor(onConfirm = { title, notes -> confirmed += title to notes })

        compose.onNodeWithTag("task_editor_title").performTextInput("Title from keyboard")
        compose.onNodeWithTag("task_editor_notes").performTextInput("Body from keyboard")
        compose.onNodeWithTag("task_editor_notes").performImeAction()
        compose.waitForIdle()

        compose.runOnIdle {
            assertEquals(listOf("Title from keyboard" to "Body from keyboard"), confirmed)
        }
    }

    @Test
    fun closeButtonDismissesWithoutConfirming() {
        var dismissCount = 0
        var confirmCount = 0
        showEditor(
            onDismiss = { dismissCount += 1 },
            onConfirm = { _, _ -> confirmCount += 1 },
        )

        compose.onNodeWithTag("dialog_close").performClick()
        compose.waitUntil(timeoutMillis = 5_000) {
            compose.onAllNodesWithTag("task_editor_title").fetchSemanticsNodes().isEmpty()
        }
        compose.runOnIdle {
            assertEquals(1, dismissCount)
            assertEquals(0, confirmCount)
        }
    }

    @Test
    fun dismissGestureDismissesWithoutConfirming() {
        var dismissCount = 0
        var confirmCount = 0
        showEditor(
            onDismiss = { dismissCount += 1 },
            onConfirm = { _, _ -> confirmCount += 1 },
        )

        if (isWideLayout()) {
            // 宽屏是 Dialog，没有可下滑的 Sheet；走关闭按钮验证不触发保存。
            compose.onNodeWithTag("dialog_close").performClick()
        } else {
            compose.onNodeWithTag("dialog_drag_handle", useUnmergedTree = true).performTouchInput {
                swipe(
                    start = center,
                    end = center + Offset(0f, 1_600f),
                    durationMillis = 400,
                )
            }
        }
        compose.waitUntil(timeoutMillis = 5_000) {
            compose.onAllNodesWithTag("task_editor_title").fetchSemanticsNodes().isEmpty()
        }
        compose.runOnIdle {
            assertEquals(1, dismissCount)
            assertEquals(0, confirmCount)
        }
    }

    @Test
    fun wideLayoutCapsSurfaceAndCloseDismisses() {
        assumeTrue("Requires a >=600dp window", isWideLayout())
        var dismissCount = 0
        var confirmCount = 0
        showEditor(
            onDismiss = { dismissCount += 1 },
            onConfirm = { _, _ -> confirmCount += 1 },
        )

        compose.onNodeWithTag("dialog_drag_handle", useUnmergedTree = true).assertDoesNotExist()
        val widthPx = compose.onNodeWithTag("dialog_surface").fetchSemanticsNode().size.width
        val widthDp = widthPx / compose.activity.resources.displayMetrics.density
        assertTrue("dialog_surface width $widthDp dp exceeds 560dp", widthDp <= 560.5f)

        compose.onNodeWithTag("dialog_close").performClick()
        compose.waitUntil(timeoutMillis = 5_000) {
            compose.onAllNodesWithTag("task_editor_title").fetchSemanticsNodes().isEmpty()
        }
        compose.runOnIdle {
            assertEquals(1, dismissCount)
            assertEquals(0, confirmCount)
        }
    }

    @Test
    fun darkThemeRendersEditorWithFullHierarchy() {
        showEditor(darkTheme = true, initialTitle = "Dark draft")

        compose.onNodeWithTag("dialog_surface").assertExists()
        compose.onNodeWithTag("dialog_close").assertExists()
        compose.onNodeWithTag("task_editor_title").assertTextContains("Dark draft")
        compose.onNodeWithTag("task_editor_notes").assertExists()
        compose.onNodeWithTag("task_editor_confirm").assertIsEnabled()
    }

    @Test
    fun captureNewTaskLight() {
        showEditor()
        captureSurface("new-task-light.png")
    }

    @Test
    fun captureNewTaskDark() {
        showEditor(darkTheme = true)
        captureSurface("new-task-dark.png")
    }

    @Test
    fun captureImeLayout() {
        showEditor()
        // 程序化聚焦不一定会弹出 IME，点按备注字段触发真实输入法，再用 UiAutomation 抓整屏。
        compose.onNodeWithTag("task_editor_notes").performClick()
        compose.waitForIdle()
        Thread.sleep(2_000)
        val bitmap = InstrumentationRegistry.getInstrumentation().uiAutomation.takeScreenshot()
        saveBitmap(bitmap, "ime-narrow.png")
    }

    @Test
    fun captureEditTaskLight() {
        showEditor(
            headingRes = R.string.task_edit_title,
            initialTitle = "Ship the M3 refresh",
            initialNotes = "New sheet container, keyboard actions and TalkBack order.",
        )
        captureSurface("edit-task-light.png")
    }

    private fun captureSurface(fileName: String) {
        compose.waitForIdle()
        saveBitmap(compose.onNodeWithTag("dialog_surface").captureToImage().asAndroidBitmap(), fileName)
    }

    private fun saveBitmap(bitmap: Bitmap, fileName: String) {
        val directory = File(compose.activity.getExternalFilesDir(null), "evidence").apply { mkdirs() }
        val file = File(directory, fileName)
        FileOutputStream(file).use { stream ->
            bitmap.compress(Bitmap.CompressFormat.PNG, 100, stream)
        }
        assertTrue("Screenshot $fileName was empty", file.length() > 0L)
    }

    private fun isWideLayout(): Boolean =
        compose.activity.resources.configuration.screenWidthDp >= 600

    private fun showEditor(
        headingRes: Int = R.string.tasks_new_task,
        initialTitle: String = "",
        initialNotes: String = "",
        darkTheme: Boolean = false,
        onDismiss: () -> Unit = {},
        onConfirm: (String, String) -> Unit = { _, _ -> },
    ) {
        compose.setContent {
            var open by remember { mutableStateOf(true) }
            MaterialTheme(
                colorScheme = if (darkTheme) darkColorScheme() else lightColorScheme(),
                motionScheme = MotionScheme.expressive(),
            ) {
                if (open) {
                    TaskEditorDialog(
                        heading = stringResource(headingRes),
                        initialTitle = initialTitle,
                        initialNotes = initialNotes,
                        onDismiss = {
                            open = false
                            onDismiss()
                        },
                        onConfirm = onConfirm,
                    )
                }
            }
        }
        compose.waitForIdle()
    }
}
