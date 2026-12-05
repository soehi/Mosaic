package app.mosaic.tasks

import android.content.Context
import androidx.room.Room
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import app.mosaic.tasks.core.data.RoomSyncStore
import app.mosaic.tasks.core.data.db.MosaicDatabase
import app.mosaic.tasks.core.data.db.OutboxEntity
import app.mosaic.tasks.core.data.db.SyncStateEntity
import app.mosaic.tasks.core.data.db.TaskEntity
import app.mosaic.tasks.core.sync.ReconcileApplyResult
import app.mosaic.tasks.core.wire.SyncChangeDto
import app.mosaic.tasks.core.wire.WireJson
import java.util.UUID
import kotlinx.coroutines.runBlocking
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith

/**
 * Room 侧单项对账落盘回归。
 *
 * 这些用例直接走生产实现 [RoomSyncStore.applyReconciledItem]，不经过单测里的 FakeStore，
 * 覆盖评审要求的五类行为：deleted、deleted+outbox、非删除+outbox、低于本地 revision、
 * 游标/epoch 不推进，以及事务内 re-read epoch 的 TOCTOU 防护。
 */
@RunWith(AndroidJUnit4::class)
class ReconcileStoreInstrumentedTest {
    private val context: Context = InstrumentationRegistry.getInstrumentation().targetContext
    private lateinit var database: MosaicDatabase
    private lateinit var store: RoomSyncStore

    private val serverUrl = "http://127.0.0.1:9999"
    private val epoch = "0123456789abcdef0123456789abcdef"
    private val otherEpoch = "fedcba9876543210fedcba9876543210"
    private val taskKey = UUID.randomUUID().toString()

    @Before
    fun setUp() {
        database = Room.inMemoryDatabaseBuilder(context, MosaicDatabase::class.java)
            .allowMainThreadQueries()
            .build()
        store = RoomSyncStore(database, clock = { 1_000 })
    }

    @After
    fun tearDown() = database.close()

    private fun payload(title: String, revision: Long): String =
        """{"id":"$taskKey","title":"$title","notes":"","isCompleted":false,
           "createdAtUtc":"2026-01-01T00:00:00Z","updatedAtUtc":"2026-01-02T00:00:00Z",
           "revision":$revision,"completedAtUtc":null,"archivedAtUtc":null,"restoredAtUtc":null,
           "attachments":[]}"""

    private suspend fun seedBaseline(
        cursor: String = "42",
        baselineEpoch: String = epoch,
        snapshotId: String = "snap-1",
        lastSyncedAt: Long = 123,
    ) {
        database.syncStateDao().put(
            SyncStateEntity(
                origin = serverUrl,
                epoch = baselineEpoch,
                cursor = cursor,
                snapshotId = snapshotId,
                migrationState = "ready",
                migrationStateDetail = "v2",
                bootstrapped = true,
                lastSyncedAtEpochMs = lastSyncedAt,
                lastErrorCode = null,
            ),
        )
    }

    private fun localTask(serverRevision: Long, title: String = "本地"): TaskEntity = TaskEntity(
        key = taskKey,
        title = title,
        notes = "",
        isCompleted = false,
        archivedAtUtc = null,
        restoredAtUtc = null,
        completedAtUtc = null,
        createdAtUtc = "2026-01-01T00:00:00Z",
        updatedAtUtc = "2026-01-02T00:00:00Z",
        revision = serverRevision,
        serverRevision = serverRevision,
        attachmentCount = 0,
        payloadJson = payload(title, serverRevision),
        deleted = false,
        lastSyncedAtEpochMs = 0,
    )

    private suspend fun seedPendingOutbox(deleted: Boolean = false) {
        database.outboxDao().insert(
            OutboxEntity(
                operationId = "op-pending",
                taskKey = taskKey,
                payloadJson = if (deleted) null else payload("待发", 7),
                deleted = deleted,
                baseServerRevision = 1,
                clientRevision = 7,
                attempts = 0,
                status = OutboxEntity.PENDING,
                createdAtEpochMs = 0,
            ),
        )
    }

