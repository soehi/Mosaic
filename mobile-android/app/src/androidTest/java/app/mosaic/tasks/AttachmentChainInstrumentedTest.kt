package app.mosaic.tasks

import android.content.Context
import android.net.Uri
import androidx.room.Room
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import app.mosaic.tasks.core.auth.SessionAccount
import app.mosaic.tasks.core.data.AttachmentException
import app.mosaic.tasks.core.data.AttachmentHashing
import app.mosaic.tasks.core.data.AttachmentService
import app.mosaic.tasks.core.data.AttachmentTransport
import app.mosaic.tasks.core.data.TaskWriter
import app.mosaic.tasks.core.data.db.MosaicDatabase
import app.mosaic.tasks.core.data.db.OutboxEntity
import app.mosaic.tasks.core.data.db.TaskEntity
import app.mosaic.tasks.core.sync.TaskCommands
import app.mosaic.tasks.core.wire.AttachmentDto
import app.mosaic.tasks.core.wire.AttachmentManifestDto
import app.mosaic.tasks.core.wire.WireJson
import java.io.File
import java.util.UUID
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith

/**
 * 附件“合成账号调用链”回归：不连服务端，用假 transport + 内存 Room 覆盖
 * ContentResolver 读取 → 流式哈希/限额 → 上传调用 → 同事务 attachments 行 + payload 引用 + outbox，
 * 以及下载的校验/缓存/缺行拒绝。
 */
