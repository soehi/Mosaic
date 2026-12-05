package app.mosaic.tasks.core.data

import androidx.room.withTransaction
import app.mosaic.tasks.core.data.db.AttachmentEntity
import app.mosaic.tasks.core.data.db.MosaicDatabase
import app.mosaic.tasks.core.data.db.OutboxEntity
import app.mosaic.tasks.core.data.db.SyncStateEntity
import app.mosaic.tasks.core.data.db.TaskEntity
import app.mosaic.tasks.core.data.TaskMapper.toEntity
import app.mosaic.tasks.core.sync.ApplyResult
import app.mosaic.tasks.core.sync.LocalSyncState
import app.mosaic.tasks.core.sync.ReconcileApplyResult
import app.mosaic.tasks.core.sync.SyncStore
import app.mosaic.tasks.core.sync.TaskCommands
import app.mosaic.tasks.core.util.CursorTools
import app.mosaic.tasks.core.wire.SnapshotDto
import app.mosaic.tasks.core.wire.SyncChangeDto
import app.mosaic.tasks.core.wire.WireJson

/**
 * v2 同步的 Room 落盘端口。
 *
 * 不变量：
 * - 快照是自包含基线：先清空任务/附件再整体写入，游标以快照 `cursor` 为准；
 * - 有离线写入（outbox）的任务不会被快照或分页覆盖，快照后重新叠加本地意图并把
 *   outbox 重排到新基线，断网期间的新建/编辑不会因为重建而丢失；
 * - 每个增量页在一个事务内“应用变更 + 推进游标”，异常时整页回滚；
 * - 删除任务级联删除附件元数据；
 * - 只处理 `kind=task`，`setting`/未知 kind 计入跳过而不失败。
 */
