package app.mosaic.tasks.core.wire

import app.mosaic.tasks.core.data.TaskMapper
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test

class WireParsingTest {
    @Test
    fun capabilitiesIgnoreUnknownFieldsAndReadCamelCase() {
        val json = """
            {
              "protocol": 2,
              "minClientProtocol": 2,
              "epoch": "epoch-1",
              "migrationState": "ready",
              "migrationStateDetail": "v2",
              "features": ["commands","reconcile"],
              "legacyWritesAccepted": false,
              "serverVersion": "0.19.17",
              "futureField": {"nested": true}
            }
        """.trimIndent()
        val dto = WireJson.json.decodeFromString<SyncCapabilitiesDto>(json)
        assertEquals(2, dto.protocol)
        assertEquals("epoch-1", dto.epoch)
        assertEquals("ready", dto.migrationState)
        assertEquals("0.19.17", dto.serverVersion)
    }

    @Test
    fun snapshotParsesTaskPayloadAndAttachments() {
        val json = """
            {
              "protocol": 2,
              "format": "mosaic.snapshot.v2",
              "snapshotId": "snap-1",
              "sequence": 12,
              "epoch": "epoch-1",
              "cursor": "42",
              "items": [
                {
                  "kind": "task",
                  "key": "3f4c",
                  "serverRevision": 77,
                  "deleted": false,
                  "payload": {
                    "id": "3f4c",
                    "title": "写周报",
                    "notes": "本周",
                    "isCompleted": false,
                    "createdAtUtc": "2026-11-01T08:00:00Z",
                    "updatedAtUtc": "2026-11-02T08:00:00Z",
                    "revision": 3,
                    "completedAtUtc": null,
                    "archivedAtUtc": null,
                    "restoredAtUtc": null,
                    "attachments": [
                      {"id":"a1","taskId":"3f4c","fileName":"r.pdf","sizeBytes":12,"sha256":"x","addedAtUtc":"2026-11-02T08:00:00Z","serverRevision":4,"deleted":false}
                    ],
                    "extra": 1
                  },
                  "attachments": []
                }
              ]
            }
        """.trimIndent()
        val snapshot = WireJson.json.decodeFromString<SnapshotDto>(json)
        assertEquals("snap-1", snapshot.snapshotId)
        assertEquals("42", snapshot.cursor)
        assertEquals(1, snapshot.items.size)
        val payload = snapshot.items.first().payload?.let(TaskMapper::decode)
        assertNotNull(payload)
        assertEquals("写周报", payload!!.title)
        assertEquals(1, payload.attachments.size)
        assertEquals("r.pdf", payload.attachments.first().fileName)
    }

    @Test
    fun pullPageParsesChanges() {
        val json = """
            {
              "protocol": 2,
              "epoch": "epoch-1",
              "changes": [
                {"cursor":"43","serverRevision":78,"kind":"task","key":"k1","deleted":true,"payload":null,"deviceId":"d","createdAt":"2026-12-01T00:00:00Z","originOperationId":"op","epoch":"epoch-1"}
              ],
              "nextCursor": "43",
              "hasMore": false,
              "floor": "0"
            }
        """.trimIndent()
        val page = WireJson.json.decodeFromString<SyncPageDto>(json)
        assertEquals(2, page.protocol)
        assertEquals("43", page.nextCursor)
        assertEquals(1, page.changes.size)
        assertTrue(page.changes.first().deleted)
    }

    @Test
    fun errorEnvelopeParsesCodeMessageTrace() {
        val json = """{"code":"auth.invalid_credentials","message":"邮箱或密码不正确。","traceId":"abc"}"""
        val error = WireJson.json.decodeFromString<ApiErrorDto>(json)
        assertEquals("auth.invalid_credentials", error.code)
        assertEquals("邮箱或密码不正确。", error.message)
        assertEquals("abc", error.traceId)
    }

    @Test
    fun sessionParsesCompatibilityAccountShape() {
        val json = """
            {
              "accessToken":"a.b.c","refreshToken":"r.s.t",
              "accessTokenExpiresAt":"2026-12-01T10:00:00Z",
              "refreshTokenExpiresAt":"2026-12-31T10:00:00Z",
              "expiresIn":900,
              "user":{"id":"u1","email":"a@example.com"},
              "account":{"userId":"u1","email":"a@example.com","displayName":"A"}
            }
        """.trimIndent()
        val session = WireJson.json.decodeFromString<SessionDto>(json)
        assertEquals("u1", session.user?.id)
        assertEquals("A", session.account?.displayName)
        assertEquals(900, session.expiresIn)
    }
}
