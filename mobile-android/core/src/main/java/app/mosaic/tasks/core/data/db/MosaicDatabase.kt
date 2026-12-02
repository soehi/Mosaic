package app.mosaic.tasks.core.data.db

import android.content.Context
import androidx.room.Database
import androidx.room.Room
import androidx.room.RoomDatabase
import androidx.room.migration.Migration
import androidx.sqlite.db.SupportSQLiteDatabase
import app.mosaic.tasks.core.auth.SessionAccount
import java.security.MessageDigest

@Database(
    entities = [TaskEntity::class, AttachmentEntity::class, SyncStateEntity::class, OutboxEntity::class],
    version = 2,
    exportSchema = true,
)
abstract class MosaicDatabase : RoomDatabase() {
    abstract fun taskDao(): TaskDao
    abstract fun attachmentDao(): AttachmentDao
    abstract fun syncStateDao(): SyncStateDao
    abstract fun outboxDao(): OutboxDao

    companion object {
        /**
         * v1 → v2：只新增离线写入队列表。已有任务缓存、账号库与同步游标原样保留，
         * 升级后不会因为 M2 丢掉 M1 的首屏数据。
         */
        private val MIGRATION_1_2 = object : Migration(1, 2) {
            override fun migrate(db: SupportSQLiteDatabase) {
                db.execSQL(
                    """
                    CREATE TABLE IF NOT EXISTS `outbox` (
                        `id` INTEGER PRIMARY KEY AUTOINCREMENT NOT NULL,
                        `operationId` TEXT NOT NULL,
                        `taskKey` TEXT NOT NULL,
                        `payloadJson` TEXT,
                        `deleted` INTEGER NOT NULL,
                        `baseServerRevision` INTEGER NOT NULL,
                        `clientRevision` INTEGER NOT NULL,
                        `attempts` INTEGER NOT NULL,
                        `nextAttemptAtEpochMs` INTEGER NOT NULL,
                        `status` TEXT NOT NULL,
                        `conflictJson` TEXT,
                        `lastErrorCode` TEXT,
                        `createdAtEpochMs` INTEGER NOT NULL
                    )
                    """.trimIndent(),
                )
            }
        }

        fun build(context: Context, account: SessionAccount): MosaicDatabase {
            // 文件名只含账号索引摘要，库内结构按当前 schema 版本迁移。
            val key = "${account.serverUrl}\u0000${account.userId}"
            val digest = MessageDigest.getInstance("SHA-256").digest(key.toByteArray(Charsets.UTF_8))
            val name = "mosaic-tasks-${digest.joinToString("") { "%02x".format(it) }}.db"
            return Room.databaseBuilder(context, MosaicDatabase::class.java, name)
                .addMigrations(MIGRATION_1_2)
                .fallbackToDestructiveMigration(dropAllTables = true)
                .build()
        }
    }
}