@RunWith(AndroidJUnit4::class)
class AttachmentChainInstrumentedTest {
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
        runBlocking { seedTask() }
    }

    @After
    fun tearDown() {
        database.close()
    }

    private suspend fun seedTask() {
        val base =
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
                    payloadJson = base,
                    deleted = false,
                    lastSyncedAtEpochMs = 0,
                ),
            ),
        )
    }

    private fun sourceUri(bytes: ByteArray): Uri {
        val file = File(context.cacheDir, "src-${UUID.randomUUID()}.bin").apply { writeBytes(bytes) }
        return Uri.fromFile(file)
    }

    private class FakeTransport(
        var manifest: AttachmentManifestDto = AttachmentManifestDto(
            items = emptyList(),
            usageBytes = 0,
            quotaBytes = 100L * 1024 * 1024,
            maxBytes = 10L * 1024 * 1024,
        ),
        var failUpload: Boolean = false,
    ) : AttachmentTransport {
        val stored = mutableMapOf<String, ByteArray>()
        var uploads = 0
        var downloads = 0
        var lastUploadedBytes: ByteArray? = null
        var lastSha: String? = null

        override suspend fun manifest(): AttachmentManifestDto = manifest

        override suspend fun upload(id: String, taskId: String, fileName: String, sha256: String, file: File): AttachmentDto {
            uploads++
            val bytes = file.readBytes()
            stored[id] = bytes
            lastUploadedBytes = bytes
            lastSha = sha256
            if (failUpload) throw IllegalStateException("boom")
            return AttachmentDto(
                id = id,
                taskId = taskId,
                fileName = fileName,
                sizeBytes = bytes.size.toLong(),
                sha256 = AttachmentHashing.sha256Hex(bytes),
                createdAt = "2026-12-02T00:00:00Z",
            )
        }

        override suspend fun download(id: String, destination: File) {
            downloads++
            destination.writeBytes(stored[id] ?: ByteArray(0))
        }
    }

    private fun service(transport: AttachmentTransport) = AttachmentService(
        context = context,
        database = database,
        writer = writer,
        transport = transport,
        account = account,
        clock = { 1_700_000_000_000L },
    )

    @Test
    fun add_streamsHashesUploadsAndPersistsReferenceAndOutbox() = runBlocking {
        val transport = FakeTransport()
        val payload = "hello-attachment".toByteArray()
        val entity = service(transport).add(taskKey, sourceUri(payload))

        assertEquals(1, transport.uploads)
        assertTrue(transport.lastUploadedBytes!!.contentEquals(payload))
        assertEquals(AttachmentHashing.sha256Hex(payload), transport.lastSha)

        val row = database.attachmentDao().findById(entity.id)!!
        assertEquals(entity.id, row.id)
        assertEquals(payload.size.toLong(), row.sizeBytes)
        assertEquals(AttachmentHashing.sha256Hex(payload), row.sha256)

        val task = database.taskDao().findTask(taskKey)!!
        assertEquals(2L, task.revision)
        val refs = TaskCommands.attachmentRefs(task.payloadJson)
        assertEquals(1, refs.size)
        assertEquals(entity.id, refs[0]["id"]!!.jsonPrimitive.content)

        val outbox = database.outboxDao().forTask(taskKey)
        assertEquals(1, outbox.size)
        val outPayload = WireJson.json.parseToJsonElement(outbox[0].payloadJson!!).jsonObject
        assertEquals(1, outPayload["attachments"]!!.jsonArray.size)
    }

    @Test
    fun add_rejectsWhenFileExceedsMaxBytes() = runBlocking {
        val transport = FakeTransport(manifest = AttachmentManifestDto(maxBytes = 4, quotaBytes = 100, usageBytes = 0))
        val failure = runCatching { service(transport).add(taskKey, sourceUri(ByteArray(5) { 1 })) }
        assertEquals(AttachmentException.TOO_LARGE, (failure.exceptionOrNull() as AttachmentException).code)
        assertEquals(0, transport.uploads)
    }

    @Test
    fun add_rejectsWhenQuotaExhausted() = runBlocking {
        val transport = FakeTransport(manifest = AttachmentManifestDto(maxBytes = 1024, quotaBytes = 100, usageBytes = 100))
        val failure = runCatching { service(transport).add(taskKey, sourceUri(ByteArray(1))) }
        assertEquals(AttachmentException.QUOTA, (failure.exceptionOrNull() as AttachmentException).code)
        assertEquals(0, transport.uploads)
    }

    @Test
    fun add_rejectsWhenTaskHasUnsettledOutbox() = runBlocking {
        database.outboxDao().insert(
            OutboxEntity(
                operationId = "op-x",
                taskKey = taskKey,
                payloadJson = "{}",
                deleted = false,
                baseServerRevision = 0,
                clientRevision = 1,
                attempts = 2,
                status = OutboxEntity.PENDING,
            ),
        )
        val transport = FakeTransport()
        val failure = runCatching { service(transport).add(taskKey, sourceUri(byteArrayOf(1, 2, 3))) }
        assertEquals(AttachmentException.SYNC_PENDING, (failure.exceptionOrNull() as AttachmentException).code)
        assertEquals(0, transport.uploads)
    }

    @Test
    fun download_reusesVerifiedCache() = runBlocking {
        val payload = "cache-me".toByteArray()
        val transport = FakeTransport()
        val svc = service(transport)
        val entity = svc.add(taskKey, sourceUri(payload))

        val first = svc.download(entity.id, entity.fileName)
        assertTrue(first.exists())
        assertTrue(first.readBytes().contentEquals(payload))
        val downloadsAfterFirst = transport.downloads

        val second = svc.download(entity.id, entity.fileName)
        assertTrue(second.readBytes().contentEquals(payload))
        // 命中缓存，不再触发下载。
        assertEquals(downloadsAfterFirst, transport.downloads)
    }

    @Test
    fun download_rejectsMissingRow() = runBlocking {
        val failure = runCatching { service(FakeTransport()).download("missing-id", "x.bin") }
        assertEquals(AttachmentException.NOT_FOUND, (failure.exceptionOrNull() as AttachmentException).code)
    }

    @Test
    fun download_rejectsChecksumMismatch() = runBlocking {
        val payload = "good".toByteArray()
        val transport = FakeTransport()
        val svc = service(transport)
        val entity = svc.add(taskKey, sourceUri(payload))
        // 篡改服务端返回字节，下载应校验失败。
        transport.stored[entity.id] = "evil".toByteArray()
        val failure = runCatching { svc.download(entity.id, entity.fileName) }
        assertEquals(AttachmentException.VERIFY_FAILED, (failure.exceptionOrNull() as AttachmentException).code)
    }
}
