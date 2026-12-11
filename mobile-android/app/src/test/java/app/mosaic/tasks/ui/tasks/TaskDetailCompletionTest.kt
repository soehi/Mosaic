package app.mosaic.tasks.ui.tasks

import java.io.IOException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.test.advanceUntilIdle
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * TaskDetailViewModel 完成写入流水线的 ViewModel 级测试。
 *
 * [TaskCompletionQueue] 就是 ViewModel 的 `setCompleted` 实现主体；writer 抽成
 * [TaskCompletionWriter] 后可在 JVM 上注入 fake。以下用例分别对以下变异变红：
 * - 删除锁内 `tracker.isLatest(token)` 门：旧意图仍会写库；
 * - 删除 catch 内的 `tracker.fail + onFailure`：当前失败不会回滚/提示；
 * - `OptimisticCompletions.clearAll` 删除序号：切 scope 后排队意图被跳过。
 */
@OptIn(ExperimentalCoroutinesApi::class)
class TaskDetailCompletionTest {
    @Test
    fun `an intent superseded before it starts never writes and never notifies`() = runTest {
        val writes = mutableListOf<Boolean>()
        val failures = mutableListOf<Throwable>()
        var applied = 0
        val tracker = OptimisticCompletions()
        val queue = TaskCompletionQueue(
            tracker = tracker,
            writer = TaskCompletionWriter { _, completed ->
                writes += completed
                if (completed) throw IOException("stale write must not run")
                true
            },
            onApplied = { applied++ },
            onFailure = { failures += it },
            scope = this,
        )

        queue.submit("task-a", completed = true)
        queue.submit("task-a", completed = false)
        advanceUntilIdle()

        // 旧意图在拿锁前已被取代，应整笔跳过；只有最后一次意图落库。
        assertEquals(listOf(false), writes)
        assertTrue(failures.isEmpty())
        assertEquals(1, applied)
        assertEquals(false, tracker.values.value["task-a"])
    }

    @Test
    fun `an in-flight older failure does not roll back or notify the newer intent`() = runTest {
        val firstStarted = CompletableDeferred<Unit>()
        val releaseFirst = CompletableDeferred<Unit>()
        val writes = mutableListOf<Boolean>()
        val failures = mutableListOf<Throwable>()
        val tracker = OptimisticCompletions()
        val queue = TaskCompletionQueue(
            tracker = tracker,
            writer = TaskCompletionWriter { _, completed ->
                writes += completed
                if (completed) {
                    firstStarted.complete(Unit)
                    releaseFirst.await()
                    throw IOException("stale write failed")
                }
                true
            },
            onApplied = {},
            onFailure = { failures += it },
            scope = this,
        )

        queue.submit("task-a", completed = true)
        firstStarted.await()
        queue.submit("task-a", completed = false)
        releaseFirst.complete(Unit)
        advanceUntilIdle()

        // 旧写入的失败发生在最新意图登记之后：不得回滚当前乐观值，也不得提示。
        assertTrue(failures.isEmpty())
        assertEquals(false, tracker.values.value["task-a"])
        assertEquals(listOf(true, false), writes)
    }

    @Test
    fun `current write failure rolls back and produces exactly one message`() = runTest {
        var applied = 0
        val failures = mutableListOf<Throwable>()
        val tracker = OptimisticCompletions()
        val queue = TaskCompletionQueue(
            tracker = tracker,
            writer = TaskCompletionWriter { _, _ -> throw IOException("write failed") },
            onApplied = { applied++ },
            onFailure = { failures += it },
            scope = this,
        )

        queue.submit("task-a", completed = true)
        advanceUntilIdle()

        assertNull(tracker.values.value["task-a"])
        assertEquals(1, failures.size)
        assertEquals(0, applied)
    }

    @Test
    fun `success keeps the overlay until Room confirms the authoritative value`() = runTest {
        var applied = 0
        val failures = mutableListOf<Throwable>()
        val tracker = OptimisticCompletions()
        val queue = TaskCompletionQueue(
            tracker = tracker,
            writer = TaskCompletionWriter { _, _ -> true },
            onApplied = { applied++ },
            onFailure = { failures += it },
            scope = this,
        )

        queue.submit("task-a", completed = true)
        advanceUntilIdle()

        // 写入成功但 Room 尚未发出新值时，乐观层必须保留，避免闪回旧实体。
        assertEquals(1, applied)
        assertEquals(true, tracker.values.value["task-a"])
        assertTrue(failures.isEmpty())

        // Room 权威值到达后由 confirm 清除。
        tracker.confirm("task-a", completed = true)
        assertNull(tracker.values.value["task-a"])
    }

    @Test
    fun `scope switch before a queued write starts still persists the last intent`() = runTest {
        val writes = mutableListOf<Boolean>()
        var applied = 0
        val tracker = OptimisticCompletions()
        val queue = TaskCompletionQueue(
            tracker = tracker,
            writer = TaskCompletionWriter { _, completed ->
                writes += completed
                true
            },
            onApplied = { applied++ },
            onFailure = {},
            scope = this,
        )

        queue.submit("task-a", completed = true)
        // 模拟点击完成后立即切 scope：只清投影值，排队中的意图仍应落库。
        tracker.clearAll()
        advanceUntilIdle()

        assertEquals(listOf(true), writes)
        assertEquals(1, applied)
        assertNull(tracker.values.value["task-a"])
    }

    @Test
    fun `retain clearing a row does not cancel its queued write`() = runTest {
        val writes = mutableListOf<Boolean>()
        val tracker = OptimisticCompletions()
        val queue = TaskCompletionQueue(
            tracker = tracker,
            writer = TaskCompletionWriter { _, completed ->
                writes += completed
                true
            },
            onApplied = {},
            onFailure = {},
            scope = this,
        )

        queue.submit("task-a", completed = true)
        tracker.retain(emptySet())
        advanceUntilIdle()

        assertEquals(listOf(true), writes)
        assertNull(tracker.values.value["task-a"])
    }
}
