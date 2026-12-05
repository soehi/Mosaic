package app.mosaic.tasks.core.sync

import app.mosaic.tasks.core.data.db.TaskEntity
import app.mosaic.tasks.core.wire.WireJson
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.int
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class TaskCommandsTest {
    private val key = "11111111-1111-1111-1111-111111111111"

    private fun task() = TaskEntity(
        key = key,
        title = "准备本周演示",
        notes = "演示手机端只读同步与配对流程",
        isCompleted = false,
        archivedAtUtc = null,
        restoredAtUtc = null,
        completedAtUtc = null,
        createdAtUtc = "2026-12-01T10:00:00Z",
        updatedAtUtc = "2026-12-02T10:00:00Z",
        revision = 2,
        serverRevision = 7,
        attachmentCount = 1,
        payloadJson = """{"attachments":[{"id":"a1","taskId":"$key","fileName":"a.pdf","size":1,"sha256":"ff","addedAtUtc":"2026-12-01T10:00:00Z","deleted":false}]}""",
        deleted = false,
        lastSyncedAtEpochMs = 0,
    )

    @Test
    fun payloadHasAllServerRequiredFields() {
        val payload = WireJson.json.parseToJsonElement(TaskCommands.payloadJson(task())).jsonObject

        assertEquals(key, payload["id"]!!.jsonPrimitive.content)
        assertEquals("准备本周演示", payload["title"]!!.jsonPrimitive.content)
        assertEquals(false, payload["isCompleted"]!!.jsonPrimitive.boolean)
        assertEquals(2, payload["revision"]!!.jsonPrimitive.int)
        assertTrue(payload.containsKey("notes"))
        assertTrue(payload.containsKey("createdAtUtc"))
        assertTrue(payload.containsKey("updatedAtUtc"))
        // 服务端要求这些可空字段存在（值为 null）。
        assertTrue(payload.containsKey("completedAtUtc"))
        assertTrue(payload.containsKey("archivedAtUtc"))
        assertTrue(payload.containsKey("restoredAtUtc"))
        assertEquals(1, payload["attachments"]!!.jsonArray.size)
        assertEquals("a1", payload["attachments"]!!.jsonArray[0].jsonObject["id"]!!.jsonPrimitive.content)
    }

    @Test
    fun deleteCommandCarriesExplicitNullPayload() {
        val command = WireJson.json.parseToJsonElement(
            TaskCommands.commandJson(
                deviceId = "device-1",
                taskKey = key,
                payloadJson = null,
                deleted = true,
                baseServerRevision = 7,
                clientRevision = 3,
                operationId = "op-1",
            ),
        ).jsonObject

        assertEquals(2, command["protocol"]!!.jsonPrimitive.int)
        assertEquals("device-1", command["deviceId"]!!.jsonPrimitive.content)
        assertEquals("task", command["kind"]!!.jsonPrimitive.content)
        assertEquals(key, command["key"]!!.jsonPrimitive.content)
        assertTrue(command.containsKey("payload"))
        assertEquals("null", command["payload"].toString())
        assertEquals(true, command["deleted"]!!.jsonPrimitive.boolean)
        assertEquals(7, command["baseServerRevision"]!!.jsonPrimitive.int)
        assertEquals(3, command["clientRevision"]!!.jsonPrimitive.int)
        assertEquals("op-1", command["clientOperationId"]!!.jsonPrimitive.content)
        assertEquals("op-1", command["idempotencyKey"]!!.jsonPrimitive.content)
    }
}
