package app.mosaic.tasks.core.data.db

import android.content.Context
import androidx.room.Database
import androidx.room.Room
import androidx.room.RoomDatabase
import app.mosaic.tasks.core.auth.SessionAccount
import java.security.MessageDigest

@Database(
    entities = [TaskEntity::class, AttachmentEntity::class, SyncStateEntity::class],
    version = 1,
    exportSchema = true,
)
abstract class MosaicDatabase : RoomDatabase() {
    abstract fun taskDao(): TaskDao
    abstract fun attachmentDao(): AttachmentDao
    abstract fun syncStateDao(): SyncStateDao

    companion object {
        fun build(context: Context, account: SessionAccount): MosaicDatabase {
            // 文件名只含账号索引摘要，库内结构与 v1 相同。
            val key = "${account.serverUrl}\u0000${account.userId}"
            val digest = MessageDigest.getInstance("SHA-256").digest(key.toByteArray(Charsets.UTF_8))
            val name = "mosaic-tasks-${digest.joinToString("") { "%02x".format(it) }}.db"
            return Room.databaseBuilder(context, MosaicDatabase::class.java, name)
                .fallbackToDestructiveMigration(dropAllTables = true)
                .build()
        }
    }
}