class RoomSyncStore(
    private val database: MosaicDatabase,
    private val clock: () -> Long = System::currentTimeMillis,
) : SyncStore {
    override suspend fun load(serverUrl: String): LocalSyncState? {
        val state = database.syncStateDao().get() ?: return null
        if (state.origin != serverUrl) return null
        return LocalSyncState(
            serverUrl = state.origin,
            epoch = state.epoch,
            cursor = state.cursor,
            snapshotId = state.snapshotId,
            bootstrapped = state.bootstrapped,
            lastSyncedAtEpochMs = state.lastSyncedAtEpochMs,
            lastErrorCode = state.lastErrorCode,
        )
    }

    override suspend fun replaceFromSnapshot(
        serverUrl: String,
        snapshot: SnapshotDto,
        migrationState: String?,
        migrationStateDetail: String?,
    ): ApplyResult = database.withTransaction {
        val now = clock()
        val tasks = LinkedHashMap<String, TaskEntity>()
        val attachments = LinkedHashMap<String, AttachmentEntity>()
        val snapshotRevisions = HashMap<String, Long>()
        var skipped = 0

        for (item in snapshot.items) {
            if (item.kind != TASK_KIND || item.deleted) continue
            val payloadJson = item.payload?.toString()
            val payload = item.payload?.let(TaskMapper::decode)
            if (payloadJson == null || payload == null) {
                skipped++
                continue
            }
            val task = TaskMapper.toEntity(
                payload = payload,
                itemKey = item.key,
                serverRevision = item.serverRevision,
                payloadJson = payloadJson,
                syncedAtEpochMs = now,
            )
            if (task == null) {
                skipped++
                continue
            }
            tasks[task.key] = task
            snapshotRevisions[task.key] = item.serverRevision

            val refs = if (item.attachments.isNotEmpty()) item.attachments else payload.attachments
            refs.filter { !it.deleted && it.id.isNotBlank() }.forEach { ref ->
                val entity = ref.toEntity(task.key)
                attachments[entity.id] = entity
            }
        }

        // 本地待发送意图覆盖快照：离线期间的修改不能因重建被服务端旧值吞掉。
        val pendingOps = database.outboxDao().all()
            .groupBy { it.taskKey }
            .mapValues { it.value.last() }
        for ((taskKey, op) in pendingOps) {
            val base = snapshotRevisions[taskKey] ?: 0L
            if (op.deleted) {
                tasks.remove(taskKey)
                attachments.entries.removeAll { it.value.taskKey == taskKey }
                continue
            }
            val payloadJson = op.payloadJson ?: continue
            val payload = runCatching { WireJson.json.parseToJsonElement(payloadJson) }
                .getOrNull()
                ?.let(TaskMapper::decode)
                ?: continue
            val local = TaskMapper.toEntity(
                payload = payload,
                itemKey = taskKey,
                serverRevision = base,
                payloadJson = payloadJson,
                syncedAtEpochMs = now,
            ) ?: continue
            tasks[local.key] = local
            snapshotRevisions[local.key] = base

            // 附件清单同样按“最新 outbox payload”重投影：本地新增的附件引用必须继续
            // 存在于附件表，否则重建快照后下载/打开会缺行，且界面附件区回到服务端旧值。
            attachments.entries.removeAll { it.value.taskKey == taskKey }
            TaskMapper.attachments(payload, taskKey)
                .filter { !it.deleted && it.id.isNotBlank() }
                .forEach { attachments[it.id] = it }
        }

        database.taskDao().clear()
        database.attachmentDao().clear()
        if (tasks.isNotEmpty()) database.taskDao().upsertAll(tasks.values.toList())
        if (attachments.isNotEmpty()) database.attachmentDao().upsertAll(attachments.values.toList())

        // 重排 outbox：每个任务只保留最后一条意图，换新 operationId（旧回执可能对应旧请求），
        // 基线指向刚写入的服务器 revision。
        for ((taskKey, op) in pendingOps) {
            // 待删意图在本地投影里已经被移除，不能用 tasks[taskKey] 判断服务端是否还有这条任务：
            // 快照里仍存在时必须保留删除命令，基线指向快照中的 revision，否则任务会在下次拉取时复活。
            val onServer = snapshotRevisions.containsKey(taskKey)
            val base = tasks[taskKey]?.serverRevision ?: if (onServer) snapshotRevisions.getValue(taskKey) else 0L
            database.outboxDao().forTask(taskKey)
                .filter { it.id != op.id }
                .forEach { database.outboxDao().deleteById(it.id) }
            if (op.deleted && !onServer) {
                database.outboxDao().deleteById(op.id)
                continue
            }
            database.outboxDao().rebaseOne(
                id = op.id,
                operationId = TaskCommands.newOperationId(),
                base = base,
                now = now,
            )
        }

        database.syncStateDao().put(
            SyncStateEntity(
                origin = serverUrl,
                epoch = snapshot.epoch,
                cursor = snapshot.cursor,
                snapshotId = snapshot.snapshotId,
                migrationState = migrationState,
                migrationStateDetail = migrationStateDetail,
                bootstrapped = true,
                lastSyncedAtEpochMs = now,
                lastErrorCode = null,
            ),
        )
        ApplyResult(applied = tasks.size, skipped = skipped)
    }

    override suspend fun applyPage(
        serverUrl: String,
        epoch: String,
        nextCursor: String,
        changes: List<SyncChangeDto>,
        migrationState: String?,
        migrationStateDetail: String?,
    ): ApplyResult = database.withTransaction {
        val now = clock()
        val (applied, skipped) = applyChanges(changes, now)

        val previous = database.syncStateDao().get()
        val previousCursor = previous?.takeIf { it.origin == serverUrl }?.cursor
        database.syncStateDao().put(
            SyncStateEntity(
                origin = serverUrl,
                epoch = epoch,
                cursor = CursorTools.max(previousCursor, nextCursor) ?: nextCursor,
                snapshotId = previous?.takeIf { it.origin == serverUrl }?.snapshotId,
                migrationState = migrationState,
                migrationStateDetail = migrationStateDetail,
                bootstrapped = true,
                lastSyncedAtEpochMs = now,
                lastErrorCode = null,
            ),
        )
        ApplyResult(applied = applied, skipped = skipped)
    }

    /**
     * 单项对账落盘。必须在事务内重新读取基线 epoch：调用方传入的是取数前读到的 epoch，
     * 读服务端当前项期间可能已被另一轮同步重建为新基线；此时写入会以旧 epoch 覆盖新基线。
     *
     * 不推进游标、不重写 epoch/migration 字段，只按与 [applyPage] 相同的规则处理这一项。
     */
    override suspend fun applyReconciledItem(
        serverUrl: String,
        epoch: String,
        change: SyncChangeDto,
        migrationState: String?,
        migrationStateDetail: String?,
    ): ReconcileApplyResult = database.withTransaction {
        val state = database.syncStateDao().get()?.takeIf { it.origin == serverUrl }
        val currentEpoch = state?.epoch?.takeIf { it.isNotBlank() }
        if (state == null || !state.bootstrapped || currentEpoch != epoch) {
            return@withTransaction ReconcileApplyResult.EpochMismatch(epoch, currentEpoch)
        }
        val (applied, skipped) = applyChanges(listOf(change), clock())
        ReconcileApplyResult.Applied(applied, skipped)
    }

    /**
     * 应用一批变更并返回 `(applied, skipped)`。调用方负责事务与同步基线写入。
     *
     * revision 单调性：对账项/分页项低于本地已存 `serverRevision` 时跳过，避免旧值覆盖
     * 较新的投影；本地存在 pending/sending/conflict 意图时同样跳过，交给 outbox 流程。
     */
    private suspend fun applyChanges(changes: List<SyncChangeDto>, now: Long): Pair<Int, Int> {
        var applied = 0
        var skipped = 0

        for (change in changes) {
            if (change.kind != TASK_KIND) continue
            val payloadJson = change.payload?.toString()
            val payload = change.payload?.let(TaskMapper::decode)

            if (change.deleted) {
                val key = change.key.takeIf { it.isNotBlank() }
                    ?: payload?.id?.takeIf { it.isNotBlank() }
                if (key == null) {
                    skipped++
                    continue
                }
                val local = database.taskDao().findTask(key)
                // 本地还有未发送的修改时保留乐观数据，交给 outbox 冲突流程处理。
                if (database.outboxDao().forTask(key).isNotEmpty()) {
                    skipped++
                    continue
                }
                // 墓碑 revision 比本地投影旧：丢弃这条过期删除，避免误删较新的本地快照。
                if (local != null && local.serverRevision > change.serverRevision) {
                    skipped++
                    continue
                }
                database.taskDao().deleteByKey(key)
                database.attachmentDao().deleteForTask(key)
                continue
            }

            if (payloadJson == null || payload == null) {
                skipped++
                continue
            }
            val task = TaskMapper.toEntity(
                payload = payload,
                itemKey = change.key,
                serverRevision = change.serverRevision,
                payloadJson = payloadJson,
                syncedAtEpochMs = now,
            )
            if (task == null) {
                skipped++
                continue
            }
            // 本地有未发送的修改：保留本地乐观状态，避免下拉同步把用户刚编辑的内容
            // 覆盖成服务端旧值。等 outbox 发送成功后再以回执为准。
            if (database.outboxDao().forTask(task.key).isNotEmpty()) {
                skipped++
                continue
            }
            // 低于本地已存 revision 的项不能覆盖较新的投影。
            val local = database.taskDao().findTask(task.key)
            if (local != null && local.serverRevision > change.serverRevision) {
                skipped++
                continue
            }

            database.taskDao().upsertAll(listOf(task))
            database.attachmentDao().deleteForTask(task.key)
            val refs = TaskMapper.attachments(payload, task.key).filter { !it.deleted }
            if (refs.isNotEmpty()) database.attachmentDao().upsertAll(refs)
            applied++
        }
        return applied to skipped
    }

    override suspend fun markSynced(serverUrl: String, atEpochMs: Long) = database.withTransaction {
        val current = database.syncStateDao().get()?.takeIf { it.origin == serverUrl } ?: return@withTransaction
        database.syncStateDao().put(
            current.copy(lastSyncedAtEpochMs = atEpochMs, lastErrorCode = null),
        )
    }

    override suspend fun recordError(serverUrl: String, code: String) = database.withTransaction {
        val current = database.syncStateDao().get()
        val updated = current?.takeIf { it.origin == serverUrl }?.copy(lastErrorCode = code)
            ?: SyncStateEntity(
                origin = serverUrl,
                epoch = null,
                cursor = null,
                snapshotId = null,
                migrationState = null,
                migrationStateDetail = null,
                bootstrapped = false,
                lastSyncedAtEpochMs = null,
                lastErrorCode = code,
            )
        database.syncStateDao().put(updated)
    }

    companion object {
        const val TASK_KIND = "task"
    }
}
