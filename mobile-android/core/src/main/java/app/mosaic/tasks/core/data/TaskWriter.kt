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
import kotlinx.serialization.json.JsonObject

/**
 * 本地优先写入：先把变更落到 Room（界面立即看到），再把同一条
 * “意图”放进 outbox。发送由 [app.mosaic.tasks.core.sync.OutboxPusher] 负责。
 *
 * 队列规则：
 * - 同一任务没有在途命令时，再次修改直接替换 pending（最新状态优先）；
 * - 任务已有 conflict、sending 或已尝试发送（attempts>0，可能已被服务端受理）时不合并，
 *   新编辑追加在队尾，保留幂等键与先后顺序；
 * - 正在发送中的命令不合并，避免改动请求体。
 */
class TaskWriter(
    private val database: MosaicDatabase,
    private val deviceId: String,
    private val clock: () -> Long = System::currentTimeMillis,
    private val newOperationId: () -> String = TaskCommands::newOperationId,
    /**
     * 本机（离线）账户为 false：变更只落 Room，不产生 outbox 意图，
     * 因此不会触发推送或同步；服务端账户保持 true。
     */
    private val enqueueOutbox: Boolean = true,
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
     * 受控的附件清单变更入口：只改写 payload 的 `attachments` 数组，随后 bump
     * revision/updatedAtUtc，并复用 [apply] 的入队与冲突/发送中保护逻辑。
     *
     * [transform] 收到当前引用列表并返回新列表；结果与旧列表相同则不产生写命令。
     * [applyLocal] 在同一事务内执行额外落库（如写 attachments 表）。
     */
    suspend fun updateAttachments(
        taskKey: String,
        transform: (List<JsonObject>) -> List<JsonObject>,
        applyLocal: suspend (TaskEntity) -> Unit = {},
    ): Boolean = database.withTransaction {
        val current = database.taskDao().findTask(taskKey) ?: return@withTransaction false
        if (current.deleted) return@withTransaction false
        val oldRefs = TaskCommands.attachmentRefs(current.payloadJson)
        val newRefs = transform(oldRefs)
        if (newRefs == oldRefs) return@withTransaction false
        val nowIso = IsoTime.formatUtcSeconds(clock())
        val updated = current.copy(
            payloadJson = TaskCommands.withAttachments(current.payloadJson, newRefs),
            revision = current.revision + 1,
            updatedAtUtc = nowIso,
            attachmentCount = newRefs.size,
        )
        val entity = updated.copy(payloadJson = TaskCommands.payloadJson(updated))
        database.taskDao().upsert(entity)
        applyLocal(entity)
        enqueue(entity, deleted = entity.deleted, baseServerRevision = current.serverRevision)
        true
    }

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
            // 冲突后用户可能继续编辑，队列里最新一条才是当前意图；用冲突命令本身会把新编辑覆盖回旧值。
            val latest = database.outboxDao().forTask(op.taskKey).lastOrNull() ?: op
            val intent = if (latest.deleted) null else {
                latest.payloadJson
                    ?.let { runCatching { WireJson.json.parseToJsonElement(it) }.getOrNull() }
                    ?.let(TaskMapper::decode)
                    ?.let { dto ->
                        TaskMapper.toEntity(
                            payload = dto,
                            itemKey = op.taskKey,
                            serverRevision = base,
                            payloadJson = requireNotNull(latest.payloadJson),
                            syncedAtEpochMs = clock(),
                        )
                    }
                    ?: local
                    ?: return@withTransaction false
            }
            database.outboxDao().deleteForTask(op.taskKey)
            val rebuilt = intent?.let(TaskCommands::payloadJson)
            if (intent == null) {
                local?.let { database.taskDao().upsert(it.copy(deleted = true, serverRevision = base)) }
            } else {
                database.taskDao().upsert(intent.copy(payloadJson = requireNotNull(rebuilt), serverRevision = base))
            }
            database.outboxDao().insert(
                OutboxEntity(
                    operationId = newOperationId(),
                    taskKey = op.taskKey,
                    payloadJson = rebuilt,
                    deleted = latest.deleted,
                    baseServerRevision = base,
                    clientRevision = intent?.revision ?: latest.clientRevision,
                    nextAttemptAtEpochMs = clock(),
                    status = OutboxEntity.PENDING,
                    createdAtEpochMs = clock(),
                ),
            )
            true
        }

    private suspend fun enqueue(task: TaskEntity, deleted: Boolean, baseServerRevision: Long) {
        if (!enqueueOutbox) return
        val ops = database.outboxDao().forTask(task.key)
        val conflict = ops.any { it.status == OutboxEntity.CONFLICT }
        // 已尝试过的 pending 可能已被服务端受理但回执丢失；不能删掉后换新 operationId，
        // 否则会以旧 revision 重写并触发 409，或让服务端多写一条。
        val attempted = ops.any { it.status == OutboxEntity.PENDING && it.attempts > 0 }
        val sending = ops.any { it.status == OutboxEntity.SENDING }
        val payload = if (deleted) null else TaskCommands.payloadJson(task)
        val now = clock()

        if (conflict || sending || attempted) {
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
