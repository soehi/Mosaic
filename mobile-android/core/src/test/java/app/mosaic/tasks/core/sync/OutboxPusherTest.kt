package app.mosaic.tasks.core.sync

import app.mosaic.tasks.core.data.db.OutboxEntity
import app.mosaic.tasks.core.wire.ApiException
import app.mosaic.tasks.core.wire.SyncReceiptDto
import app.mosaic.tasks.core.wire.WireJson
import kotlinx.coroutines.test.runTest
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.IOException

class OutboxPusherTest {

    private var now = 1_000L

    private fun op(
        id: Long,
        operationId: String = "op-$id",
        taskKey: String = "11111111-1111-1111-1111-11111111111$id",
        status: String = OutboxEntity.PENDING,
        nextAt: Long = 0,
        attempts: Int = 0,
    ) = PendingOperation(
        id = id,
        operationId = operationId,
        taskKey = taskKey,
        payloadJson = """{"id":"$taskKey","title":"t$id","notes":"","isCompleted":false,"createdAtUtc":"2026-12-01T00:00:00Z","updatedAtUtc":"2026-12-01T00:00:00Z","revision":1,"completedAtUtc":null,"archivedAtUtc":null,"restoredAtUtc":null,"attachments":[]}""",
        deleted = false,
        baseServerRevision = 0,
        clientRevision = 1,
        attempts = attempts,
        nextAttemptAtEpochMs = nextAt,
        status = status,
        conflictJson = null,
    )

    private inner class FakeStore(initial: List<PendingOperation> = emptyList()) : OutboxStore {
        val ops = initial.toMutableList()
        var lastConflict: String? = null
        var failedCode: String? = null
        var retries = 0

        private fun update(id: Long, block: (PendingOperation) -> PendingOperation) {
            val index = ops.indexOfFirst { it.id == id }
            if (index >= 0) ops[index] = block(ops[index])
        }

        override suspend fun next(now: Long): PendingOperation? =
            ops.filter { it.status == OutboxEntity.PENDING && it.nextAttemptAtEpochMs <= now }
                .minByOrNull { it.id }

        override suspend fun markSending(op: PendingOperation) {
            update(op.id) { it.copy(status = OutboxEntity.SENDING) }
        }

        override suspend fun complete(op: PendingOperation, receipt: SyncReceiptDto) {
            ops.removeAll { it.id == op.id }
        }

        override suspend fun retryLater(
            op: PendingOperation,
            attempts: Int,
            nextAttemptAtEpochMs: Long,
            code: String?,
        ) {
            retries++
            update(op.id) {
                it.copy(
                    status = OutboxEntity.PENDING,
                    attempts = attempts,
                    nextAttemptAtEpochMs = nextAttemptAtEpochMs,
                )
            }
        }

        override suspend fun markConflict(op: PendingOperation, conflictJson: String, code: String) {
            lastConflict = conflictJson
            update(op.id) { it.copy(status = OutboxEntity.CONFLICT) }
        }

        override suspend fun fail(op: PendingOperation, code: String) {
            failedCode = code
            update(op.id) { it.copy(status = OutboxEntity.FAILED) }
        }

        override suspend fun rebaseAll(now: Long): Int = 0

        override suspend fun pendingCount(): Int = ops.size

        override suspend fun recoverSending() {
            for (index in ops.indices) {
                if (ops[index].status == OutboxEntity.SENDING) {
                    ops[index] = ops[index].copy(status = OutboxEntity.PENDING)
                }
            }
        }
    }

    private inner class FakeGateway(private val failures: MutableList<Throwable?> = mutableListOf()) :
        OutboxGateway {
        val commands = mutableListOf<String>()

        override suspend fun push(commandJson: String): SyncReceiptDto {
            commands += commandJson
            val failure = if (failures.isNotEmpty()) failures.removeAt(0) else null
            if (failure != null) throw failure
            return SyncReceiptDto(
                operationId = operationIdOf(commandJson),
                outcome = "applied",
                serverRevision = 1,
            )
        }
    }

    private fun operationIdOf(commandJson: String): String =
        WireJson.json.parseToJsonElement(commandJson).jsonObject["clientOperationId"]!!
            .jsonPrimitive.content

