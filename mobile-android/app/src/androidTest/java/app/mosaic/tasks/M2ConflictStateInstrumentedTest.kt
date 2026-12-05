package app.mosaic.tasks

import androidx.room.Room
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import app.mosaic.tasks.core.data.RoomOutboxStore
import app.mosaic.tasks.core.data.RoomSyncStore
import app.mosaic.tasks.core.data.TaskWriter
import app.mosaic.tasks.core.data.db.MosaicDatabase
import app.mosaic.tasks.core.data.db.OutboxEntity
import app.mosaic.tasks.core.data.db.TaskEntity
import app.mosaic.tasks.core.sync.PendingOperation
import app.mosaic.tasks.core.sync.TaskCommands
import app.mosaic.tasks.core.wire.ReceiptItemDto
import app.mosaic.tasks.core.wire.SnapshotDto
import app.mosaic.tasks.core.wire.SnapshotItemDto
import app.mosaic.tasks.core.wire.SyncReceiptDto
import app.mosaic.tasks.core.wire.WireJson
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith

/**
 * M2 冲突与快照边界：真实 Room + 真实 DAO，不经过登录界面。
 *
 * 覆盖 409 两个按钮、冲突后继续编辑、回执晚于本地新编辑，以及快照重建时
 * 待发送删除不能被丢掉（否则任务会在下次拉取时从服务端复活）。
 */
@RunWith(AndroidJUnit4::class)
class M2ConflictStateInstrumentedTest {

    private val now = 10_000L
    private val key = "4d6835a0-3396-450c-aaf7-dfca540ca8f4"

    @Test
    fun useServerAppliesRemoteAndClearsWholeTaskQueue() = withRoom { database ->
        val dao = database.outboxDao()
        database.taskDao().upsert(entity(title = "local", serverRevision = 1, revision = 2))
        val conflicted = conflictOp(database, remoteTitle = "remote", remoteRevision = 9)
        dao.insert(conflicted)
        val writer = TaskWriter(database, "device", clock = { now })

        assertTrue(writer.resolveConflict(conflicted.operationId, true))

        val task = database.taskDao().findTask(key)!!
        assertEquals("remote", task.title)
        assertEquals(5L, task.serverRevision)
        assertTrue(dao.forTask(key).isEmpty())
    }

    @Test
    fun keepLocalAfterConflictUsesNewestQueuedEdit() = withRoom { database ->
        val dao = database.outboxDao()
        // 冲突发生时本地是 v1，用户随后又改成 v2；queue 里因此有 conflict(v1) + pending(v2)。
        database.taskDao().upsert(entity(title = "local-v2", serverRevision = 1, revision = 3))
        val conflicted = conflictOp(database, remoteTitle = "remote", remoteRevision = 9)
        dao.insert(conflicted)
        val newer = entity(title = "local-v2", serverRevision = 1, revision = 3)
        dao.insert(
            OutboxEntity(
                operationId = "newer-op",
                taskKey = key,
                payloadJson = TaskCommands.payloadJson(newer),
                deleted = false,
                baseServerRevision = 1,
                clientRevision = 3,
                status = OutboxEntity.PENDING,
                createdAtEpochMs = now,
            ),
        )
        val writer = TaskWriter(database, "device", clock = { now })

        assertTrue(writer.resolveConflict(conflicted.operationId, useServer = false))

        val task = database.taskDao().findTask(key)!!
        assertEquals("local-v2", task.title)
        assertEquals(5L, task.serverRevision)
        val queued = dao.forTask(key)
        assertEquals(1, queued.size)
        val rebuilt = queued.single()
        assertEquals(OutboxEntity.PENDING, rebuilt.status)
        assertEquals(5L, rebuilt.baseServerRevision)
        assertNotEquals(conflicted.operationId, rebuilt.operationId)
        assertEquals("local-v2", rebuilt.payloadTitle())
    }

    @Test
    fun editAfterAttemptedRetryAppendsInsteadOfCollapsing() = withRoom { database ->
        val dao = database.outboxDao()
        val writer = TaskWriter(database, "device", clock = { now })
        val store = RoomOutboxStore(database, clock = { now })
        val taskKey = requireNotNull(writer.create("first", ""))
        val sent = requireNotNull(store.next(now))
        store.markSending(sent)
        store.retryLater(sent, attempts = 1, nextAttemptAtEpochMs = now + 5_000, code = "network")

        assertTrue(writer.edit(taskKey, "second", ""))

        val queued = dao.forTask(taskKey)
        assertEquals(2, queued.size)
        assertEquals(sent.operationId, queued.first().operationId)
        assertEquals("second", queued.last().payloadTitle())
    }

