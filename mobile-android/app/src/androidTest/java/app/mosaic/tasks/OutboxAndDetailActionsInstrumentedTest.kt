package app.mosaic.tasks

import androidx.activity.ComponentActivity
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.MotionScheme
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import app.mosaic.tasks.core.data.db.OutboxEntity
import app.mosaic.tasks.ui.tasks.OutboxDetailsDialog
import app.mosaic.tasks.ui.tasks.TaskDetailActions
import org.junit.Assert.assertEquals
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

/** 待同步明细弹窗与任务详情主次操作。 */
@RunWith(AndroidJUnit4::class)
class OutboxAndDetailActionsInstrumentedTest {
    @get:Rule
    val compose = createAndroidComposeRule<ComponentActivity>()

    private fun localized(id: Int, vararg args: Any): String =
        InstrumentationRegistry.getInstrumentation().targetContext.getString(id, *args)

    private fun operation(
        operationId: String,
        title: String? = "写报告",
        deleted: Boolean = false,
        status: String = OutboxEntity.PENDING,
        taskKey: String = "task-1",
    ) = OutboxEntity(
        operationId = operationId,
        taskKey = taskKey,
        payloadJson = title?.let { """{"title":"$it"}""" },
        deleted = deleted,
        baseServerRevision = 0,
        clientRevision = 1,
        status = status,
    )

    @Test
    fun outboxDialogListsTitleOperationAndStatus() {
        compose.setContent {
            MaterialTheme(motionScheme = MotionScheme.expressive()) {
                OutboxDetailsDialog(
                    operations = listOf(
                        operation("op-1", status = OutboxEntity.PENDING),
                        operation("op-2", title = null, deleted = true, status = OutboxEntity.CONFLICT, taskKey = "task-2"),
                    ),
                    onDismiss = {},
                )
            }
        }

        compose.onNodeWithText("写报告").assertIsDisplayed()
        compose.onNodeWithText(localized(R.string.outbox_task_key, "task-1")).assertIsDisplayed()
        compose.onNodeWithText(localized(R.string.outbox_task_key, "task-2")).assertIsDisplayed()
        compose.onNodeWithText(
            localized(R.string.outbox_operation_status, localized(R.string.outbox_operation_save), localized(R.string.outbox_status_pending)),
        ).assertIsDisplayed()
        compose.onNodeWithText(
            localized(R.string.outbox_operation_status, localized(R.string.outbox_operation_delete), localized(R.string.outbox_status_conflict)),
        ).assertIsDisplayed()
        compose.onNodeWithTag("outbox_operations").assertIsDisplayed()
    }

    @Test
    fun outboxDialogShowsEmptyStateAndCloses() {
        var dismissed = 0
        compose.setContent {
            MaterialTheme(motionScheme = MotionScheme.expressive()) {
                OutboxDetailsDialog(operations = emptyList(), onDismiss = { dismissed += 1 })
            }
        }

        compose.onNodeWithText(localized(R.string.outbox_empty)).assertIsDisplayed()
        compose.onNodeWithText(localized(R.string.action_close)).performClick()

        compose.runOnIdle { assertEquals(1, dismissed) }
    }

    @Test
    fun completionStaysPrimaryAndArchiveDeleteMoveToMenu() {
        val completed = intArrayOf(0)
        val archived = intArrayOf(0)
        val deleted = intArrayOf(0)
        compose.setContent {
            MaterialTheme(motionScheme = MotionScheme.expressive()) {
                TaskDetailActions(
                    completed = false,
                    archived = false,
                    onToggleCompleted = { completed[0] += 1 },
                    onEdit = {},
                    onToggleArchived = { archived[0] += 1 },
                    onDelete = { deleted[0] += 1 },
                )
            }
        }

        compose.onNodeWithTag("task_action_more").performClick()
        compose.onNodeWithTag("task_action_archive").performClick()
        compose.runOnIdle {
            assertEquals(1, archived[0])
            assertEquals(0, deleted[0])
            assertEquals(0, completed[0])
        }

        compose.onNodeWithTag("task_action_more").performClick()
        compose.onNodeWithTag("task_action_delete").performClick()
        compose.runOnIdle {
            assertEquals(1, deleted[0])
            assertEquals(0, completed[0])
        }
    }

    @Test
    fun completedTaskOffersMarkIncomplete() {
        val completed = intArrayOf(0)
        compose.setContent {
            MaterialTheme(motionScheme = MotionScheme.expressive()) {
                TaskDetailActions(
                    completed = true,
                    archived = false,
                    onToggleCompleted = { completed[0] += 1 },
                    onEdit = {},
                    onToggleArchived = {},
                    onDelete = {},
                )
            }
        }

        compose.onNodeWithText(localized(R.string.task_mark_open)).assertIsDisplayed()
        compose.onNodeWithTag("task_action_complete").performClick()
        compose.runOnIdle { assertEquals(1, completed[0]) }
    }
}
