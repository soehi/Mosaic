package app.mosaic.tasks

import android.content.Context
import androidx.room.Room
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import app.mosaic.tasks.core.data.RoomSyncStore
import app.mosaic.tasks.core.data.db.MosaicDatabase
import app.mosaic.tasks.core.data.db.OutboxEntity
import app.mosaic.tasks.core.wire.SnapshotDto
import app.mosaic.tasks.core.wire.SnapshotItemDto
import app.mosaic.tasks.core.wire.WireJson
import java.util.UUID
import kotlinx.coroutines.runBlocking
import org.junit.After
import org.junit.Assert.assertNotNull
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith

/**
 * 真实问题回归：重建快照时若该任务有本地待发送 outbox，附件行必须按最新 outbox payload
 * 重新投影，不能被服务端旧快照（无该附件）吞掉，否则下载/打开会“缺行”。
 */
@RunWith(AndroidJUnit4::class)
class SnapshotAttachmentProjectionInstrumentedTest {
    private val context: Context = InstrumentationRegistry.getInstrumentation().targetContext
    private lateinit var database: MosaicDatabase
    private val taskKey = UUID.randomUUID().toString()
    private val attachmentId = UUID.randomUUID().toString()

    @Before
    fun setUp() {
        database = Room.inMemoryDatabaseBuilder(context, MosaicDatabase::class.java)
            .allowMainThreadQueries()
            .build()
    }

    @After
    fun tearDown() = database.close()

    private fun payload(attachment: Boolean): String {
        val refs = if (attachment) {
            """[{"id":"$attachmentId","taskId":"$taskKey","fileName":"a.txt","sizeBytes":7,"sha256":"${"a".repeat(64)}","addedAtUtc":"2026-12-02T00:00:00Z"}]"""
        } else {
            "[]"
        }
        return """{"id":"$taskKey","title":"t","notes":"","isCompleted":false,"createdAtUtc":"2026-01-01T00:00:00Z","updatedAtUtc":"2026-01-01T00:00:00Z","revision":2,"completedAtUtc":null,"archivedAtUtc":null,"restoredAtUtc":null,"attachments":$refs}"""
    }

    @Test
    fun rebuildSnapshotKeepsLocalPendingAttachmentRows() = runBlocking {
        // 本地待发送命令：payload 已含新附件引用（PUT 已成功、尚未推送）。
        database.outboxDao().insert(
            OutboxEntity(
                operationId = "op-local",
                taskKey = taskKey,
                payloadJson = payload(attachment = true),
                deleted = false,
                baseServerRevision = 0,
                clientRevision = 2,
                attempts = 0,
                status = OutboxEntity.PENDING,
                createdAtEpochMs = 0,
            ),
        )

        // 服务端快照仍是旧版本（无附件）。
        val snapshot = SnapshotDto(
            protocol = 2,
            epoch = "0".repeat(32),
            snapshotId = "0".repeat(32),
            cursor = "5",
            items = listOf(
                SnapshotItemDto(
                    kind = RoomSyncStore.TASK_KIND,
                    key = taskKey,
                    serverRevision = 3,
                    revision = 3,
                    payload = WireJson.json.parseToJsonElement(payload(attachment = false)),
                ),
            ),
        )

        RoomSyncStore(database).replaceFromSnapshot("http://127.0.0.1:9999", snapshot, null, null)

        // 断言：快照重建后本地待发送附件行仍在（否则修复前为 null）。
        assertNotNull(database.attachmentDao().findById(attachmentId))
    }
}
