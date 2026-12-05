package app.mosaic.tasks

import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithText
import androidx.room.Room
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import app.mosaic.tasks.core.auth.SessionState
import app.mosaic.tasks.core.data.RoomOutboxStore
import app.mosaic.tasks.core.data.TaskWriter
import app.mosaic.tasks.core.data.db.MosaicDatabase
import app.mosaic.tasks.core.data.db.OutboxEntity
import app.mosaic.tasks.core.model.TaskScope
import app.mosaic.tasks.core.sync.SyncOutcome
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

/**
 * M2 端到端：本地写入先进 outbox，随后一次同步把命令推到本机服务端。
 * “断网”阶段通过不触发同步来模拟：写入全部落在本地，队列合并成一条命令。
 * 服务端一致性用“清空缓存 → 快照重建”验证：重建后的任务来自服务端。
 */
@RunWith(AndroidJUnit4::class)
class WritesQueueAndSyncInstrumentedTest {

    @get:Rule
    val rule = createAndroidComposeRule<MainActivity>()

    @Test
    fun taskListFlowEmitsLocalWrite() {
        rule.signOutIfActive()
        rule.signInM1()
        rule.waitUntil(timeoutMillis = 20_000) {
            rule.onAllNodesWithText("准备本周演示").fetchSemanticsNodes().isNotEmpty()
        }

        val app = InstrumentationRegistry.getInstrumentation()
            .targetContext.applicationContext as MosaicApplication
        val container = app.container
        val identity = (container.session.state.value as SessionState.Active).identity
        val cache = container.cacheFor(identity.account)

        runBlocking {
            val key = requireNotNull(cache.writer.create("Flow probe ${System.currentTimeMillis()}", ""))
            val emitted = kotlinx.coroutines.withTimeout(5_000) {
                cache.repository.observeTasks(TaskScope.PENDING, "")
                    .first { list -> list.any { it.key == key } }
            }
            assertTrue(emitted.any { it.key == key })
        }
    }

    @Test
    fun queuedWritesReachServerAndSurviveSnapshotRebuild() {
        rule.signOutIfActive()
        rule.signInM1()
        rule.waitUntil(timeoutMillis = 20_000) {
            rule.onAllNodesWithText("准备本周演示").fetchSemanticsNodes().isNotEmpty()
        }

        val app = InstrumentationRegistry.getInstrumentation()
            .targetContext.applicationContext as MosaicApplication
        val container = app.container
        val identity = (container.session.state.value as SessionState.Active).identity
        val cache = container.cacheFor(identity.account)

        runBlocking {
            // 基线：先同步一次，确保队列是空的。
            val baseline = cache.syncRunner.run()
            assertTrue("baseline sync failed: $baseline", baseline is SyncOutcome.Success)
            assertEquals(0, cache.outbox.count())

            val title = "M2 离线任务 ${System.currentTimeMillis()}"
            val key = requireNotNull(cache.writer.create(title, "离线创建并完成"))
            assertTrue(cache.writer.setCompleted(key, true))
            // 重复点击不产生第二条命令。
            assertFalse(cache.writer.setCompleted(key, true))
            assertEquals(1, cache.outbox.count())

            val queued = cache.repository.task(key)
            assertNotNull(queued)
            assertEquals(true, queued!!.isCompleted)
            assertEquals(0L, queued.serverRevision)

            // “恢复网络”：一次同步推送 outbox，再拉取增量。
            val synced = cache.syncRunner.run()
            assertTrue("sync failed: $synced", synced is SyncOutcome.Success)
            assertTrue((synced as SyncOutcome.Success).pushed >= 1)
            assertEquals(0, cache.outbox.count())

            val applied = cache.repository.task(key)
            assertNotNull(applied)
            assertTrue("serverRevision=${applied!!.serverRevision}", applied.serverRevision > 0)
            assertEquals(title, applied.title)
            assertEquals(true, applied.isCompleted)

            // 服务端一致性：清空本地缓存后从服务端快照重建，任务与状态必须还在。
            cache.repository.clearCache()
            val rebuilt = cache.syncRunner.run()
            assertTrue("rebuild sync failed: $rebuilt", rebuilt is SyncOutcome.Success)
            assertTrue((rebuilt as SyncOutcome.Success).usedSnapshot)

            val fromServer = cache.repository.task(key)
            assertNotNull("task missing after snapshot rebuild", fromServer)
            assertEquals(title, fromServer!!.title)
            assertEquals(true, fromServer.isCompleted)
            assertTrue(fromServer.serverRevision > 0)
        }
    }

    @Test
    fun roomOutboxBackoffPreventsSameTaskOvertaking() = withIsolatedRoom { database ->
        val now = 1_000L
        val writer = TaskWriter(database, "room-test-device", clock = { now })
        val store = RoomOutboxStore(database)
        val dao = database.outboxDao()
        val task = requireNotNull(writer.create("Older edit", ""))
        val older = requireNotNull(store.next(now))
        store.markSending(older)
        assertTrue(writer.edit(task, "Newer edit", ""))
        val newer = dao.forTask(task).last()
        assertEquals(OutboxEntity.PENDING, newer.status)
        assertNull(store.next(now))

        val retryAt = now + 2_000
        store.retryLater(older, attempts = 1, nextAttemptAtEpochMs = retryAt, code = null)
        assertNull(store.next(now))
        val other = requireNotNull(writer.create("Unrelated task", ""))
        val otherCommand = requireNotNull(store.next(now))
        assertEquals(other, otherCommand.taskKey)
        dao.deleteById(otherCommand.id)

        assertNull(store.next(retryAt - 1))
        assertEquals(older.operationId, store.next(retryAt)?.operationId)
        dao.deleteById(older.id)
        assertEquals(newer.operationId, store.next(retryAt)?.operationId)
    }

    @Test
    fun roomOutboxConflictPreventsSameTaskOvertaking() = withIsolatedRoom { database ->
        val now = 1_000L
        val writer = TaskWriter(database, "room-test-device", clock = { now })
        val store = RoomOutboxStore(database)
        val dao = database.outboxDao()
        val task = requireNotNull(writer.create("Conflicted edit", ""))
        val conflict = requireNotNull(store.next(now))
        store.markSending(conflict)
        assertTrue(writer.edit(task, "Newer edit during conflict", ""))
        store.markConflict(conflict, "{}", "sync.conflict")
        assertNull(store.next(now))
        val other = requireNotNull(writer.create("Unrelated task", ""))
        assertEquals(other, store.next(now)?.taskKey)

        // An unresolved conflict blocks successors; a terminal failure does not block them.
        dao.markFailed(conflict.operationId, "sync.invalid")
        assertEquals(dao.forTask(task).last().operationId, store.next(now)?.operationId)
    }

    private fun withIsolatedRoom(test: suspend (MosaicDatabase) -> Unit) = runBlocking {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val database = Room.inMemoryDatabaseBuilder(context, MosaicDatabase::class.java).build()
        try {
            test(database)
        } finally {
            database.close()
        }
    }
}
