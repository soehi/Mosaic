package app.mosaic.tasks.core.data

import androidx.room.withTransaction
import app.mosaic.tasks.core.data.db.AttachmentEntity
import app.mosaic.tasks.core.data.db.MosaicDatabase
import app.mosaic.tasks.core.data.db.SyncStateEntity
import app.mosaic.tasks.core.data.db.TaskEntity
import app.mosaic.tasks.core.data.TaskMapper.toEntity
import app.mosaic.tasks.core.sync.ApplyResult
import app.mosaic.tasks.core.sync.LocalSyncState
import app.mosaic.tasks.core.sync.SyncStore
import app.mosaic.tasks.core.util.CursorTools
import app.mosaic.tasks.core.wire.SnapshotDto
import app.mosaic.tasks.core.wire.SyncChangeDto

/**
 * v2 同步的 Room 落盘端口。
 *
 * 不变量：
 * - 快照是自包含基线：先清空任务/附件再整体写入，游标以快照 `cursor` 为准；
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

            val refs = if (item.attachments.isNotEmpty()) item.attachments else payload.attachments
            refs.filter { !it.deleted && it.id.isNotBlank() }.forEach { ref ->
                val entity = ref.toEntity(task.key)
                attachments[entity.id] = entity
            }
        }

        database.taskDao().clear()
        database.attachmentDao().clear()
        if (tasks.isNotEmpty()) database.taskDao().upsertAll(tasks.values.toList())
        if (attachments.isNotEmpty()) database.attachmentDao().upsertAll(attachments.values.toList())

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
        var applied = 0
        var skipped = 0

        for (change in changes) {
            if (change.kind != TASK_KIND) continue
            val payloadJson = change.payload?.toString()
            val payload = change.payload?.let(TaskMapper::decode)

            if (change.deleted) {
                val key = change.key.takeIf { it.isNotBlank() }
                    ?: payload?.id?.takeIf { it.isNotBlank() }
                if (key != null) {
                    database.taskDao().deleteByKey(key)
                    database.attachmentDao().deleteForTask(key)
                }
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

            database.taskDao().upsertAll(listOf(task))
            database.attachmentDao().deleteForTask(task.key)
            val refs = TaskMapper.attachments(payload, task.key).filter { !it.deleted }
            if (refs.isNotEmpty()) database.attachmentDao().upsertAll(refs)
            applied++
        }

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
