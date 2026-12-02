package app.mosaic.tasks.core.sync

import app.mosaic.tasks.core.data.db.TaskEntity
import app.mosaic.tasks.core.wire.WireJson
import java.util.UUID
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put

/**
 * 构造 `/v1/sync/changes` 的命令。必须手工拼 JSON：
 * `WireJson` 配置了 `explicitNulls=false`，序列化 DTO 会把删除命令的 `payload`
 * 字段整个省掉，而服务端要求它显式是 `null`。
 *
 * 命令字段与 `server/src/Mosaic.Server/Sync/V2Validation.cs` 一一对应。
 */
object TaskCommands {
    const val KIND = "task"
    const val PROTOCOL = 2

    fun newOperationId(): String = UUID.randomUUID().toString().replace("-", "")

    /** v2 任务 payload；保留原 payload 中的 attachments，M2 不修改附件。 */
    fun payloadJson(task: TaskEntity): String = buildJsonObject {
        put("id", task.key)
        put("title", task.title)
        put("notes", task.notes)
        put("isCompleted", task.isCompleted)
        put("createdAtUtc", task.createdAtUtc)
        put("updatedAtUtc", task.updatedAtUtc)
        put("revision", task.revision)
        put("completedAtUtc", task.completedAtUtc?.let(::JsonPrimitive) ?: JsonNull)
        put("archivedAtUtc", task.archivedAtUtc?.let(::JsonPrimitive) ?: JsonNull)
        put("restoredAtUtc", task.restoredAtUtc?.let(::JsonPrimitive) ?: JsonNull)
        put("attachments", attachmentsOf(task.payloadJson))
    }.toString()

    fun commandJson(
        deviceId: String,
        taskKey: String,
        payloadJson: String?,
        deleted: Boolean,
        baseServerRevision: Long,
        clientRevision: Long,
        operationId: String,
    ): String = buildJsonObject {
        put("protocol", PROTOCOL)
        put("deviceId", deviceId)
        put("kind", KIND)
        put("key", taskKey)
        put("payload", payloadJson?.let { WireJson.json.parseToJsonElement(it) } ?: JsonNull)
        put("deleted", deleted)
        put("baseServerRevision", baseServerRevision)
        put("clientRevision", clientRevision)
        put("clientOperationId", operationId)
        put("idempotencyKey", operationId)
    }.toString()

    private fun attachmentsOf(payloadJson: String): JsonArray {
        val parsed = runCatching { WireJson.json.parseToJsonElement(payloadJson) }.getOrNull()
        val array = (parsed as? JsonObject)?.get("attachments") as? JsonArray
        return array ?: JsonArray(emptyList())
    }

    /** 判断 payload 是否含附件清单（测试与冲突合并使用）。 */
    fun attachmentIds(payloadJson: String?): List<String> {
        if (payloadJson == null) return emptyList()
        val parsed = runCatching { WireJson.json.parseToJsonElement(payloadJson) }.getOrNull()
        val array = (parsed as? JsonObject)?.get("attachments") as? JsonArray ?: return emptyList()
        return array.mapNotNull { element ->
            (element as? JsonObject)?.get("id")?.jsonPrimitive?.content?.takeIf { it.isNotBlank() }
        }
    }

    fun revisionOf(payloadJson: String?): Long {
        if (payloadJson == null) return 0
        val parsed = runCatching { WireJson.json.parseToJsonElement(payloadJson) }.getOrNull()
        return (parsed as? JsonObject)?.get("revision")?.jsonPrimitive?.content?.toLongOrNull() ?: 0
    }
}
