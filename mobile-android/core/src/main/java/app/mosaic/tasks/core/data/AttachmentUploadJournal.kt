package app.mosaic.tasks.core.data

import android.util.AtomicFile
import app.mosaic.tasks.core.wire.WireJson
import java.io.File
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.serialization.Serializable

/** 仅记录已开始的 PUT，进程重启后从服务端清单确认是否已接收。 */
class AttachmentUploadJournal(private val directory: File) {
    @Serializable
    data class Entry(val id: String, val taskKey: String, val size: Long, val sha256: String)

    suspend fun record(entry: Entry) = withContext(Dispatchers.IO) {
        directory.mkdirs()
        val file = atomicFile(entry.id)
        val output = file.startWrite()
        try {
            output.write(WireJson.json.encodeToString(Entry.serializer(), entry).toByteArray())
            file.finishWrite(output)
        } catch (error: Throwable) {
            file.failWrite(output)
            throw error
        }
    }

    suspend fun pending(): List<Entry> = withContext(Dispatchers.IO) {
        directory.listFiles().orEmpty().asSequence()
            .map { it.name.removeSuffix(".bak") }
            .filter { it.matches(ID) }
            .distinct()
            .mapNotNull { id ->
                val entry = runCatching {
                    WireJson.json.decodeFromString(Entry.serializer(), atomicFile(id).readFully().decodeToString())
                }.getOrNull()
                // 半写或损坏的意图无法核对，直接丢弃，不能让同步永久失败。
                if (entry == null || entry.id != id) {
                    atomicFile(id).delete()
                    null
                } else {
                    entry
                }
            }.toList()
    }

    suspend fun clear(id: String) = withContext(Dispatchers.IO) { atomicFile(id).delete() }

    private fun atomicFile(id: String) = AtomicFile(File(directory, id))

    private companion object {
        val ID = Regex("[0-9a-f]{32}")
    }
}