    private fun change(serverRevision: Long, deleted: Boolean = false, title: String = "服务端"): SyncChangeDto =
        SyncChangeDto(
            cursor = "99",
            serverRevision = serverRevision,
            kind = RoomSyncStore.TASK_KIND,
            key = taskKey,
            deleted = deleted,
            payload = if (deleted) null else WireJson.json.parseToJsonElement(payload(title, serverRevision)),
        )

    private suspend fun reconcile(change: SyncChangeDto, baselineEpoch: String = epoch): ReconcileApplyResult =
        store.applyReconciledItem(serverUrl, baselineEpoch, change, "ready", "v2")

    @Test
    fun deletedWithoutOutboxRemovesProjection() = runBlocking {
        seedBaseline()
        database.taskDao().upsert(localTask(serverRevision = 3))

        val result = reconcile(change(serverRevision = 4, deleted = true))

        assertTrue(result is ReconcileApplyResult.Applied)
        assertNull(database.taskDao().findTask(taskKey))
    }

    @Test
    fun deletedWithOutboxIsSkippedAndKeepsLocalIntent() = runBlocking {
        seedBaseline()
        database.taskDao().upsert(localTask(serverRevision = 3))
        seedPendingOutbox(deleted = true)

        val result = reconcile(change(serverRevision = 4, deleted = true)) as ReconcileApplyResult.Applied

        assertEquals(0, result.applied)
        assertEquals(1, result.skipped)
        // 本地仍保留乐观任务与待发命令，交给冲突流程。
        assertTrue(database.taskDao().findTask(taskKey) != null)
        assertEquals(1, database.outboxDao().forTask(taskKey).size)
    }

    @Test
    fun nonDeletedWithOutboxIsSkippedWithoutOverwritingLocal() = runBlocking {
        seedBaseline()
        database.taskDao().upsert(localTask(serverRevision = 3, title = "本地编辑"))
        seedPendingOutbox()

        val result = reconcile(change(serverRevision = 9, title = "服务端新值")) as ReconcileApplyResult.Applied

        assertEquals(0, result.applied)
        assertEquals(1, result.skipped)
        assertEquals("本地编辑", database.taskDao().findTask(taskKey)?.title)
    }

    @Test
    fun olderRevisionDoesNotOverwriteNewerProjection() = runBlocking {
        seedBaseline()
        database.taskDao().upsert(localTask(serverRevision = 10, title = "较新投影"))

        val result = reconcile(change(serverRevision = 5, title = "旧值")) as ReconcileApplyResult.Applied

        assertEquals(0, result.applied)
        assertEquals(1, result.skipped)
        val kept = database.taskDao().findTask(taskKey)
        assertEquals("较新投影", kept?.title)
        assertEquals(10L, kept?.serverRevision)
    }

    @Test
    fun reconcileDoesNotAdvanceCursorOrEpoch() = runBlocking {
        seedBaseline(cursor = "42", snapshotId = "snap-1", lastSyncedAt = 123)
        database.taskDao().upsert(localTask(serverRevision = 2))

        val result = reconcile(change(serverRevision = 8, title = "服务端当前")) as ReconcileApplyResult.Applied

        assertEquals(1, result.applied)
        val state = requireNotNull(database.syncStateDao().get())
        assertEquals("42", state.cursor)
        assertEquals(epoch, state.epoch)
        assertEquals("snap-1", state.snapshotId)
        assertEquals(123L, state.lastSyncedAtEpochMs)
    }

    @Test
    fun staleEpochDuringReconcileIsRejectedWithoutWriting() = runBlocking {
        seedBaseline(baselineEpoch = otherEpoch)
        database.taskDao().upsert(localTask(serverRevision = 2, title = "本地"))

        // 调用方持有的是取数前读到的 epoch，事务内重新读取发现基线已切换。
        val result = reconcile(change(serverRevision = 8, title = "服务端"), baselineEpoch = epoch)

        assertTrue(result is ReconcileApplyResult.EpochMismatch)
        result as ReconcileApplyResult.EpochMismatch
        assertEquals(epoch, result.expectedEpoch)
        assertEquals(otherEpoch, result.actualEpoch)
        // 未写投影、未改基线。
        assertEquals("本地", database.taskDao().findTask(taskKey)?.title)
        assertEquals(otherEpoch, database.syncStateDao().get()?.epoch)
    }
}
