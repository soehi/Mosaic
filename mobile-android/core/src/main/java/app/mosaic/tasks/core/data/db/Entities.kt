package app.mosaic.tasks.core.data.db

import androidx.room.Entity
import androidx.room.PrimaryKey

/**
 * 本地任务缓存。字段语义与服务端 v2 任务 payload 一一对应：
 * `id/title/notes/isCompleted/createdAtUtc/updatedAtUtc/revision/
 * completedAtUtc/archivedAtUtc/restoredAtUtc/attachments`。
 *
 * `payloadJson` 保留服务端原始 payload，供 M2/M3 写回与字段扩展使用；
 * 展示列只是它的投影，不能作为写回来源。
 */
@Entity(tableName = "tasks")
data class TaskEntity(
    @PrimaryKey val key: String,
    val title: String,
    val notes: String,
    val isCompleted: Boolean,
    val archivedAtUtc: String?,
    val restoredAtUtc: String?,
    val completedAtUtc: String?,
    val createdAtUtc: String,
    val updatedAtUtc: String,
    val revision: Long,
    val serverRevision: Long,
    val attachmentCount: Int,
    val payloadJson: String,
    val deleted: Boolean,
    val lastSyncedAtEpochMs: Long,
)

@Entity(tableName = "attachments", primaryKeys = ["id"])
data class AttachmentEntity(
    val id: String,
    val taskKey: String?,
    val fileName: String,
    val sizeBytes: Long,
    val sha256: String,
    val addedAtUtc: String,
    val serverRevision: Long,
    val deleted: Boolean,
)

/**
 * 离线写入队列。每条记录就是一条完整的 v2 写命令意图；
 * `operationId` 在入队时生成，重试沿用同一值，服务端按它做幂等回执。
 *
 * `status`：`pending`（等待发送）/ `sending`（正在发送，崩溃后恢复为 pending）/
 * `conflict`（服务端 409，等待用户选择）/ `failed`（不可重试的 4xx）。
 */
@Entity(tableName = "outbox")
data class OutboxEntity(
    @PrimaryKey(autoGenerate = true) val id: Long = 0,
    val operationId: String,
    val taskKey: String,
    val payloadJson: String?,
    val deleted: Boolean,
    val baseServerRevision: Long,
    val clientRevision: Long,
    val attempts: Int = 0,
    val nextAttemptAtEpochMs: Long = 0,
    val status: String = PENDING,
    val conflictJson: String? = null,
    val lastErrorCode: String? = null,
    val createdAtEpochMs: Long = 0,
) {
    companion object {
        const val PENDING = "pending"
        const val SENDING = "sending"
        const val CONFLICT = "conflict"
        const val FAILED = "failed"
    }
}

/** 单行同步状态。origin 用于检测服务器切换后必须重建基线。 */
@Entity(tableName = "sync_state")
data class SyncStateEntity(
    @PrimaryKey val id: Int = 1,
    val origin: String,
    val epoch: String?,
    val cursor: String?,
    val snapshotId: String?,
    val migrationState: String?,
    val migrationStateDetail: String?,
    val bootstrapped: Boolean,
    val lastSyncedAtEpochMs: Long?,
    val lastErrorCode: String?,
)