    @Test
    fun restartRecoversInFlightCommandWithSameOperationId() = withRoom { database ->
        val dao = database.outboxDao()
        val writer = TaskWriter(database, "device", clock = { now })
        val store = RoomOutboxStore(database, clock = { now })
        val taskKey = requireNotNull(writer.create("sent before crash", ""))
        val sent = requireNotNull(store.next(now))
        store.markSending(sent)
        // 进程在收到回执前被杀：重启后 recoverSending 必须把在途命令放回队列。
        store.recoverSending()

        val recovered = requireNotNull(store.next(now))
        assertEquals(sent.operationId, recovered.operationId)
        assertEquals(OutboxEntity.PENDING, recovered.status)
        assertEquals(taskKey, recovered.taskKey)
        assertEquals(sent.taskKey, dao.forTask(taskKey).single().taskKey)
    }

    @Test
    fun editAfterRecoveringSendingReplaysOriginalBeforeRebasedEdit() = withRoom { database ->
        val writer = TaskWriter(database, "device", clock = { now })
        val store = RoomOutboxStore(database, clock = { now })
        val taskKey = requireNotNull(writer.create("original", ""))
        val sent = requireNotNull(store.next(now))
        store.markSending(sent)
        store.recoverSending()

        assertTrue(writer.edit(taskKey, "new edit", ""))

        val replay = requireNotNull(store.next(now))
        assertEquals(sent.operationId, replay.operationId)
        assertEquals(sent.payloadJson, replay.payloadJson)
        assertEquals(sent.clientRevision, replay.clientRevision)
        assertEquals(sent.baseServerRevision, replay.baseServerRevision)
        store.markSending(replay)
        store.complete(replay, SyncReceiptDto(
            operationId = replay.operationId,
            change = ReceiptItemDto(
                kind = "task",
                key = taskKey,
                serverRevision = 7,
                revision = replay.clientRevision,
                payload = WireJson.json.parseToJsonElement(requireNotNull(replay.payloadJson)),
            ),
        ))

        val next = requireNotNull(store.next(now))
        assertNotEquals(sent.operationId, next.operationId)
        assertEquals(7L, next.baseServerRevision)
        assertEquals("new edit", database.outboxDao().forTask(taskKey).single().payloadTitle())
        assertEquals("new edit", database.taskDao().findTask(taskKey)?.title)
    }

    @Test
    fun keepLocalPreservesDeleteConflictWithTombstone() = verifyDeleteConflict(withTombstone = true)

    @Test
    fun keepLocalPreservesDeleteConflictWithoutTombstone() = verifyDeleteConflict(withTombstone = false)

    private fun verifyDeleteConflict(withTombstone: Boolean) = withRoom { database ->
        val dao = database.outboxDao()
        val conflicted = conflictOp(database, remoteTitle = "remote", remoteRevision = 9)
            .copy(payloadJson = null, deleted = true)
        if (withTombstone) {
            database.taskDao().upsert(entity("local", 1, conflicted.clientRevision, deleted = true))
        }
        dao.insert(conflicted)
        val writer = TaskWriter(database, "device", clock = { now })

        assertTrue(writer.resolveConflict(conflicted.operationId, useServer = false))

        val queued = dao.forTask(key).single()
        assertNotEquals(conflicted.operationId, queued.operationId)
        assertTrue(queued.deleted)
        assertNull(queued.payloadJson)
        assertEquals(conflicted.clientRevision, queued.clientRevision)
        assertEquals(5L, queued.baseServerRevision)
        val task = database.taskDao().findTask(key)
        assertEquals(if (withTombstone) true else null, task?.deleted)
    }

