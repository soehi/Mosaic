package app.mosaic.tasks.core.data

import android.content.Context
import android.net.Uri
import android.provider.OpenableColumns
import app.mosaic.tasks.core.auth.SessionAccount
import app.mosaic.tasks.core.auth.SessionManager
import app.mosaic.tasks.core.data.db.AttachmentEntity
import app.mosaic.tasks.core.data.db.MosaicDatabase
import app.mosaic.tasks.core.data.db.OutboxEntity
import app.mosaic.tasks.core.sync.TaskCommands
import app.mosaic.tasks.core.util.IsoTime
import app.mosaic.tasks.core.wire.AttachmentDto
import app.mosaic.tasks.core.wire.AttachmentManifestDto
import java.io.File
import java.security.MessageDigest
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import kotlinx.serialization.json.JsonPrimitive

/** 附件操作的可预期失败，UI 按 [code] 展示对应文案。 */
class AttachmentException(val code: String) : Exception(code) {
    companion object {
        const val LIMIT = "limit"
        const val EMPTY = "empty"
        const val READ_FAILED = "read_failed"
        const val TASK_MISSING = "task_missing"
        const val TOO_LARGE = "too_large"
        const val QUOTA = "quota"
        const val SAVE_FAILED = "save_failed"
        const val VERIFY_FAILED = "verify_failed"
        const val NOT_FOUND = "not_found"
        const val SYNC_PENDING = "sync_pending"
    }
}

/**
 * 附件网络操作的最小面。抽出来是为了让 instrumentation 用合成账号/假实现
 * 覆盖完整调用链，而不必真的连服务端。
 */
interface AttachmentTransport {
    suspend fun manifest(): AttachmentManifestDto
    suspend fun upload(id: String, taskId: String, fileName: String, sha256: String, file: File): AttachmentDto
    suspend fun download(id: String, destination: File)
}

/** 基于真实会话与 [app.mosaic.tasks.core.network.MosaicApi] 的传输实现。 */
class SessionAttachmentTransport(
    private val session: SessionManager,
    private val account: SessionAccount,
) : AttachmentTransport {
    override suspend fun manifest(): AttachmentManifestDto =
        session.withApi(account) { api, token -> api.listAttachments(token) }

    override suspend fun upload(id: String, taskId: String, fileName: String, sha256: String, file: File): AttachmentDto =
        session.withApi(account) { api, token ->
            api.uploadAttachment(token, id, taskId, fileName, sha256, file)
        }

    override suspend fun download(id: String, destination: File) {
        session.withApi(account) { api, token -> api.downloadAttachment(token, id, destination) }
    }
}

/**
 * 附件本地优先服务：上传与下载。
 *
 * 上传（[add]）：
 * 1. manifest 读取 `maxBytes/quotaBytes/usageBytes`，先做单文件与剩余额度校验；
 * 2. 在 [Dispatchers.IO] 把 ContentResolver 流式复制到 cache 下的有界临时文件，
 *    同时流式计算 SHA-256（超限即中止并清理临时文件）；
 * 3. 通过 [AttachmentTransport] 以已知长度的可重读文件体 PUT 原始字节；
 * 4. 同一事务内写 attachments 表并把引用并入任务 payload（bump revision）入 outbox。
 *
 * 串行约束：上传与同账号 [app.mosaic.tasks.core.sync.SyncRunner] 共用 [gate]，
 * 避免在旧 payload 正在推送（服务端会把它当作“任务清单缺少既有附件”）时把新
 * mirror 挂到同一任务上，从而触发 409 `sync.attachment_conflict`。
 *
 * 已知窗口：PUT 成功到 outbox 落库之间若进程崩溃/被杀死，服务端会残留一个
 * 已挂任务的 mirror 而无对应引用；下一次该任务同步可能触发冲突。服务端 DELETE
 * 已禁用（409），客户端无法补偿，属跨设备/中断窗口，按约定不改服务端。
 *
 * 下载（[download]）：缓存按 server+account 隔离；先下到 `.part` 临时文件，
 * 校验字节数与 SHA-256 后原子发布，失败/取消清理临时文件。
 * 下载也持 [gate]：与同账号的同步、上传、清理本地数据串行，避免清理删库/删目录后
 * 在途下载又把文件写回，或把陈旧记录发布到刚重置的账号。
 */
