package app.mosaic.tasks.core.data

import androidx.room.withTransaction
import app.mosaic.tasks.core.data.db.MosaicDatabase
import app.mosaic.tasks.core.data.db.OutboxEntity
import app.mosaic.tasks.core.data.db.TaskEntity
import app.mosaic.tasks.core.sync.TaskCommands
import app.mosaic.tasks.core.util.IsoTime
import app.mosaic.tasks.core.wire.SyncConflictDetailsDto
import app.mosaic.tasks.core.wire.WireJson
import java.util.UUID

/**
 * 本地优先写入：先把变更落到 Room（界面立即看到），再把同一条
 * “意图”放进 outbox。发送由 [app.mosaic.tasks.core.sync.OutboxPusher] 负责。
 *
 * 队列规则：
 * - 同一任务同时只有一条 pending 命令：再次修改直接替换它（最新状态优先）；
 * - 任务已有 conflict 时不再合并，新编辑追加在队尾，等用户处理冲突；
 * - 正在发送中的命令不合并，避免改动请求体。
 */
class TaskWriter(
    private val database: MosaicDatabase,
    private val deviceId: String,
    private val clock: () -> Long = System::currentTimeMillis,
    private val newOperationId: () -> String = TaskCommands::newOperationId,
) {
    suspend fun create(title: String, notes: String): String? {
        val cleanTitle = title.trim()
        if (cleanTitle.isEmpty()) return null
        val id = UUID.randomUUID().toString().lowercase()
        val nowIso = IsoTime.formatUtcSeconds(clock())
        val base = TaskEntity(
            key = id,
            title = cleanTitle,
            notes = notes.trim(),
            isCompleted = false,
            archivedAtUtc = null,
            restoredAtUtc = null,
            completedAtUtc = null,
            createdAtUtc = nowIso,
            updatedAtUtc = nowIso,
            revision = 1,
            serverRevision = 0,
            attachmentCount = 0,
            payloadJson = "{}",
            deleted = false,
            lastSyncedAtEpochMs = clock(),
        )
        val entity = base.copy(payloadJson = TaskCommands.payloadJson(base))
        database.withTransaction {
            database.taskDao().upsert(entity)
            enqueue(entity, deleted = false, baseServerRevision = 0)
        }
        return id
    }

    suspend fun apply(taskKey: String, action: TaskAction): Boolean = database.withTransaction {
        val current = database.taskDao().findTask(taskKey) ?: return@withTransaction false
        val updated = TaskMutations.apply(current, action, IsoTime.formatUtcSeconds(clock()))
            ?: return@withTransaction false
        val entity = updated.copy(payloadJson = TaskCommands.payloadJson(updated))
        database.taskDao().upsert(entity)
        enqueue(entity, deleted = entity.deleted, baseServerRevision = current.serverRevision)
        true
    }

    suspend fun edit(taskKey: String, title: String, notes: String): Boolean =
        apply(taskKey, TaskAction.Edit(title, notes))

    suspend fun setCompleted(taskKey: String, completed: Boolean): Boolean =
        apply(taskKey, TaskAction.SetCompleted(completed))

    suspend fun setArchived(taskKey: String, archived: Boolean): Boolean =
        apply(taskKey, TaskAction.SetArchived(archived))

    suspend fun delete(taskKey: String): Boolean = apply(taskKey, TaskAction.Delete)

    /**
     * 409 冲突处理。`useServer=true` 用服务端当前版本覆盖本地并清空该任务队列；
     * `false` 保留本地意图，以服务端当前 revision 为基线重建一条新命令。
     */
    suspend fun resolveConflict(operationId: String, useServer: Boolean): Boolean =
        database.withTransaction {
            val op = database.outboxDao().findByOperationId(operationId) ?: return@withTransaction false
            val details = op.conflictJson
                ?.let { runCatching { WireJson.json.decodeFromString<SyncConflictDetailsDto>(it) }.getOrNull() }
                ?: return@withTransaction false
            val current = details.current
            val decision = ConflictPlanner.decide(useServer, current)
            if (decision is ConflictDecision.ApplyServer) {
                if (current == null || current.deleted || current.payload == null) {
                    database.taskDao().deleteByKey(op.taskKey)
                    database.attachmentDao().deleteForTask(op.taskKey)
                } else {
                    val payloadJson = current.payload.toString()
                    val dto = TaskMapper.decode(current.payload) ?: return@withTransaction false
                    val entity = TaskMapper.toEntity(
                        payload = dto,
                        itemKey = current.key.ifBlank { op.taskKey },
                        serverRevision = current.serverRevision,
                        payloadJson = payloadJson,
                        syncedAtEpochMs = clock(),
                    ) ?: return@withTransaction false
                    database.taskDao().upsert(entity)
                    database.attachmentDao().deleteForTask(entity.key)
                    database.attachmentDao().upsertAll(TaskMapper.attachments(dto, entity.key))
                }
                database.outboxDao().deleteForTask(op.taskKey)
                return@withTransaction true
            }

            val base = (decision as ConflictDecision.RebuildLocal).baseServerRevision
            val local = database.taskDao().findTask(op.taskKey)
            database.outboxDao().deleteForTask(op.taskKey)
            if (local == null) return@withTransaction true

            val intent = if (op.deleted) {
                null
            } else {
                op.payloadJson
                    ?.let { runCatching { WireJson.json.parseToJsonElement(it) }.getOrNull() }
                    ?.let { TaskMapper.decode(it) }
                    ?.let { dto ->
                        TaskMapper.toEntity(
                            payload = dto,
                            itemKey = local.key,
                            serverRevision = base,
                            payloadJson = requireNotNull(op.payloadJson),
                            syncedAtEpochMs = clock(),
                        )
                    }
            } ?: local

            val rebuilt = TaskCommands.payloadJson(intent)
            database.taskDao().upsert(intent.copy(payloadJson = rebuilt, serverRevision = base))
            database.outboxDao().insert(
                OutboxEntity(
                    operationId = newOperationId(),
                    taskKey = intent.key,
                    payloadJson = rebuilt,
                    deleted = op.deleted,
                    baseServerRevision = base,
                    clientRevision = intent.revision,
                    nextAttemptAtEpochMs = clock(),
                    status = OutboxEntity.PENDING,
                    createdAtEpochMs = clock(),
                ),
            )
            true
        }

    private suspend fun enqueue(task: TaskEntity, deleted: Boolean, baseServerRevision: Long) {
        val ops = database.outboxDao().forTask(task.key)
        val conflict = ops.any { it.status == OutboxEntity.CONFLICT }
        val sending = ops.any { it.status == OutboxEntity.SENDING }
        val payload = if (deleted) null else TaskCommands.payloadJson(task)
        val now = clock()

        if (conflict || sending) {
            database.outboxDao().insert(
                OutboxEntity(
                    operationId = newOperationId(),
                    taskKey = task.key,
                    payloadJson = payload,
                    deleted = deleted,
                    baseServerRevision = baseServerRevision,
                    clientRevision = task.revision,
                    nextAttemptAtEpochMs = now,
                    status = OutboxEntity.PENDING,
                    createdAtEpochMs = now,
                ),
            )
            return
        }

        // 没有在途或冲突命令：整条任务队列压成一条最新意图。
        database.outboxDao().deleteForTask(task.key)
        database.outboxDao().insert(
            OutboxEntity(
                operationId = newOperationId(),
                taskKey = task.key,
                payloadJson = payload,
                deleted = deleted,
                baseServerRevision = baseServerRevision,
                clientRevision = task.revision,
                nextAttemptAtEpochMs = now,
                status = OutboxEntity.PENDING,
                createdAtEpochMs = now,
            ),
        )
    }
}