    @Test
    fun receiptDoesNotReviveFailedCommand() = withRoom { database ->
        val dao = database.outboxDao()
        val current = entity(title = "local", serverRevision = 3, revision = 4)
        database.taskDao().upsert(current)
        val sent = OutboxEntity(
            operationId = "sent-op",
            taskKey = key,
            payloadJson = TaskCommands.payloadJson(current),
            deleted = false,
            baseServerRevision = 3,
            clientRevision = 4,
            attempts = 1,
            status = OutboxEntity.SENDING,
            createdAtEpochMs = now - 2_000,
        )
        val sentId = dao.insert(sent)
        dao.insert(
            OutboxEntity(
                operationId = "failed-op",
                taskKey = key,
                payloadJson = TaskCommands.payloadJson(current),
                deleted = false,
                baseServerRevision = 3,
                clientRevision = 4,
                status = OutboxEntity.FAILED,
                lastErrorCode = "sync.validation",
                createdAtEpochMs = now - 1_000,
            ),
        )
        val store = RoomOutboxStore(database, clock = { now })

        store.complete(
            PendingOperation(
                id = sentId,
                operationId = sent.operationId,
                taskKey = key,
                payloadJson = sent.payloadJson,
                deleted = false,
                baseServerRevision = 3,
                clientRevision = 4,
                attempts = 1,
                nextAttemptAtEpochMs = now,
                status = OutboxEntity.SENDING,
                conflictJson = null,
            ),
            SyncReceiptDto(
                operationId = sent.operationId,
                change = ReceiptItemDto(
                    kind = "task",
                    key = key,
                    serverRevision = 4,
                    revision = 4,
                    payload = WireJson.json.parseToJsonElement(requireNotNull(sent.payloadJson)),
                ),
            ),
        )

        val failed = dao.forTask(key).single { it.operationId == "failed-op" }
        assertEquals("不可重试的 4xx 命令不能被回执复活", OutboxEntity.FAILED, failed.status)
        assertEquals(3L, failed.baseServerRevision)
    }

    @Test
    fun snapshotKeepsDeleteIntentForTaskStillOnServer() = withRoom { database ->
        val dao = database.outboxDao()
        dao.insert(
            OutboxEntity(
                operationId = "delete-op",
                taskKey = key,
                payloadJson = null,
                deleted = true,
                baseServerRevision = 1,
                clientRevision = 2,
                status = OutboxEntity.PENDING,
                createdAtEpochMs = now,
            ),
        )
        val store = RoomSyncStore(database, clock = { now })

        store.replaceFromSnapshot(
            "http://127.0.0.1:5180",
            SnapshotDto(
                protocol = 2,
                epoch = "a".repeat(32),
                cursor = "7",
                snapshotId = "snap-7",
                items = listOf(
                    SnapshotItemDto(
                        kind = "task",
                        key = key,
                        serverRevision = 4,
                        revision = 5,
                        payload = payloadOf(key, "server copy"),
                    ),
                ),
            ),
            migrationState = null,
            migrationStateDetail = null,
        )

        assertNull("本地已删除的任务不应被快照重新显示", database.taskDao().findTask(key))
        val queued = dao.forTask(key)
        assertEquals("待发送删除不能在快照重建时被丢掉", 1, queued.size)
        val op = queued.single()
        assertTrue(op.deleted)
        assertEquals(4L, op.baseServerRevision)
        assertNotEquals("delete-op", op.operationId)
    }

    @Test
    fun snapshotDropsDeleteIntentWhenServerAlreadyDeleted() = withRoom { database ->
        val dao = database.outboxDao()
        dao.insert(
            OutboxEntity(
                operationId = "delete-op",
                taskKey = key,
                payloadJson = null,
                deleted = true,
                baseServerRevision = 1,
                clientRevision = 2,
                status = OutboxEntity.PENDING,
                createdAtEpochMs = now,
            ),
        )
        val store = RoomSyncStore(database, clock = { now })

        store.replaceFromSnapshot(
            "http://127.0.0.1:5180",
            SnapshotDto(protocol = 2, epoch = "a".repeat(32), cursor = "7", snapshotId = "snap-7"),
            migrationState = null,
            migrationStateDetail = null,
        )

        assertTrue(dao.forTask(key).isEmpty())
    }

