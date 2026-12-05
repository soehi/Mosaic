package app.mosaic.tasks.core.sync

import app.mosaic.tasks.core.wire.WireJson
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.long
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class AttachmentRefsTest {
    private val taskKey = "11111111-1111-1111-1111-111111111111"

    private fun ref(id: String) = TaskCommands.attachmentRef(
        id = id,
        taskId = taskKey,
        fileName = "$id.txt",
        sizeBytes = 42,
        sha256 = "a".repeat(64),
        addedAtUtc = "2026-12-02T00:00:00Z",
    )

    private fun payloadWith(vararg ids: String): String =
        TaskCommands.withAttachments("""{"id":"$taskKey","title":"x"}""", ids.map(::ref))

    @Test
    fun attachmentRef_hasAllContractFields() {
        val obj = ref("abc")
        assertEquals("abc", obj["id"]!!.jsonPrimitive.content)
        assertEquals(taskKey, obj["taskId"]!!.jsonPrimitive.content)
        assertEquals("abc.txt", obj["fileName"]!!.jsonPrimitive.content)
        assertEquals(42L, obj["sizeBytes"]!!.jsonPrimitive.long)
        assertEquals("a".repeat(64), obj["sha256"]!!.jsonPrimitive.content)
        assertEquals("2026-12-02T00:00:00Z", obj["addedAtUtc"]!!.jsonPrimitive.content)
    }

    @Test
    fun attachmentRefs_roundTrip() {
        val payload = payloadWith("a", "b")
        val refs = TaskCommands.attachmentRefs(payload)
        assertEquals(listOf("a", "b"), refs.map { it["id"]!!.jsonPrimitive.content })
    }

    @Test
    fun withAttachments_preservesOtherFields() {
        val payload = payloadWith("a")
        val obj = WireJson.json.parseToJsonElement(payload).jsonObject
        assertEquals(taskKey, obj["id"]!!.jsonPrimitive.content)
        assertEquals("x", obj["title"]!!.jsonPrimitive.content)
    }

    @Test
    fun attachmentRefs_emptyOrInvalid() {
        assertTrue(TaskCommands.attachmentRefs(null).isEmpty())
        assertTrue(TaskCommands.attachmentRefs("""{"id":"x"}""").isEmpty())
        assertTrue(TaskCommands.attachmentRefs("not json").isEmpty())
    }

    @Test
    fun canAddAttachment_enforcesLimit() {
        val refs = (1..9).map { ref("id-$it") }
        assertTrue(TaskCommands.canAddAttachment(refs))
        val full = refs + ref("id-10")
        assertFalse(TaskCommands.canAddAttachment(full))
        assertEquals(10, TaskCommands.MAX_ATTACHMENTS_PER_TASK)
    }

    @Test
    fun withAttachments_addAndRemove() {
        val start = TaskCommands.withAttachments(null, emptyList())
        val one = TaskCommands.attachmentRefs(start) + ref("only")
        val afterAdd = TaskCommands.withAttachments(start, one)
        assertEquals(1, TaskCommands.attachmentRefs(afterAdd).size)

        val afterRemove = TaskCommands.withAttachments(afterAdd, emptyList())
        assertTrue(TaskCommands.attachmentRefs(afterRemove).isEmpty())
        // 数组字段始终存在（服务端要求显式数组）。
        val obj = WireJson.json.parseToJsonElement(afterRemove).jsonObject
        assertTrue(obj["attachments"] is JsonArray)
        assertTrue(obj["attachments"]!!.jsonArray.isEmpty())
    }

    @Test
    fun payloadJson_keepsAttachmentsFromStoredPayload() {
        // TaskWriter.updateAttachments 后 TaskCommands.payloadJson 应带出引用。
        val payload = payloadWith("a", "b")
        val refs = TaskCommands.attachmentRefs(payload)
        assertEquals(2, refs.size)
        val task = app.mosaic.tasks.core.data.db.TaskEntity(
            key = taskKey,
            title = "x",
            notes = "",
            isCompleted = false,
            archivedAtUtc = null,
            restoredAtUtc = null,
            completedAtUtc = null,
            createdAtUtc = "2026-01-01T00:00:00Z",
            updatedAtUtc = "2026-01-01T00:00:00Z",
            revision = 1,
            serverRevision = 0,
            attachmentCount = refs.size,
            payloadJson = payload,
            deleted = false,
            lastSyncedAtEpochMs = 0,
        )
        val commandPayload = WireJson.json.parseToJsonElement(TaskCommands.payloadJson(task)).jsonObject
        val attachments = commandPayload["attachments"]!!.jsonArray
        assertEquals(2, attachments.size)
        assertEquals("a", attachments[0].jsonObject["id"]!!.jsonPrimitive.content)
    }
}