class AttachmentService(
    private val context: Context,
    private val database: MosaicDatabase,
    private val writer: TaskWriter,
    private val transport: AttachmentTransport,
    private val account: SessionAccount,
    private val gate: Mutex = Mutex(),
    private val clock: () -> Long = System::currentTimeMillis,
    private val journal: AttachmentUploadJournal =
        AttachmentUploadJournal(File(context.noBackupFilesDir, "attachment-uploads")),
) {
    private val resolver get() = context.contentResolver

    /** 上传并挂到任务清单。 */
    suspend fun add(taskKey: String, uri: Uri): AttachmentEntity = gate.withLock {
        val task = database.taskDao().findTask(taskKey)
            ?: throw AttachmentException(AttachmentException.TASK_MISSING)
        if (task.deleted) throw AttachmentException(AttachmentException.TASK_MISSING)

        // 该任务若仍有“已尝试、回执不明”的旧命令在途，先上传新 mirror 会让旧命令在下次
        // 推送被服务端判为“清单缺少既有附件”而触发 409。直接拒绝，让用户先完成/解决同步。
        val queue = database.outboxDao().forTask(taskKey)
        if (queue.any { it.status != OutboxEntity.PENDING || it.attempts > 0 }) {
            throw AttachmentException(AttachmentException.SYNC_PENDING)
        }

        val existing = TaskCommands.attachmentRefs(task.payloadJson)
        if (!TaskCommands.canAddAttachment(existing)) throw AttachmentException(AttachmentException.LIMIT)

        val manifest = transport.manifest()
        val remaining = (manifest.quotaBytes - manifest.usageBytes).coerceAtLeast(0)
        if (manifest.maxBytes <= 0) throw AttachmentException(AttachmentException.TOO_LARGE)
        if (remaining <= 0L) throw AttachmentException(AttachmentException.QUOTA)
        val cap = minOf(manifest.maxBytes, remaining)
        val exceedCode =
            if (manifest.maxBytes <= remaining) AttachmentException.TOO_LARGE else AttachmentException.QUOTA

        val fileName = AttachmentFiles.sanitizeFileName(displayName(uri))
        val ingested = withContext(Dispatchers.IO) { ingest(uri, cap, exceedCode) }
        try {
            val requestId = AttachmentHashing.newAttachmentId()
            // 先落盘“已开始 PUT”的意图：服务端收下文件后进程被杀，下次同步按清单补写引用。
            journal.record(
                AttachmentUploadJournal.Entry(requestId, taskKey, ingested.size, ingested.sha256),
            )
            val uploaded = transport.upload(requestId, taskKey, fileName, ingested.sha256, ingested.file)
            val storedId = uploaded.id.ifBlank { requestId }
            val sizeBytes = uploaded.sizeBytes.takeIf { it > 0 } ?: ingested.size
            val sha256 = uploaded.sha256.ifBlank { ingested.sha256 }
            val addedAtUtc = uploaded.createdAt ?: IsoTime.formatUtcSeconds(clock())

            val entity = AttachmentEntity(
                id = storedId,
                taskKey = taskKey,
                fileName = fileName,
                sizeBytes = sizeBytes,
                sha256 = sha256,
                addedAtUtc = addedAtUtc,
                serverRevision = task.serverRevision,
                deleted = false,
            )
            val ref = TaskCommands.attachmentRef(storedId, taskKey, fileName, sizeBytes, sha256, addedAtUtc)
            val saved = writer.updateAttachments(
                taskKey = taskKey,
                transform = { refs ->
                    if (refs.size >= TaskCommands.MAX_ATTACHMENTS_PER_TASK) {
                        throw AttachmentException(AttachmentException.LIMIT)
                    }
                    refs + ref
                },
                applyLocal = { database.attachmentDao().upsertAll(listOf(entity)) },
            )
            if (!saved) throw AttachmentException(AttachmentException.SAVE_FAILED)
            journal.clear(requestId)
            entity
        } finally {
            ingested.file.delete()
        }
    }

    /**
     * 补齐“PUT 已成功、任务引用未落库”的附件（进程被杀或写库失败）。
     *
     * 必须由已持有同步锁的调用方执行（[SyncEngine] 在推送前调用）：本方法不再获取
     * [gate]，与上传共用同一把锁才能保证清单判断与写入之间没有新的上传穿插。
     */
    suspend fun recoverPending() {
        val entries = journal.pending()
        if (entries.isEmpty()) return
        val manifest = transport.manifest()
        val remote = manifest.items.associateBy { comparableId(it.id) }
        for (entry in entries) {
            val id = comparableId(entry.id)
            val item = remote[id]
            if (item != null && item.taskId?.let(::comparableId) == comparableId(entry.taskKey) &&
                item.sizeBytes == entry.size && item.sha256.equals(entry.sha256, ignoreCase = true)
            ) {
                val addedAtUtc = item.createdAt ?: IsoTime.formatUtcSeconds(clock())
                val entity = AttachmentEntity(
                    id = item.id,
                    taskKey = entry.taskKey,
                    fileName = item.fileName,
                    sizeBytes = item.sizeBytes,
                    sha256 = item.sha256,
                    addedAtUtc = addedAtUtc,
                    serverRevision = 0,
                    deleted = false,
                )
                val ref = TaskCommands.attachmentRef(
                    item.id, entry.taskKey, item.fileName, item.sizeBytes, item.sha256, addedAtUtc,
                )
                writer.updateAttachments(
                    taskKey = entry.taskKey,
                    transform = { refs ->
                        val alreadyReferenced = refs.any {
                            (it["id"] as? JsonPrimitive)?.content?.let(::comparableId) == id
                        }
                        if (alreadyReferenced) refs else refs + ref
                    },
                    applyLocal = { database.attachmentDao().upsertAll(listOf(entity)) },
                )
            }
            // 服务端没有这条镜像（PUT 未提交）或任务已不可写时丢弃意图，避免无限重试。
            journal.clear(entry.id)
        }
    }

    /**
     * 下载并校验后返回缓存文件，供 FileProvider 打开。
     * 缓存按 server+account 隔离；必须先有该附件的本地记录，才能建立可信的大小/哈希期望。
     * 命中且大小与 SHA-256 均匹配时复用；否则重下到 `.part`，校验后原子发布。
     */
    suspend fun download(attachmentId: String, fileName: String): File = gate.withLock {
        // 附件 id 必须是 GUID，否则直接拒绝（避免拼接出异常缓存路径）。
        if (!isGuid(attachmentId)) throw AttachmentException(AttachmentException.NOT_FOUND)
        val row = database.attachmentDao().findById(attachmentId)
            ?: throw AttachmentException(AttachmentException.NOT_FOUND)
        val safeName = AttachmentFiles.sanitizeFileName(fileName)
        val directory = accountCacheDir().apply { mkdirs() }
        val destination = File(directory, AttachmentFiles.cacheFileName(attachmentId, safeName))

        if (destination.exists() && destination.isFile) {
            val matches = destination.length() == row.sizeBytes &&
                withContext(Dispatchers.IO) {
                    runCatching {
                        destination.inputStream().use { AttachmentHashing.sha256Hex(it) }
                    }
                }.getOrNull() == row.sha256
            if (matches) return@withLock destination
            destination.delete()
        }

        val temp = File.createTempFile("download-", ".part", directory)
        try {
            transport.download(attachmentId, temp)
            val size = temp.length()
            val sha = withContext(Dispatchers.IO) {
                temp.inputStream().use { AttachmentHashing.sha256Hex(it) }
            }
            if (size != row.sizeBytes || !sha.equals(row.sha256, ignoreCase = true)) {
                throw AttachmentException(AttachmentException.VERIFY_FAILED)
            }
            // 同卷原子重命名：失败即报错并清理，绝不用非原子的 copyTo 退避。
            if (!temp.renameTo(destination)) {
                throw java.io.IOException("attachment cache publish failed")
            }
            return@withLock destination
        } catch (error: Throwable) {
            temp.delete()
            throw error
        }
    }

    private fun comparableId(value: String): String = value.replace("-", "").lowercase()

    /** N 格式（32 位 hex）或带连字符的 UUID 均合法；`newAttachmentId()` 生成 N 格式。 */
    private fun isGuid(value: String): Boolean =
        value.length == 32 && value.all { it.isDigit() || it in 'a'..'f' || it in 'A'..'F' } ||
            runCatching { java.util.UUID.fromString(value) }.isSuccess

    private class Ingested(val file: File, val size: Long, val sha256: String)

    /** 流式复制到有界临时文件并同时计算 SHA-256；超限/空文件抛 [AttachmentException]。 */
    private fun ingest(uri: Uri, cap: Long, exceedCode: String): Ingested {
        // 临时上传目录放在 FileProvider 暴露根（cache/attachments）之外，避免被分享。
        val directory = File(context.cacheDir, "attachment-upload-tmp").apply { mkdirs() }
        val temp = File.createTempFile("upload-", ".part", directory)
        val digest = MessageDigest.getInstance("SHA-256")
        var total = 0L
        try {
            val input = resolver.openInputStream(uri) ?: throw AttachmentException(AttachmentException.READ_FAILED)
            input.use { stream ->
                temp.outputStream().use { out ->
                    val buffer = ByteArray(DEFAULT_BUFFER_SIZE)
                    while (true) {
                        val read = stream.read(buffer)
                        if (read < 0) break
                        total += read
                        if (total > cap) throw AttachmentException(exceedCode)
                        digest.update(buffer, 0, read)
                        out.write(buffer, 0, read)
                    }
                }
            }
            if (total <= 0L) throw AttachmentException(AttachmentException.EMPTY)
            return Ingested(temp, total, AttachmentHashing.toHex(digest.digest()))
        } catch (error: Throwable) {
            temp.delete()
            throw error
        }
    }

    /** 缓存根目录按 server+account 摘要隔离，避免多账号/多服务端互相串读。 */
    private fun accountCacheDir(): File {
        val digest = MessageDigest.getInstance("SHA-256")
            .digest("${account.serverUrl}\u0000${account.userId}".toByteArray(Charsets.UTF_8))
        val key = digest.joinToString("") { "%02x".format(it) }
        return File(context.cacheDir, "attachments/$key")
    }

    private fun displayName(uri: Uri): String? = runCatching {
        resolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use { cursor ->
            if (cursor.moveToFirst()) {
                val index = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                if (index >= 0) cursor.getString(index) else null
            } else {
                null
            }
        }
    }.getOrNull()
}
