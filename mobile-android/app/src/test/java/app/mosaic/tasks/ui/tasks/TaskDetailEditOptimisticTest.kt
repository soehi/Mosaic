package app.mosaic.tasks.ui.tasks

import app.mosaic.tasks.R
import app.mosaic.tasks.core.sync.SyncOutcome
import app.mosaic.tasks.ui.UiMessage
import java.io.IOException
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.advanceUntilIdle
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * 详情编辑保存流水线测试。
 *
 * [TaskEditQueue] 负责“比原值 → 乐观呈现 → 落库”的顺序，写入与同步都是可注入端口；
 * [TaskEditCoordinator] 是 ViewModel 实际使用的协调器，负责把本地失败、同步结果与
 * outbox 409 冲突翻译成提示。两层都不依赖 Room/网络。
 */
class TaskDetailEditOptimisticTest {
    @Test
    fun `unchanged values skip write sync and messages`() = runTest {
        val tracker = OptimisticEdits()
        val recorder = Recorder()
        val queue = queue(tracker, recorder) { TaskEdit("Original", "Old notes") }

        queue.submit("task-a", "  Original  ", "Old notes")
        advanceUntilIdle()
        // 备注只有首尾空白差异时同样视为没有改动。
        queue.submit("task-a", "Original", "Old notes   ")
        advanceUntilIdle()

        assertTrue(recorder.writes.isEmpty())
        assertEquals(0, recorder.syncs)
        assertTrue(recorder.localFailures.isEmpty())
        assertTrue(recorder.syncOutcomes.isEmpty())
        assertNull(tracker.values.value["task-a"])
    }

    @Test
    fun `changed values show optimistically and persist trimmed`() = runTest {
        val tracker = OptimisticEdits()
        val recorder = Recorder()
        val queue = queue(tracker, recorder) { TaskEdit("Original", "Old notes") }

        queue.submit("task-a", "  New title  ", "  New notes  ")

        // 乐观值在提交返回时立即出现，早于 Room/网络。
        assertEquals(TaskEdit("New title", "New notes"), tracker.values.value["task-a"])

        advanceUntilIdle()

        assertEquals(listOf(Triple("task-a", "New title", "New notes")), recorder.writes)
        assertEquals(1, recorder.syncs)
        assertEquals(1, recorder.applied)
        assertTrue(recorder.localFailures.isEmpty())
        // 成功也把结果交回协调器，由它查 409 冲突；队列本身不产生提示。
        assertEquals(listOf<SyncOutcome>(successOutcome()), recorder.syncOutcomes)
    }

    @Test
    fun `local write exception rolls back and reports`() = runTest {
        val tracker = OptimisticEdits()
        val recorder = Recorder()
        recorder.writeError = IOException("disk full")
        val queue = queue(tracker, recorder) { TaskEdit("Original", "Old notes") }

        queue.submit("task-a", "New title", "New notes")
        advanceUntilIdle()

        // 回滚到原值：乐观层清空，详情投影回到 Room 实体。
        assertNull(tracker.values.value["task-a"])
        assertEquals(1, recorder.localFailures.size)
        assertTrue(recorder.localFailures.single() is IOException)
        assertEquals(0, recorder.syncs)
        assertTrue(recorder.syncOutcomes.isEmpty())
    }

    @Test
    fun `local write returning false rolls back and reports`() = runTest {
        val tracker = OptimisticEdits()
        val recorder = Recorder()
        recorder.writeResult = { _, _, _ -> false }
        val queue = queue(tracker, recorder) { TaskEdit("Original", "Old notes") }

        queue.submit("task-a", "New title", "New notes")
        advanceUntilIdle()

        assertNull(tracker.values.value["task-a"])
        assertEquals(1, recorder.localFailures.size)
        assertTrue(recorder.localFailures.single() is TaskEditNotAppliedException)
        assertEquals(0, recorder.syncs)
        assertTrue(recorder.syncOutcomes.isEmpty())
    }

    @Test
    fun `sync failure keeps local edit and reports the reason`() = runTest {
        val tracker = OptimisticEdits()
        val recorder = Recorder()
        recorder.syncResult = SyncOutcome.Offline("no network")
        val queue = queue(tracker, recorder) { TaskEdit("Original", "Old notes") }

        queue.submit("task-a", "New title", "New notes")
        advanceUntilIdle()

        // 本地已经保存：乐观值不被回滚（Room 确认前仍在），同步结果交给协调器提示。
        assertEquals(TaskEdit("New title", "New notes"), tracker.values.value["task-a"])
        assertTrue(recorder.localFailures.isEmpty())
        assertEquals(1, recorder.syncOutcomes.size)
        assertTrue(recorder.syncOutcomes.single() is SyncOutcome.Offline)
    }

    @Test
    fun `sync exception keeps local edit and reports`() = runTest {
        val tracker = OptimisticEdits()
        val recorder = Recorder()
        recorder.syncError = IllegalStateException("sync crashed")
        val queue = queue(tracker, recorder) { TaskEdit("Original", "Old notes") }

        queue.submit("task-a", "New title", "New notes")
        advanceUntilIdle()

        assertEquals(TaskEdit("New title", "New notes"), tracker.values.value["task-a"])
        assertEquals(1, recorder.localFailures.size)
        assertTrue(recorder.syncOutcomes.isEmpty())
    }

    @Test
    fun `repeated save with the same values writes only once`() = runTest {
        val tracker = OptimisticEdits()
        val recorder = Recorder()
        val queue = queue(tracker, recorder) { TaskEdit("Original", "Old notes") }

        queue.submit("task-a", "New title", "New notes")
        queue.submit("task-a", "New title", "New notes")
        advanceUntilIdle()

        assertEquals(1, recorder.writes.size)
        assertEquals(1, recorder.syncs)
    }

