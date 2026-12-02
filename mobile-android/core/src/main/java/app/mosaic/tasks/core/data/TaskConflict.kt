package app.mosaic.tasks.core.data

import app.mosaic.tasks.core.wire.SyncConflictDetailsDto
import app.mosaic.tasks.core.wire.WireJson

/** 冲突横幅只需要展示服务端当前版本的少量信息；JSON 解析留在 core。 */
data class ConflictView(
    val serverTitle: String?,
    val serverDeleted: Boolean,
)

object TaskConflict {
    fun parse(conflictJson: String?): ConflictView {
        val details = conflictJson
            ?.let { runCatching { WireJson.json.decodeFromString<SyncConflictDetailsDto>(it) }.getOrNull() }
            ?: return ConflictView(null, false)
        val current = details.current ?: return ConflictView(null, false)
        val title = current.payload
            ?.let { TaskMapper.decode(it)?.title?.takeIf(String::isNotBlank) }
        return ConflictView(serverTitle = title, serverDeleted = current.deleted)
    }
}
