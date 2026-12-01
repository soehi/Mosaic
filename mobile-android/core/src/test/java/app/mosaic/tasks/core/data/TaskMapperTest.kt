package app.mosaic.tasks.core.data

import app.mosaic.tasks.core.model.TaskScope
import app.mosaic.tasks.core.wire.AttachmentRefDto
import app.mosaic.tasks.core.wire.TaskPayloadDto
import app.mosaic.tasks.core.wire.WireJson
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class TaskMapperTest {
    private val payload = TaskPayloadDto(
        id = "task-1",
        title = "标题",
        notes = "备注",
        isCompleted = true,
        createdAtUtc = "2026-11-01T08:00:00Z",
        updatedAtUtc = "2026-11-02T08:00:00Z",
        revision = 4,
        completedAtUtc = "2026-11-02T08:00:00Z",
        archivedAtUtc = null,
        restoredAtUtc = null,
        attachments = listOf(
            AttachmentRefDto(id = "a1", taskId = "task-1", fileName = "a.pdf", deleted = false),
            AttachmentRefDto(id = "a2", taskId = "task-1", fileName = "b.pdf", deleted = true),
        ),
    )

    @Test
    fun mapsPayloadToEntity() {
        val entity = TaskMapper.toEntity(
            payload = payload,
            itemKey = "task-1",
            serverRevision = 99,
            payloadJson = "{}",
            syncedAtEpochMs = 1_000,
        )!!
        assertEquals("task-1", entity.key)
        assertEquals("标题", entity.title)
        assertTrue(entity.isCompleted)
        assertEquals(99, entity.serverRevision)
        assertEquals(4, entity.revision)
        assertEquals(1, entity.attachmentCount)
        assertEquals(1_000, entity.lastSyncedAtEpochMs)
    }

    @Test
    fun rejectsPayloadWithoutIdentityOrTimestamps() {
        assertNull(
            TaskMapper.toEntity(
                payload = payload.copy(createdAtUtc = null),
                itemKey = "task-1",
                serverRevision = 1,
                payloadJson = "{}",
                syncedAtEpochMs = 0,
            ),
        )
        assertNull(
            TaskMapper.toEntity(
                payload = payload.copy(id = null),
                itemKey = "",
                serverRevision = 1,
                payloadJson = "{}",
                syncedAtEpochMs = 0,
            ),
        )
    }

    @Test
    fun decodesOpaquePayloadWithUnknownFields() {
        val json = """
            {"id":"t","title":"x","notes":"","isCompleted":false,
             "createdAtUtc":"2026-01-01T00:00:00Z","updatedAtUtc":"2026-01-02T00:00:00Z",
             "revision":2,"completedAtUtc":null,"archivedAtUtc":null,"restoredAtUtc":null,
             "attachments":[], "future":"value"}
        """.trimIndent()
        val decoded = TaskMapper.decode(WireJson.json.parseToJsonElement(json))
        assertEquals("t", decoded?.id)
        assertEquals(2L, decoded?.revision)
    }

    @Test
    fun scopeClassificationMatchesWireSemantics() {
        assertTrue(TaskScope.PENDING.matches(isCompleted = false, archivedAtUtc = null))
        assertTrue(TaskScope.COMPLETED.matches(isCompleted = true, archivedAtUtc = null))
        assertTrue(TaskScope.ARCHIVED.matches(isCompleted = false, archivedAtUtc = "2026-11-03T00:00:00Z"))
        assertTrue(TaskScope.ARCHIVED.matches(isCompleted = true, archivedAtUtc = "2026-11-03T00:00:00Z"))
        assertTrue(!TaskScope.PENDING.matches(isCompleted = true, archivedAtUtc = null))
        assertTrue(!TaskScope.COMPLETED.matches(isCompleted = true, archivedAtUtc = "2026-11-03T00:00:00Z"))
    }

    @Test
    fun likePatternEscapesWildcards() {
        assertEquals("%100\\%\\_done%", TaskRepository.likePattern(" 100%_done "))
        assertEquals("%a\\\\b%", TaskRepository.likePattern("a\\b"))
        assertEquals("%%", TaskRepository.likePattern(""))
    }
}
