package app.mosaic.tasks.core.data

import app.mosaic.tasks.core.data.db.AttachmentEntity
import app.mosaic.tasks.core.data.db.TaskEntity
import app.mosaic.tasks.core.wire.AttachmentRefDto
import app.mosaic.tasks.core.wire.TaskPayloadDto
import app.mosaic.tasks.core.wire.WireJson
import kotlinx.serialization.json.JsonElement

/**
 * v2 任务 payload → Room 投影。
 *
 * 只接受服务端必填字段齐全的记录：id、createdAtUtc、updatedAtUtc。
 * 缺失记录的条数会计入同步结果的 `skipped`，不会让整页失败。
 */
object TaskMapper {
    fun decode(json: JsonElement): TaskPayloadDto? =
        runCatching { WireJson.json.decodeFromJsonElement(TaskPayloadDto.serializer(), json) }.getOrNull()

    fun toEntity(
        payload: TaskPayloadDto,
        itemKey: String,
        serverRevision: Long,
        payloadJson: String,
        syncedAtEpochMs: Long,
    ): TaskEntity? {
        val id = payload.id?.takeIf { it.isNotBlank() } ?: itemKey.takeIf { it.isNotBlank() }
            ?: return null
        val createdAt = payload.createdAtUtc?.takeIf { it.isNotBlank() } ?: return null
        val updatedAt = payload.updatedAtUtc?.takeIf { it.isNotBlank() } ?: return null
        val liveAttachments = payload.attachments.filter { !it.deleted && it.id.isNotBlank() }
        return TaskEntity(
            key = id,
            title = payload.title,
            notes = payload.notes,
            isCompleted = payload.isCompleted,
            archivedAtUtc = payload.archivedAtUtc,
            restoredAtUtc = payload.restoredAtUtc,
            completedAtUtc = payload.completedAtUtc,
            createdAtUtc = createdAt,
            updatedAtUtc = updatedAt,
            revision = payload.revision,
            serverRevision = serverRevision,
            attachmentCount = payload.attachmentCount ?: liveAttachments.size,
            payloadJson = payloadJson,
            deleted = false,
            lastSyncedAtEpochMs = syncedAtEpochMs,
        )
    }

    fun attachments(payload: TaskPayloadDto, taskKey: String): List<AttachmentEntity> =
        payload.attachments
            .filter { it.id.isNotBlank() }
            .map { it.toEntity(taskKey) }

    fun AttachmentRefDto.toEntity(taskKey: String?): AttachmentEntity = AttachmentEntity(
        id = id,
        taskKey = taskId?.takeIf { it.isNotBlank() } ?: taskKey,
        fileName = fileName,
        sizeBytes = sizeBytes,
        sha256 = sha256,
        addedAtUtc = addedAtUtc ?: "1970-01-01T00:00:00Z",
        serverRevision = serverRevision,
        deleted = deleted,
    )
}
