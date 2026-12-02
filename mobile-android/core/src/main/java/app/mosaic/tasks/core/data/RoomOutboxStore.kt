package app.mosaic.tasks.core.data

import androidx.room.withTransaction
import app.mosaic.tasks.core.data.db.MosaicDatabase
import app.mosaic.tasks.core.data.db.OutboxEntity
import app.mosaic.tasks.core.sync.OutboxStore
import app.mosaic.tasks.core.sync.PendingOperation
import app.mosaic.tasks.core.sync.TaskCommands
import app.mosaic.tasks.core.wire.SyncReceiptDto
import app.mosaic.tasks.core.wire.WireJson

/** 把 outbox 状态机落到 Room；发送成功后在同一个事务里应用服务端回执。 */
class RoomOutboxStore(
    private val database: MosaicDatabase,
    private val clock: () -> Long = System::currentTimeMillis,
    private val newOperationId: () -> String = TaskCommands::newOperationId,
) : OutboxStore {

    private val dao get() = database.outboxDao()

    override suspend fun next(now: Long): PendingOperation? = dao.next(now)?.toPending()

    override suspend fun markSending(op: PendingOperation) {
        dao.markSending(op.operationId)
    }

    override suspend fun complete(op: PendingOperation, receipt: SyncReceiptDto) {
        database.withTransaction {
            dao.deleteById(op.id)
            val change = receipt.change ?: return@withTransaction
            if (change.kind != TaskCommands.KIND || change.key.isBlank()) return@withTransaction
            val key = plainKey(change.key)
            if (change.deleted) {
                database.taskDao().deleteByKey(key)
                database.attachmentDao().deleteForTask(key)
                dao.deleteForTask(key)
                return@withTransaction
            }
            val payload = change.payload ?: return@withTransaction
            val dto = TaskMapper.decode(payload) ?: return@withTransaction
            val payloadJson = payload.toString()
            val entity = TaskMapper.toEntity(
                payload = dto,
                itemKey = key,
                serverRevision = change.serverRevision,
                payloadJson = payloadJson,
                syncedAtEpochMs = clock(),
            ) ?: return@withTransaction
            database.taskDao().upsert(entity)
            database.attachmentDao().deleteForTask(entity.key)
            database.attachmentDao().upsertAll(TaskMapper.attachments(dto, entity.key))
            // 同任务的后续命令基于这次回执的 revision 继续发送。
            dao.rebaseTask(entity.key, change.serverRevision)
            // 回执可能对应旧命令，而本地还有更晚的编辑。此时投影必须停在最新意图上，
            // 否则用户的下一次编辑会以旧值为基础入队，把中间那次修改丢掉。
            val latest = dao.forTask(entity.key).lastOrNull() ?: return@withTransaction
            if (latest.deleted) {
                database.taskDao().deleteByKey(entity.key)
                database.attachmentDao().deleteForTask(entity.key)
                return@withTransaction
            }
            val latestJson = latest.payloadJson ?: return@withTransaction
            val latestDto = runCatching { WireJson.json.parseToJsonElement(latestJson) }
                .getOrNull()
                ?.let(TaskMapper::decode)
                ?: return@withTransaction
            val projected = TaskMapper.toEntity(
                payload = latestDto,
                itemKey = entity.key,
                serverRevision = change.serverRevision,
                payloadJson = latestJson,
                syncedAtEpochMs = clock(),
            ) ?: return@withTransaction
            database.taskDao().upsert(projected)
        }
    }

    override suspend fun retryLater(
        op: PendingOperation,
        attempts: Int,
        nextAttemptAtEpochMs: Long,
        code: String?,
    ) {
        dao.retryLater(op.operationId, attempts, nextAttemptAtEpochMs, code)
    }

    override suspend fun markConflict(op: PendingOperation, conflictJson: String, code: String) {
        dao.markConflict(op.operationId, conflictJson, code)
    }

    override suspend fun fail(op: PendingOperation, code: String) {
        dao.markFailed(op.operationId, code)
    }

    override suspend fun rebaseAll(now: Long): Int {
        var rebased = 0
        database.withTransaction {
            val ops = dao.all()
            val lastByTask = ops.groupBy { it.taskKey }.mapValues { it.value.last() }
            ops.filter { lastByTask[it.taskKey]?.id != it.id }.forEach { dao.deleteById(it.id) }
            for ((taskKey, op) in lastByTask) {
                val task = database.taskDao().findTask(taskKey)
                val base = task?.serverRevision ?: 0L
                if (op.deleted && task == null) {
                    dao.deleteById(op.id)
                    continue
                }
                dao.rebaseOne(op.id, newOperationId(), base, now)
                rebased++
            }
        }
        return rebased
    }

    override suspend fun pendingCount(): Int = dao.count()

    override suspend fun recoverSending() {
        dao.resetSending()
    }

    private fun plainKey(key: String): String =
        if (key.startsWith("task.")) key.removePrefix("task.") else key

    private fun OutboxEntity.toPending(): PendingOperation = PendingOperation(
        id = id,
        operationId = operationId,
        taskKey = taskKey,
        payloadJson = payloadJson,
        deleted = deleted,
        baseServerRevision = baseServerRevision,
        clientRevision = clientRevision,
        attempts = attempts,
        nextAttemptAtEpochMs = nextAttemptAtEpochMs,
        status = status,
        conflictJson = conflictJson,
    )
}
