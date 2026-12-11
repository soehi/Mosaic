package app.mosaic.tasks.ui.tasks

import app.mosaic.tasks.core.data.db.TaskEntity
import app.mosaic.tasks.core.model.TaskScope
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * 详情与列表共享的乐观完成逻辑测试：
 * - 详情：翻转即时，失败回滚到数据库状态，成功后等 Room 权威值再清除；
 * - 列表：按当前 scope 立即移出/恢复；
 * - 并发：同一任务以最后一次意图为准，旧写入失败不得覆盖新意图。
 */
class OptimisticTaskStateTest {
    @Test
    fun `detail flips immediately and rolls back on failure`() {
        val tracker = OptimisticCompletions()
        val pending = task(key = "task-a", isCompleted = false)

        val token = tracker.begin("task-a", completed = true)
        val optimistic = pending.withOptimisticCompletion(tracker.values.value["task-a"])
        assertTrue(optimistic.isCompleted)

        assertTrue(tracker.fail(token))
        assertNull(tracker.values.value["task-a"])
        assertFalse(
            pending.withOptimisticCompletion(tracker.values.value["task-a"]).isCompleted,
        )
    }

    @Test
    fun `detail uncomplete clears completed time while optimistic`() {
        val tracker = OptimisticCompletions()
        val completed = task(
            key = "task-a",
            isCompleted = true,
            completedAtUtc = "2026-01-02T00:00:00Z",
        )

        tracker.begin("task-a", completed = false)
        val optimistic = completed.withOptimisticCompletion(tracker.values.value["task-a"])

        assertFalse(optimistic.isCompleted)
        assertNull(optimistic.completedAtUtc)
    }

    @Test
    fun `pending list hides row immediately and restores it on failure`() {
        val tracker = OptimisticCompletions()
        val pending = task(key = "task-a", isCompleted = false)

        val token = tracker.begin("task-a", completed = true)
        assertTrue(projectTasks(listOf(pending), TaskScope.PENDING, tracker.values.value).isEmpty())

        tracker.fail(token)
        assertEquals(
            listOf("task-a"),
            projectTasks(listOf(pending), TaskScope.PENDING, tracker.values.value).map { it.key },
        )
    }

    @Test
    fun `completed list hides row when uncompleted and restores it on failure`() {
        val tracker = OptimisticCompletions()
        val completed = task(
            key = "task-a",
            isCompleted = true,
            completedAtUtc = "2026-01-02T00:00:00Z",
        )

        val token = tracker.begin("task-a", completed = false)
        assertTrue(projectTasks(listOf(completed), TaskScope.COMPLETED, tracker.values.value).isEmpty())

        tracker.fail(token)
        assertEquals(
            listOf("task-a"),
            projectTasks(listOf(completed), TaskScope.COMPLETED, tracker.values.value).map { it.key },
        )
    }

    @Test
    fun `archived scope keeps rows regardless of completion`() {
        val tracker = OptimisticCompletions()
        val archived = task(
            key = "task-a",
            isCompleted = false,
            archivedAtUtc = "2026-01-03T00:00:00Z",
        )

        tracker.begin("task-a", completed = true)

        assertEquals(
            listOf("task-a"),
            projectTasks(listOf(archived), TaskScope.ARCHIVED, tracker.values.value).map { it.key },
        )
    }

    @Test
    fun `last click wins and an older failure cannot roll back the new intent`() {
        val tracker = OptimisticCompletions()
        val first = tracker.begin("task-a", completed = true)
        val second = tracker.begin("task-a", completed = false)

        assertFalse(tracker.isLatest(first))
        assertTrue(tracker.isLatest(second))

        assertFalse(tracker.fail(first))
        assertEquals(false, tracker.values.value["task-a"])

        assertTrue(tracker.fail(second))
        assertNull(tracker.values.value["task-a"])
    }

    @Test
    fun `room confirmation only clears the matching optimistic value`() {
        val tracker = OptimisticCompletions()
        tracker.begin("task-a", completed = true)

        // 写入落库前 Room 仍可能发出旧值，此时不能清除乐观层。
        tracker.confirm("task-a", completed = false)
        assertEquals(true, tracker.values.value["task-a"])

        // 权威值到达后才清除，且不会闪回。
        tracker.confirm("task-a", completed = true)
        assertNull(tracker.values.value["task-a"])
    }

    @Test
    fun `scope switch and missing tasks clear optimistic entries`() {
        val tracker = OptimisticCompletions()
        tracker.begin("task-a", completed = true)
        tracker.begin("task-b", completed = true)

        tracker.retain(setOf("task-a"))
        assertEquals(setOf("task-a"), tracker.values.value.keys)

        tracker.clearAll()
        assertTrue(tracker.values.value.isEmpty())
    }

    private fun task(
        key: String,
        isCompleted: Boolean,
        completedAtUtc: String? = if (isCompleted) "2026-01-02T00:00:00Z" else null,
        archivedAtUtc: String? = null,
    ) = TaskEntity(
        key = key,
        title = "Title $key",
        notes = "",
        isCompleted = isCompleted,
        archivedAtUtc = archivedAtUtc,
        restoredAtUtc = null,
        completedAtUtc = completedAtUtc,
        createdAtUtc = "2026-01-01T00:00:00Z",
        updatedAtUtc = "2026-01-01T00:00:00Z",
        revision = 1,
        serverRevision = 1,
        attachmentCount = 0,
        payloadJson = "{}",
        deleted = false,
        lastSyncedAtEpochMs = 0,
    )
}
