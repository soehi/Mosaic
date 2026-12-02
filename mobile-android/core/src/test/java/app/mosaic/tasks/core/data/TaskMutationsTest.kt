package app.mosaic.tasks.core.data

import app.mosaic.tasks.core.data.db.TaskEntity
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Test

class TaskMutationsTest {
    private val now = "2026-12-02T10:00:00Z"

    private fun task() = TaskEntity(
        key = "11111111-1111-1111-1111-111111111111",
        title = "准备本周演示",
        notes = "旧备注",
        isCompleted = false,
        archivedAtUtc = null,
        restoredAtUtc = null,
        completedAtUtc = null,
        createdAtUtc = "2026-12-01T10:00:00Z",
        updatedAtUtc = "2026-12-01T10:00:00Z",
        revision = 3,
        serverRevision = 9,
        attachmentCount = 0,
        payloadJson = "{}",
        deleted = false,
        lastSyncedAtEpochMs = 0,
    )

    @Test
    fun repeatedCompleteOnlyProducesOneChange() {
        val first = TaskMutations.apply(task(), TaskAction.SetCompleted(true), now)
        assertNotNull(first)
        assertEquals(true, first!!.isCompleted)
        assertEquals(now, first.completedAtUtc)
        assertEquals(4L, first.revision)

        // 第二次点击：状态已经一致，不再产生新命令。
        assertNull(TaskMutations.apply(first, TaskAction.SetCompleted(true), now))
        assertNull(TaskMutations.apply(first, TaskAction.SetCompleted(true), "2026-12-02T10:05:00Z"))
    }

    @Test
    fun editTrimsAndSkipsNoop() {
        val edited = TaskMutations.apply(task(), TaskAction.Edit("  新标题 ", " 新备注 "), now)
        assertNotNull(edited)
        assertEquals("新标题", edited!!.title)
        assertEquals("新备注", edited.notes)
        assertEquals(4L, edited.revision)

        assertNull(TaskMutations.apply(edited, TaskAction.Edit("新标题", "新备注"), now))
        assertNull(TaskMutations.apply(edited, TaskAction.Edit("   ", "任意"), now))
    }

    @Test
    fun archiveAndRestoreSetTimestamps() {
        val archived = TaskMutations.apply(task(), TaskAction.SetArchived(true), now)!!
        assertEquals(now, archived.archivedAtUtc)
        assertNull(archived.restoredAtUtc)
        assertNull(TaskMutations.apply(archived, TaskAction.SetArchived(true), now))

        val restoredAt = "2026-12-02T11:00:00Z"
        val restored = TaskMutations.apply(archived, TaskAction.SetArchived(false), restoredAt)!!
        assertNull(restored.archivedAtUtc)
        assertEquals(restoredAt, restored.restoredAtUtc)
        assertNull(TaskMutations.apply(restored, TaskAction.SetArchived(false), now))
    }

    @Test
    fun completionAndArchiveAreIndependent() {
        val done = TaskMutations.apply(task(), TaskAction.SetCompleted(true), now)!!
        val archived = TaskMutations.apply(done, TaskAction.SetArchived(true), now)!!
        assertEquals(true, archived.isCompleted)
        assertNotNull(archived.archivedAtUtc)
        assertEquals(now, archived.completedAtUtc)
    }

    @Test
    fun deleteHidesTaskAndIsIdempotent() {
        val deleted = TaskMutations.apply(task(), TaskAction.Delete, now)!!
        assertEquals(true, deleted.deleted)
        assertNull(TaskMutations.apply(deleted, TaskAction.Delete, now))
        assertNull(TaskMutations.apply(deleted, TaskAction.SetCompleted(true), now))
    }

    @Test
    fun uncompleteClearsCompletedAt() {
        val done = TaskMutations.apply(task(), TaskAction.SetCompleted(true), now)!!
        val open = TaskMutations.apply(done, TaskAction.SetCompleted(false), now)!!
        assertEquals(false, open.isCompleted)
        assertNull(open.completedAtUtc)
        assertEquals(5L, open.revision)
    }
}