    private fun pusher(store: OutboxStore, gateway: OutboxGateway) = RoomOutboxPusher(
        store = store,
        gateway = gateway,
        deviceId = "device-1",
        clock = { now },
    )

    @Test
    fun sendsQueuedOperationsInOrder() = runTest {
        val store = FakeStore(listOf(op(1), op(2)))
        val gateway = FakeGateway()

        val outcome = pusher(store, gateway).push()

        assertEquals(PushOutcome.Done(2), outcome)
        assertEquals(listOf("op-1", "op-2"), gateway.commands.map(::operationIdOf))
        assertTrue(store.ops.isEmpty())
    }

    @Test
    fun retriesWithBackoffAndKeepsOperationId() = runTest {
        val store = FakeStore(listOf(op(1)))
        val gateway = FakeGateway(mutableListOf(IOException("offline")))
        val subject = pusher(store, gateway)

        assertEquals(PushOutcome.Offline::class, subject.push()::class)
        assertEquals(1, store.retries)
        val retryAt = store.ops.single().nextAttemptAtEpochMs
        assertEquals(now + RoomOutboxPusher.backoff(1), retryAt)

        // 未到点不重发
        assertEquals(PushOutcome.Done(0), subject.push())

        now = retryAt
        assertEquals(PushOutcome.Done(1), subject.push())
        assertEquals(2, gateway.commands.size)
        assertEquals(operationIdOf(gateway.commands[0]), operationIdOf(gateway.commands[1]))
        assertTrue(store.ops.isEmpty())
    }

    @Test
    fun conflictStopsQueueAndRecordsServerVersion() = runTest {
        val store = FakeStore(listOf(op(1), op(2)))
        val details = buildJsonObject {
            put("protocol", 2)
            put("baseServerRevision", 0)
            put(
                "current",
                buildJsonObject {
                    put("kind", "task")
                    put("key", op(1).taskKey)
                    put("serverRevision", 5)
                    put("deleted", false)
                    put(
                        "payload",
                        buildJsonObject {
                            put("id", op(1).taskKey)
                            put("title", "服务端版本")
                        },
                    )
                },
            )
        }
        val gateway = FakeGateway(
            mutableListOf(ApiException(409, "sync.conflict", "同步冲突", details = details)),
        )

        assertEquals(PushOutcome.Blocked, pusher(store, gateway).push())
        assertEquals(1, gateway.commands.size)
        assertEquals(OutboxEntity.CONFLICT, store.ops.first().status)
        assertTrue(store.lastConflict!!.contains("服务端版本"))
    }

    @Test
    fun epochMismatchRequestsRebase() = runTest {
        val store = FakeStore(listOf(op(1)))
        val gateway = FakeGateway(
            mutableListOf(ApiException(409, "sync.epoch_floor_mismatch", "重建")),
        )

        assertEquals(PushOutcome.NeedsRebase, pusher(store, gateway).push())
    }

    @Test
    fun authFailureIsNotRetried() = runTest {
        val store = FakeStore(listOf(op(1)))
        val gateway = FakeGateway(
            mutableListOf(ApiException(401, "auth.session_expired", "expired")),
        )

        assertEquals(PushOutcome.AuthRequired, pusher(store, gateway).push())
        assertEquals(0, store.retries)
    }

    @Test
    fun invalidCommandFailsWithoutRetry() = runTest {
        val store = FakeStore(listOf(op(1)))
        val gateway = FakeGateway(
            mutableListOf(ApiException(422, "sync.invalid", "invalid")),
        )

        val outcome = pusher(store, gateway).push()
        assertTrue(outcome is PushOutcome.Failed)
        assertEquals("sync.invalid", store.failedCode)
    }

    @Test
    fun recoversOperationsInterruptedByProcessDeath() = runTest {
        val store = FakeStore(listOf(op(1, status = OutboxEntity.SENDING)))
        val gateway = FakeGateway()

        assertEquals(PushOutcome.Done(1), pusher(store, gateway).push())
        assertEquals(1, gateway.commands.size)
    }

    @Test
    fun backoffGrowsAndIsCapped() {
        assertEquals(2_000L, RoomOutboxPusher.backoff(1))
        assertEquals(16_000L, RoomOutboxPusher.backoff(4))
        assertEquals(60_000L, RoomOutboxPusher.backoff(6))
    }
}
