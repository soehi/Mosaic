package app.mosaic.tasks.core.data.db

import androidx.room.Dao
import androidx.room.Insert
import androidx.room.OnConflictStrategy
import androidx.room.Query
import androidx.room.Upsert
import kotlinx.coroutines.flow.Flow

@Dao
interface TaskDao {
    @Query(
        """
        SELECT * FROM tasks
        WHERE deleted = 0 AND archivedAtUtc IS NULL AND isCompleted = 0
          AND (title LIKE :pattern ESCAPE '\' OR notes LIKE :pattern ESCAPE '\')
        ORDER BY updatedAtUtc DESC
        """
    )
    fun observePending(pattern: String): Flow<List<TaskEntity>>

    @Query(
        """
        SELECT * FROM tasks
        WHERE deleted = 0 AND archivedAtUtc IS NULL AND isCompleted = 1
          AND (title LIKE :pattern ESCAPE '\' OR notes LIKE :pattern ESCAPE '\')
        ORDER BY completedAtUtc DESC, updatedAtUtc DESC
        """
    )
    fun observeCompleted(pattern: String): Flow<List<TaskEntity>>

    @Query(
        """
        SELECT * FROM tasks
        WHERE deleted = 0 AND archivedAtUtc IS NOT NULL
          AND (title LIKE :pattern ESCAPE '\' OR notes LIKE :pattern ESCAPE '\')
        ORDER BY archivedAtUtc DESC
        """
    )
    fun observeArchived(pattern: String): Flow<List<TaskEntity>>

    @Query("SELECT * FROM tasks WHERE key = :key LIMIT 1")
    fun observeTask(key: String): Flow<TaskEntity?>

    @Query("SELECT * FROM tasks WHERE key = :key LIMIT 1")
    suspend fun findTask(key: String): TaskEntity?

    @Query("SELECT COUNT(*) FROM tasks WHERE deleted = 0")
    suspend fun countVisible(): Int

    @Query(
        """
        SELECT * FROM tasks
        WHERE deleted = 0 AND archivedAtUtc IS NULL AND isCompleted = 0
        ORDER BY updatedAtUtc DESC
        LIMIT :limit
        """
    )
    suspend fun pending(limit: Int): List<TaskEntity>

    @Query("SELECT COUNT(*) FROM tasks WHERE deleted = 0 AND archivedAtUtc IS NULL AND isCompleted = 0")
    suspend fun countPending(): Int

    @Upsert
    suspend fun upsertAll(tasks: List<TaskEntity>)

    @Query("DELETE FROM tasks WHERE key = :key")
    suspend fun deleteByKey(key: String)

    @Query("DELETE FROM tasks")
    suspend fun clear()
}

@Dao
interface AttachmentDao {
    @Query(
        """
        SELECT * FROM attachments
        WHERE deleted = 0 AND taskKey = :taskKey
        ORDER BY addedAtUtc ASC
        """
    )
    fun observeForTask(taskKey: String): Flow<List<AttachmentEntity>>

    @Upsert
    suspend fun upsertAll(attachments: List<AttachmentEntity>)

    @Query("DELETE FROM attachments WHERE taskKey = :taskKey")
    suspend fun deleteForTask(taskKey: String)

    @Query("DELETE FROM attachments")
    suspend fun clear()
}

@Dao
interface SyncStateDao {
    @Query("SELECT * FROM sync_state WHERE id = 1 LIMIT 1")
    fun observe(): Flow<SyncStateEntity?>

    @Query("SELECT * FROM sync_state WHERE id = 1 LIMIT 1")
    suspend fun get(): SyncStateEntity?

    @Insert(onConflict = OnConflictStrategy.REPLACE)
    suspend fun put(state: SyncStateEntity)

    @Query("DELETE FROM sync_state")
    suspend fun clear()
}
