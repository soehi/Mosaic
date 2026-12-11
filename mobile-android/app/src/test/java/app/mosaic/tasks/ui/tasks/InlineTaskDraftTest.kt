package app.mosaic.tasks.ui.tasks

import app.mosaic.tasks.core.data.db.TaskEntity
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * 内联编辑草稿的纯逻辑等价测试：
 * - 保存/取消依赖的原值读取；
 * - rememberSaveable 的编码往返（旋转/进程重建）；
 * - 标题空白时禁用保存。
 */
class InlineTaskDraftTest {
    @Test
    fun `draft starts from task values and cancel can restore them`() {
        val task = task(key = "task-a", title = "Original", notes = "Old notes")
        val editing = InlineTaskDraft.forTask(task).copy(title = "Edited", notes = "New notes")

        assertEquals("Edited", editing.title)
        assertEquals("New notes", editing.notes)

        val cancelled = InlineTaskDraft.forTask(task)
        assertEquals("Original", cancelled.title)
        assertEquals("Old notes", cancelled.notes)
    }

    @Test
    fun `draft survives recreation through saved form`() {
        val editing = InlineTaskDraft("task-a", "Edited title", "Edited notes")

        val restored = InlineTaskDraft.fromSaved(editing.toSaved())

        assertEquals(editing, restored)
        assertEquals(listOf("task-a", "Edited title", "Edited notes"), editing.toSaved())
    }

    @Test
    fun `blank or whitespace title disables save`() {
        assertFalse(InlineTaskDraft("task-a", "", "notes").canSave)
        assertFalse(InlineTaskDraft("task-a", "   ", "notes").canSave)
        assertTrue(InlineTaskDraft("task-a", "Title", "").canSave)
    }

    @Test
    fun `a different task key has a fresh draft`() {
        val first = InlineTaskDraft.forTask(task(key = "task-a", title = "A", notes = ""))
        val second = InlineTaskDraft.forTask(task(key = "task-b", title = "B", notes = ""))

        assertEquals("task-a", first.taskKey)
        assertEquals("A", first.title)
        assertEquals("task-b", second.taskKey)
        assertEquals("B", second.title)
    }

    private fun task(
        key: String,
        title: String,
        notes: String,
    ) = TaskEntity(
        key = key,
        title = title,
        notes = notes,
        isCompleted = false,
        archivedAtUtc = null,
        restoredAtUtc = null,
        completedAtUtc = null,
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