    @Test
    fun `optimistic value survives until Room confirms then clears`() {
        val tracker = OptimisticEdits()

        tracker.begin("task-a", "New title", "New notes")
        // Room 还是旧值时不闪回、不清除。
        tracker.confirm("task-a", "Original", "Old notes")
        assertEquals(TaskEdit("New title", "New notes"), tracker.values.value["task-a"])

        tracker.confirm("task-a", "New title", "New notes")
        assertNull(tracker.values.value["task-a"])

        // 删除/归档或 taskKey 切换时由调用方直接清理。
        tracker.begin("task-a", "Another", "Edit")
        tracker.clear("task-a")
        assertNull(tracker.values.value["task-a"])
    }

    private class Recorder {
        val writes = mutableListOf<Triple<String, String, String>>()
        val localFailures = mutableListOf<Throwable>()
        val syncOutcomes = mutableListOf<SyncOutcome>()
        var syncs = 0
        var applied = 0
        var writeResult: (String, String, String) -> Boolean = { _, _, _ -> true }
        var writeError: Throwable? = null
        var syncResult: SyncOutcome? = successOutcome()
        var syncError: Throwable? = null
    }

    private fun TestScope.queue(
        tracker: OptimisticEdits,
        recorder: Recorder,
        current: () -> TaskEdit?,
    ) = TaskEditQueue(
        tracker = tracker,
        currentEdit = current,
        writer = TaskEditWriter { key, title, notes ->
            recorder.writes += Triple(key, title, notes)
            recorder.writeError?.let { throw it }
            recorder.writeResult(key, title, notes)
        },
        syncer = TaskEditSyncer {
            recorder.syncs++
            recorder.syncError?.let { throw it }
            recorder.syncResult
        },
        onApplied = { recorder.applied++ },
        onLocalFailure = { recorder.localFailures += it },
        onSyncOutcome = { recorder.syncOutcomes += it },
        scope = this,
    )
}

/**
 * ViewModel 级消息行为：生产里的 [TaskDetailViewModel] 直接使用 [TaskEditCoordinator]，
 * 因此这里覆盖成功静默、409 冲突提示、同步失败保留本地并提示、本地失败回滚提示。
 */
@OptIn(ExperimentalCoroutinesApi::class)
class TaskDetailEditCoordinatorTest {
    @Test
    fun `success without conflict stays silent`() = runTest {
        val harness = Harness()
        val coordinator = harness.coordinator(this)

        coordinator.submit("New title", "New notes")
        advanceUntilIdle()

        assertNull(harness.messages.value)
        // 本地编辑保留，等 Room 确认后再被清理。
        assertEquals(TaskEdit("New title", "New notes"), harness.tracker.values.value["task-a"])
    }

    @Test
    fun `success with outbox conflict shows the conflict message`() = runTest {
        val harness = Harness()
        harness.conflict = true
        val coordinator = harness.coordinator(this)

        coordinator.submit("New title", "New notes")
        advanceUntilIdle()

        val message = harness.messages.value
        assertNotNull(message)
        assertEquals(R.string.sync_conflict_kept_local, message?.resId)
        // 冲突不回滚：本地已保存的编辑继续展示，等待用户处理。
        assertEquals(TaskEdit("New title", "New notes"), harness.tracker.values.value["task-a"])
    }

    @Test
    fun `offline sync keeps local edit and shows saved-locally message`() = runTest {
        val harness = Harness()
        harness.syncResult = SyncOutcome.Offline("no network")
        val coordinator = harness.coordinator(this)

        coordinator.submit("New title", "New notes")
        advanceUntilIdle()

        assertEquals(R.string.sync_saved_local, harness.messages.value?.resId)
        assertEquals(TaskEdit("New title", "New notes"), harness.tracker.values.value["task-a"])
    }

    @Test
    fun `auth required sync keeps local edit and shows auth message`() = runTest {
        val harness = Harness()
        harness.syncResult = SyncOutcome.AuthRequired
        val coordinator = harness.coordinator(this)

        coordinator.submit("New title", "New notes")
        advanceUntilIdle()

        assertEquals(R.string.sync_auth_kept_local, harness.messages.value?.resId)
        assertEquals(TaskEdit("New title", "New notes"), harness.tracker.values.value["task-a"])
    }

    @Test
    fun `local write failure rolls back and shows an error message`() = runTest {
        val harness = Harness()
        harness.writeError = IOException("disk full")
        val coordinator = harness.coordinator(this)

        coordinator.submit("New title", "New notes")
        advanceUntilIdle()

        assertNotNull(harness.messages.value)
        assertNull(harness.tracker.values.value["task-a"])
        assertEquals(0, harness.syncs)
    }

    private class Harness {
        val tracker = OptimisticEdits()
        val messages = MutableStateFlow<UiMessage?>(null)
        var conflict = false
        var writes = 0
        var syncs = 0
        var writeError: Throwable? = null
        var syncResult: SyncOutcome? = successOutcome()

        fun coordinator(scope: TestScope) = TaskEditCoordinator(
            taskKey = "task-a",
            tracker = tracker,
            currentEdit = { TaskEdit("Original", "Old notes") },
            writer = TaskEditWriter { _, _, _ ->
                writes++
                writeError?.let { throw it }
                true
            },
            syncer = TaskEditSyncer {
                syncs++
                syncResult
            },
            hasConflict = { conflict },
            onApplied = {},
            message = messages,
            scope = scope,
        )
    }
}

private fun successOutcome() = SyncOutcome.Success(
    applied = 1,
    skipped = 0,
    pages = 1,
    usedSnapshot = false,
)