    @Test
    fun lateReceiptDoesNotRollBackNewerLocalEdit() = withRoom { database ->
        val dao = database.outboxDao()
        val current = entity(title = "local-v2", serverRevision = 3, revision = 4)
        database.taskDao().upsert(current)
        val older = OutboxEntity(
            operationId = "older-op",
            taskKey = key,
            payloadJson = TaskCommands.payloadJson(entity(title = "local-v1", serverRevision = 3, revision = 3)),
            deleted = false,
            baseServerRevision = 3,
            clientRevision = 3,
            attempts = 1,
            nextAttemptAtEpochMs = now,
            status = OutboxEntity.SENDING,
            createdAtEpochMs = now - 2_000,
        )
        val olderId = dao.insert(older)
        dao.insert(
            OutboxEntity(
                operationId = "newer-op",
                taskKey = key,
                payloadJson = TaskCommands.payloadJson(current),
                deleted = false,
                baseServerRevision = 3,
                clientRevision = 4,
                status = OutboxEntity.PENDING,
                createdAtEpochMs = now - 1_000,
            ),
        )
        val store = RoomOutboxStore(database, clock = { now })
        val receipt = SyncReceiptDto(
            operationId = older.operationId,
            change = ReceiptItemDto(
                kind = "task",
                key = key,
                serverRevision = 4,
                revision = 3,
                payload = TaskCommands.payloadJson(entity(title = "local-v1", serverRevision = 4, revision = 3))
                    .let(WireJson.json::parseToJsonElement),
            ),
        )

        store.complete(
            PendingOperation(
                id = olderId,
                operationId = older.operationId,
                taskKey = key,
                payloadJson = older.payloadJson,
                deleted = false,
                baseServerRevision = 3,
                clientRevision = 3,
                attempts = 1,
                nextAttemptAtEpochMs = now,
                status = OutboxEntity.SENDING,
                conflictJson = null,
            ),
            receipt,
        )

        val task = database.taskDao().findTask(key)!!
        assertEquals("回执对应的旧命令不能覆盖更新的本地编辑", "local-v2", task.title)
        assertEquals(4L, task.serverRevision)
        val queued = dao.forTask(key).single()
        assertEquals("newer-op", queued.operationId)
        assertEquals("local-v2", queued.payloadTitle())
        assertEquals(4L, queued.baseServerRevision)
    }

    // ------------------------------------------------------------------ helpers

    private fun withRoom(test: suspend (MosaicDatabase) -> Unit) = runBlocking {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val database = Room.inMemoryDatabaseBuilder(context, MosaicDatabase::class.java).build()
        try {
            test(database)
        } finally {
            database.close()
        }
    }

    private fun entity(
        title: String,
        serverRevision: Long,
        revision: Long,
        deleted: Boolean = false,
    ): TaskEntity {
        val base = TaskEntity(
            key = key,
            title = title,
            notes = "",
            isCompleted = false,
            archivedAtUtc = null,
            restoredAtUtc = null,
            completedAtUtc = null,
            createdAtUtc = "2026-12-02T00:00:00Z",
            updatedAtUtc = "2026-12-02T00:00:01Z",
            revision = revision,
            serverRevision = serverRevision,
            attachmentCount = 0,
            payloadJson = "{}",
            deleted = deleted,
            lastSyncedAtEpochMs = now,
        )
        return base.copy(payloadJson = TaskCommands.payloadJson(base))
    }

    /** 与服务端 409 `sync.conflict` 的 details 同形：current 是服务端当前条目。 */
    private fun conflictOp(
        database: MosaicDatabase,
        remoteTitle: String,
        remoteRevision: Long,
    ): OutboxEntity {
        val local = entity(title = "local", serverRevision = 1, revision = 2)
        val remote = entity(title = remoteTitle, serverRevision = 5, revision = remoteRevision)
        val details = buildJsonObject {
            put("protocol", 2)
            put("operationId", "peer-op")
            put("requestSha256", "ignored")
            put("baseServerRevision", 1)
            put("current", buildJsonObject {
                put("kind", "task")
                put("key", key)
                put("serverRevision", 5)
                put("revision", remoteRevision)
                put("deleted", false)
                put("payload", WireJson.json.parseToJsonElement(remote.payloadJson))
                put("attachments", JsonArray(emptyList()))
            })
        }
        return OutboxEntity(
            operationId = "conflict-op",
            taskKey = key,
            payloadJson = local.payloadJson,
            deleted = false,
            baseServerRevision = 1,
            clientRevision = 2,
            attempts = 1,
            status = OutboxEntity.CONFLICT,
            conflictJson = details.toString(),
            lastErrorCode = "sync.conflict",
            createdAtEpochMs = now,
        )
    }

    private fun payloadOf(taskKey: String, title: String): JsonObject = buildJsonObject {
        put("id", taskKey)
        put("title", title)
        put("notes", "")
        put("isCompleted", false)
        put("createdAtUtc", "2026-12-02T00:00:00Z")
        put("updatedAtUtc", "2026-12-02T00:00:01Z")
        put("revision", 5)
        put("completedAtUtc", JsonNull)
        put("archivedAtUtc", JsonNull)
        put("restoredAtUtc", JsonNull)
        put("attachments", JsonArray(emptyList()))
    }

    private fun OutboxEntity.payloadTitle(): String =
        WireJson.json.parseToJsonElement(requireNotNull(payloadJson))
            .jsonObject["title"]!!
            .jsonPrimitive
            .content
}
