package app.mosaic.tasks.core.data

import app.mosaic.tasks.core.data.db.AttachmentEntity
import app.mosaic.tasks.core.data.db.MosaicDatabase
import app.mosaic.tasks.core.data.db.OutboxEntity
import app.mosaic.tasks.core.data.db.SyncStateEntity
import app.mosaic.tasks.core.data.db.TaskEntity
import app.mosaic.tasks.core.model.TaskScope
import androidx.room.withTransaction
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.withContext

/**
 * 任务列表排序方式。默认按更新时间；选择持久化为键值偏好，
 * 存放在账户本地库的 `ui_preference` 表（与 AppPreferences 同为键值存储，
 * 因 AppPreferences.kt 不在本节点可写范围，改用数据层自带持久化，位置见交付说明）。
 */
enum class TaskSortOrder(val storage: String) {
    UPDATED("updated"),
    TITLE("title");

    companion object {
        fun from(value: String?): TaskSortOrder =
            entries.firstOrNull { it.storage == value } ?: UPDATED
    }
}

class TaskRepository(private val database: MosaicDatabase) {
    fun observeTasks(
        scope: TaskScope,
        query: String,
        sortOrder: TaskSortOrder = TaskSortOrder.UPDATED,
    ): Flow<List<TaskEntity>> {
        val pattern = likePattern(query)
        val source = when (scope) {
            TaskScope.PENDING -> database.taskDao().observePending(pattern)
            TaskScope.COMPLETED -> database.taskDao().observeCompleted(pattern)
            TaskScope.ARCHIVED -> database.taskDao().observeArchived(pattern)
        }
        // 排序只在投影层进行：SQL 结果投影后按选定方式重排，不回写任务，
        // 不影响 outbox 顺序、revision 或离线缓存。
        return source.map { tasks -> tasks.sortedWith(comparator(sortOrder)) }
    }

    private fun comparator(order: TaskSortOrder): Comparator<TaskEntity> = when (order) {
        // 按更新时间：updatedAtUtc 降序；同一时刻以 key 升序稳定。
        TaskSortOrder.UPDATED -> Comparator { a, b ->
            val byUpdated = b.updatedAtUtc.compareTo(a.updatedAtUtc)
            if (byUpdated != 0) byUpdated else a.key.compareTo(b.key)
        }
        // 按标题：String.compareTo(ignoreCase = true) 升序；同标题按更新时间降序，再按 key 升序稳定。
        TaskSortOrder.TITLE -> Comparator { a, b ->
            val byTitle = a.title.compareTo(b.title, ignoreCase = true)
            if (byTitle != 0) {
                byTitle
            } else {
                val byUpdated = b.updatedAtUtc.compareTo(a.updatedAtUtc)
                if (byUpdated != 0) byUpdated else a.key.compareTo(b.key)
            }
        }
    }

    /** 读取持久化的排序方式；无记录时默认按更新时间。 */
    suspend fun loadSortOrder(): TaskSortOrder = withContext(Dispatchers.IO) {
        val db = database.openHelper.writableDatabase
        ensurePreferenceTable(db)
        db.query(
            "SELECT prefValue FROM ui_preference WHERE prefKey = ?",
            arrayOf<Any?>(SORT_PREF_KEY),
        ).use { cursor ->
            if (cursor.moveToFirst()) TaskSortOrder.from(cursor.getString(0)) else TaskSortOrder.UPDATED
        }
    }

    /** 持久化排序方式（仅写偏好键值，不触碰任务、outbox 或同步游标）。 */
    suspend fun saveSortOrder(order: TaskSortOrder) = withContext(Dispatchers.IO) {
        val db = database.openHelper.writableDatabase
        ensurePreferenceTable(db)
        db.execSQL(
            "INSERT OR REPLACE INTO ui_preference (prefKey, prefValue) VALUES (?, ?)",
            arrayOf<Any?>(SORT_PREF_KEY, order.storage),
        )
    }

    private fun ensurePreferenceTable(db: androidx.sqlite.db.SupportSQLiteDatabase) {
        db.execSQL(
            "CREATE TABLE IF NOT EXISTS ui_preference (prefKey TEXT PRIMARY KEY NOT NULL, prefValue TEXT NOT NULL)"
        )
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

    /**
     * 清空当前账号库的本地数据：任务投影、附件元数据、同步游标/epoch（含 bootstrapped 基线）
     * 与 outbox（含冲突项）。数据库文件本身按账号隔离，调用方只清理目标账号的库；
     * 不触碰令牌与其他账号。清空同步状态后，下一次 [app.mosaic.tasks.core.sync.SyncRunner.run]
     * 会走快照引导重新拉取。
     */
    suspend fun clearLocalData() = database.withTransaction {
        database.taskDao().clear()
        database.attachmentDao().clear()
        database.syncStateDao().clear()
        database.outboxDao().clear()
    }

    /** 旧名保留：与 [clearLocalData] 等价。 */
    suspend fun clearCache() = clearLocalData()

    companion object {
        private const val SORT_PREF_KEY = "tasks_sort_order"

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
