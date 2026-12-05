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

    @Upsert
    suspend fun upsert(task: TaskEntity)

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

    @Query("SELECT * FROM attachments WHERE id = :id LIMIT 1")
    suspend fun findById(id: String): AttachmentEntity?

    @Query("DELETE FROM attachments WHERE taskKey = :taskKey")
    suspend fun deleteForTask(taskKey: String)

    @Query("DELETE FROM attachments")
    suspend fun clear()
}

@Dao
interface OutboxDao {
    @Query("SELECT * FROM outbox ORDER BY id ASC")
    fun observeAll(): Flow<List<OutboxEntity>>

    @Query("SELECT * FROM outbox WHERE status = 'conflict' ORDER BY id ASC")
    fun observeConflicts(): Flow<List<OutboxEntity>>

    @Query("SELECT COUNT(*) FROM outbox")
    fun observeCount(): Flow<Int>

    // 同任务的旧命令未完成时，新命令不能绕过它；其他任务仍可在退避或冲突期间同步。
    @Query(
        """
        SELECT candidate.* FROM outbox AS candidate
        WHERE candidate.status = 'pending' AND candidate.nextAttemptAtEpochMs <= :now
          AND NOT EXISTS (
              SELECT 1 FROM outbox AS older
              WHERE older.taskKey = candidate.taskKey AND older.id < candidate.id
                AND older.status IN ('pending', 'sending', 'conflict')
          )
        ORDER BY candidate.id ASC LIMIT 1
        """
    )
    suspend fun next(now: Long): OutboxEntity?

    @Query("SELECT * FROM outbox ORDER BY id ASC")
    suspend fun all(): List<OutboxEntity>

    @Query("SELECT * FROM outbox WHERE taskKey = :taskKey ORDER BY id ASC")
    suspend fun forTask(taskKey: String): List<OutboxEntity>

    @Query("SELECT * FROM outbox WHERE operationId = :operationId LIMIT 1")
    suspend fun findByOperationId(operationId: String): OutboxEntity?

    @Query("SELECT COUNT(*) FROM outbox")
    suspend fun count(): Int

    @Insert
    suspend fun insert(op: OutboxEntity): Long

    @Query("UPDATE outbox SET status = 'sending' WHERE operationId = :operationId")
    suspend fun markSending(operationId: String)

    @Query(
        "UPDATE outbox SET attempts = :attempts, nextAttemptAtEpochMs = :next, status = 'pending', lastErrorCode = :code WHERE operationId = :operationId"
    )
    suspend fun retryLater(operationId: String, attempts: Int, next: Long, code: String?)

    @Query(
        "UPDATE outbox SET status = 'conflict', conflictJson = :conflictJson, lastErrorCode = :code WHERE operationId = :operationId"
    )
    suspend fun markConflict(operationId: String, conflictJson: String, code: String)

    @Query("UPDATE outbox SET status = 'failed', lastErrorCode = :code WHERE operationId = :operationId")
    suspend fun markFailed(operationId: String, code: String)

    // 只重排仍会发送的命令；failed（不可重试的 4xx）和 conflict（等用户选择）不能被回执复活。
    @Query(
        "UPDATE outbox SET baseServerRevision = :revision, attempts = 0, nextAttemptAtEpochMs = 0, status = 'pending', lastErrorCode = NULL WHERE taskKey = :taskKey AND status IN ('pending', 'sending')"
    )
    suspend fun rebaseTask(taskKey: String, revision: Long)

    @Query(
        "UPDATE outbox SET operationId = :operationId, baseServerRevision = :base, attempts = 0, nextAttemptAtEpochMs = :now, status = 'pending', conflictJson = NULL, lastErrorCode = NULL WHERE id = :id"
    )
    suspend fun rebaseOne(id: Long, operationId: String, base: Long, now: Long)

    @Query("DELETE FROM outbox WHERE id = :id")
    suspend fun deleteById(id: Long)

    @Query("DELETE FROM outbox WHERE taskKey = :taskKey")
    suspend fun deleteForTask(taskKey: String)

    @Query("DELETE FROM outbox")
    suspend fun clear()

    @Query("UPDATE outbox SET status = 'pending', attempts = MAX(attempts, 1), nextAttemptAtEpochMs = 0 WHERE status = 'sending'")
    suspend fun resetSending()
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
