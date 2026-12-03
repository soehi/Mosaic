package app.mosaic.tasks

import androidx.activity.ComponentActivity
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.MotionScheme
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.performClick
import androidx.test.ext.junit.runners.AndroidJUnit4
import app.mosaic.tasks.core.data.db.TaskEntity
import app.mosaic.tasks.ui.tasks.TaskRow
import org.junit.Assert.assertEquals
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

/** 列表行：圆圈只切换完成状态，卡片其余区域仍打开详情。 */
@RunWith(AndroidJUnit4::class)
class TaskRowToggleInstrumentedTest {
    @get:Rule
    val compose = createAndroidComposeRule<ComponentActivity>()

    private fun task(completed: Boolean = false, archived: Boolean = false) = TaskEntity(
        key = "task-1",
        title = "Write the report",
        notes = "",
        isCompleted = completed,
        archivedAtUtc = if (archived) "2026-12-03T00:00:00Z" else null,
        restoredAtUtc = null,
        completedAtUtc = if (completed) "2026-12-03T00:00:00Z" else null,
        createdAtUtc = "2026-12-01T00:00:00Z",
        updatedAtUtc = "2026-12-02T00:00:00Z",
        revision = 1,
        serverRevision = 0,
        attachmentCount = 0,
        payloadJson = "{}",
        deleted = false,
        lastSyncedAtEpochMs = 0,
    )

    private fun setRow(task: TaskEntity, toggles: IntArray, opens: IntArray) {
        compose.setContent {
            MaterialTheme(motionScheme = MotionScheme.expressive()) {
                TaskRow(
                    task = task,
                    onClick = { opens[0] += 1 },
                    onToggleCompleted = { toggles[0] += 1 },
                )
            }
        }
    }

    @Test
    fun circleTogglesCompletionWithoutOpeningDetail() {
        val toggles = intArrayOf(0)
        val opens = intArrayOf(0)
        setRow(task(), toggles, opens)

        compose.onNodeWithTag("task_toggle_completed").performClick()

        compose.runOnIdle {
            assertEquals(1, toggles[0])
            assertEquals(0, opens[0])
        }
    }

    @Test
    fun rowBodyStillOpensDetail() {
        val toggles = intArrayOf(0)
        val opens = intArrayOf(0)
        setRow(task(), toggles, opens)

        compose.onNodeWithTag("task_row").performClick()

        compose.runOnIdle {
            assertEquals(1, opens[0])
            assertEquals(0, toggles[0])
        }
    }

    @Test
    fun completedTaskCircleStaysTappable() {
        val toggles = intArrayOf(0)
        val opens = intArrayOf(0)
        setRow(task(completed = true), toggles, opens)

        compose.onNodeWithTag("task_toggle_completed").performClick()

        compose.runOnIdle {
            assertEquals(1, toggles[0])
            assertEquals(0, opens[0])
        }
    }

    @Test
    fun archivedRowHasNoCompletionToggle() {
        val toggles = intArrayOf(0)
        val opens = intArrayOf(0)
        setRow(task(completed = true, archived = true), toggles, opens)

        compose.onNodeWithTag("task_toggle_completed").assertDoesNotExist()
        compose.onNodeWithTag("task_row").performClick()

        compose.runOnIdle {
            assertEquals(1, opens[0])
            assertEquals(0, toggles[0])
        }
    }
}
