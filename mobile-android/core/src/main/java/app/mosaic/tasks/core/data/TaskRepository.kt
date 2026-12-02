package app.mosaic.tasks.core.data

import app.mosaic.tasks.core.data.db.AttachmentEntity
import app.mosaic.tasks.core.data.db.MosaicDatabase
import app.mosaic.tasks.core.data.db.OutboxEntity
import app.mosaic.tasks.core.data.db.SyncStateEntity
import app.mosaic.tasks.core.data.db.TaskEntity
import app.mosaic.tasks.core.model.TaskScope
import androidx.room.withTransaction
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.map

class TaskRepository(private val database: MosaicDatabase) {
    fun observeTasks(scope: TaskScope, query: String): Flow<List<TaskEntity>> {
        val pattern = likePattern(query)
        return when (scope) {
            TaskScope.PENDING -> database.taskDao().observePending(pattern)
            TaskScope.COMPLETED -> database.taskDao().observeCompleted(pattern)
            TaskScope.ARCHIVED -> database.taskDao().observeArchived(pattern)
        }
    }

    fun observeTask(key: String): Flow<TaskEntity?> = database.taskDao().observeTask(key)

    fun observeAttachments(taskKey: String): Flow<List<AttachmentEntity>> =
        database.attachmentDao().observeForTask(taskKey)

    fun observeSyncState(): Flow<SyncStateEntity?> = database.syncStateDao().observe()

    suspend fun findTask(key: String): TaskEntity? = database.taskDao().findTask(key)

    suspend fun countVisible(): Int = database.taskDao().countVisible()

    /** 桌面小组件的一次性快照读取，按更新时间倒序。 */
    suspend fun pending(limit: Int): List<TaskEntity> = database.taskDao().pending(limit)

    suspend fun countPending(): Int = database.taskDao().countPending()

    suspend fun task(key: String): TaskEntity? = database.taskDao().findTask(key)

    /** 待发送的离线修改数量；界面状态条与设置页使用。 */
    fun observeOutboxCount(): Flow<Int> = database.outboxDao().observeCount()

    fun observeOutbox(): Flow<List<OutboxEntity>> = database.outboxDao().observeAll()

    fun observeConflict(): Flow<OutboxEntity?> =
        database.outboxDao().observeConflicts().map { it.firstOrNull() }

    /** 清空本地缓存（任务、附件元数据、同步游标、outbox），不触碰令牌。 */
    suspend fun clearCache() = database.withTransaction {
        database.taskDao().clear()
        database.attachmentDao().clear()
        database.syncStateDao().clear()
        database.outboxDao().clear()
    }

    companion object {
        /** SQLite LIKE 转义：用户输入的 `%`、`_`、`\` 作为字面量。 */
        fun likePattern(raw: String): String {
            val escaped = raw.trim()
                .replace("\\", "\\\\")
                .replace("%", "\\%")
                .replace("_", "\\_")
            return "%$escaped%"
        }
    }
}
