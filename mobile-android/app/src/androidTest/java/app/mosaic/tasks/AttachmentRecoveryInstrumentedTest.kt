package app.mosaic.tasks

import android.content.Context
import android.net.Uri
import androidx.room.Room
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import app.mosaic.tasks.core.auth.SessionAccount
import app.mosaic.tasks.core.data.AttachmentService
import app.mosaic.tasks.core.data.AttachmentTransport
import app.mosaic.tasks.core.data.TaskWriter
import app.mosaic.tasks.core.data.db.MosaicDatabase
import app.mosaic.tasks.core.data.db.TaskEntity
import app.mosaic.tasks.core.sync.TaskCommands
import app.mosaic.tasks.core.wire.AttachmentDto
import app.mosaic.tasks.core.wire.AttachmentManifestDto
import java.io.File
import java.io.IOException
import java.util.UUID
import kotlinx.coroutines.runBlocking
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith

/**
 * “服务端已收下文件、引用未落库”的恢复回归：上传响应丢失后本地没有附件行，
 * 下次同步的 [AttachmentService.recoverPending] 必须按服务端清单补写引用（只补一次）。
 */
@RunWith(AndroidJUnit4::class)
class AttachmentRecoveryInstrumentedTest {
    private val context: Context = InstrumentationRegistry.getInstrumentation().targetContext
    private lateinit var database: MosaicDatabase
    private lateinit var writer: TaskWriter
    private val account = SessionAccount(serverUrl = "http://127.0.0.1:9999", userId = UUID.randomUUID().toString())
    private val taskKey = UUID.randomUUID().toString()

    @Before
    fun setUp() {
        database = Room.inMemoryDatabaseBuilder(context, MosaicDatabase::class.java)
            .allowMainThreadQueries()
            .build()
        writer = TaskWriter(database, deviceId = "test-device", clock = { 1_700_000_000_000L })
        runBlocking {
            val payload =
                """{"id":"$taskKey","title":"t","notes":"","isCompleted":false,"createdAtUtc":"2026-01-01T00:00:00Z","updatedAtUtc":"2026-01-01T00:00:00Z","revision":1,"completedAtUtc":null,"archivedAtUtc":null,"restoredAtUtc":null,"attachments":[]}"""
            database.taskDao().upsertAll(
                listOf(
                    TaskEntity(
                        key = taskKey,
                        title = "t",
                        notes = "",
                        isCompleted = false,
                        archivedAtUtc = null,
                        restoredAtUtc = null,
                        completedAtUtc = null,
                        createdAtUtc = "2026-01-01T00:00:00Z",
                        updatedAtUtc = "2026-01-01T00:00:00Z",
                        revision = 1,
                        serverRevision = 0,
                        attachmentCount = 0,
                        payloadJson = payload,
                        deleted = false,
                        lastSyncedAtEpochMs = 0,
                    ),
                ),
            )
        }
    }

    @After
    fun tearDown() = database.close()

    @Test
    fun lostUploadResponseIsRecoveredFromDashedManifestIdOnce() = runBlocking {
        val bytes = "recovery-fixture".toByteArray()
        val transport = object : AttachmentTransport {
            var manifest = AttachmentManifestDto(
                items = emptyList(),
                usageBytes = 0,
                quotaBytes = 100L * 1024 * 1024,
                maxBytes = 10L * 1024 * 1024,
            )

            override suspend fun manifest(): AttachmentManifestDto = manifest

            override suspend fun upload(id: String, taskId: String, fileName: String, sha256: String, file: File): AttachmentDto {
                // 服务端将上传的 N 格式 ID 存为 D 格式，但上传响应在途丢失。
                assertEquals(32, id.length)
                val storedId = "${id.take(8)}-${id.substring(8, 12)}-${id.substring(12, 16)}-${id.substring(16, 20)}-${id.substring(20)}"
                manifest = AttachmentManifestDto(
                    items = listOf(
                        AttachmentDto(
                            id = storedId,
                            taskId = taskId,
                            fileName = fileName,
                            sizeBytes = bytes.size.toLong(),
                            sha256 = sha256,
                            createdAt = "2026-12-02T00:00:00Z",
                        ),
                    ),
                    usageBytes = bytes.size.toLong(),
                    quotaBytes = 100L * 1024 * 1024,
                    maxBytes = 10L * 1024 * 1024,
                )
                throw IOException("response lost")
            }

            override suspend fun download(id: String, target: File) = throw UnsupportedOperationException()
        }
        val source = File(context.cacheDir, "src-${UUID.randomUUID()}.bin").apply { writeBytes(bytes) }
        val service = AttachmentService(
            context = context,
            database = database,
            writer = writer,
            transport = transport,
            account = account,
        )
        val failed = runCatching { service.add(taskKey, Uri.fromFile(source)) }
        assertTrue(failed.exceptionOrNull() is IOException)
        assertTrue(TaskCommands.attachmentRefs(TaskCommands.payloadJson(database.taskDao().findTask(taskKey)!!)).isEmpty())

        service.recoverPending()

        val id = transport.manifest.items.single().id
        assertNotNull(database.attachmentDao().findById(id))
        val refs = TaskCommands.attachmentRefs(TaskCommands.payloadJson(database.taskDao().findTask(taskKey)!!))
        assertEquals(listOf(id), refs.map { it["id"].toString().trim('"') })

        // 第二次恢复不重复追加引用，也不产生第二条命令以外的影响。
        val revision = database.taskDao().findTask(taskKey)!!.revision
        service.recoverPending()
        assertEquals(revision, database.taskDao().findTask(taskKey)!!.revision)
        assertEquals(1, TaskCommands.attachmentRefs(TaskCommands.payloadJson(database.taskDao().findTask(taskKey)!!)).size)
    }
}
