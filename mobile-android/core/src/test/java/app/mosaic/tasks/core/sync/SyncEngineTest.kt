package app.mosaic.tasks.core.sync

import app.mosaic.tasks.core.auth.SessionExpiredException
import app.mosaic.tasks.core.util.CursorTools
import app.mosaic.tasks.core.wire.ApiException
import app.mosaic.tasks.core.wire.SnapshotDto
import app.mosaic.tasks.core.wire.SnapshotItemDto
import app.mosaic.tasks.core.wire.SyncCapabilitiesDto
import app.mosaic.tasks.core.wire.SyncChangeDto
import app.mosaic.tasks.core.wire.SyncPageDto
import app.mosaic.tasks.core.wire.WireJson
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.IOException

class SyncEngineTest {
    private val serverUrl = "https://example.com/"
    private val epoch = "0123456789abcdef0123456789abcdef"
    private val otherEpoch = "fedcba9876543210fedcba9876543210"

    @Test
    fun firstSyncBootstrapsSnapshotThenPulls() = runTest {
        val gateway = FakeGateway(
            capabilities = caps(),
            snapshot = snapshot(cursor = "5"),
            pulls = listOf({ page(nextCursor = "8", hasMore = false) }),
        )
        val store = FakeStore(null)

        val outcome = SyncEngine(gateway, store, serverUrl, "device-1", clock = { 1_000 }).sync()

        assertTrue(outcome is SyncOutcome.Success)
        outcome as SyncOutcome.Success
        assertTrue(outcome.usedSnapshot)
        assertEquals(1, outcome.pages)
        assertEquals(1, gateway.snapshotCalls)
        assertEquals(listOf("5"), gateway.pullCursors)
        assertEquals(1, store.snapshots.size)
        assertEquals("8", store.state?.cursor)
    }

    @Test
    fun secondSyncSkipsSnapshotWhenEpochMatches() = runTest {
        val initial = LocalSyncState(serverUrl, epoch, "8", "snap-1", true, 0, null)
        val gateway = FakeGateway(
            capabilities = caps(),
            snapshot = snapshot(cursor = "5"),
            pulls = listOf({ page(nextCursor = "9", hasMore = false) }),
        )
        val store = FakeStore(initial)

        val outcome = SyncEngine(gateway, store, serverUrl, "device-1").sync()

        assertTrue(outcome is SyncOutcome.Success)
        assertFalse((outcome as SyncOutcome.Success).usedSnapshot)
        assertEquals(0, gateway.snapshotCalls)
        assertEquals(listOf("8"), gateway.pullCursors)
        assertEquals("9", store.state?.cursor)
    }

    @Test
    fun epochChangeRebuildsSnapshot() = runTest {
        val initial = LocalSyncState(serverUrl, "00000000000000000000000000000000", "3", "snap-old", true, 0, null)
        val gateway = FakeGateway(
            capabilities = caps(),
            snapshot = snapshot(cursor = "5"),
            pulls = listOf({ page(nextCursor = "6", hasMore = false) }),
        )
        val store = FakeStore(initial)

        val outcome = SyncEngine(gateway, store, serverUrl, "device-1").sync()

        assertTrue((outcome as SyncOutcome.Success).usedSnapshot)
        assertEquals(1, gateway.snapshotCalls)
        assertEquals(listOf("5"), gateway.pullCursors)
    }

    @Test
    fun cursorInvalidRebasesOnceAndRetries() = runTest {
        val initial = LocalSyncState(serverUrl, epoch, "8", "snap-1", true, 0, null)
        val gateway = FakeGateway(
            capabilities = caps(),
            snapshot = snapshot(cursor = "20"),
            pulls = listOf(
                { throw ApiException(409, "sync.cursor_invalid", "游标失效") },
                { page(nextCursor = "21", hasMore = false) },
            ),
        )
        val store = FakeStore(initial)

        val outcome = SyncEngine(gateway, store, serverUrl, "device-1").sync()

        assertTrue((outcome as SyncOutcome.Success).usedSnapshot)
        assertEquals(1, gateway.snapshotCalls)
        assertEquals(listOf("8", "20"), gateway.pullCursors)
        assertEquals("21", store.state?.cursor)
    }

    @Test
    fun pushesOutboxBeforePulling() = runTest {
        val initial = LocalSyncState(serverUrl, epoch, "5", "snap-1", true, 0, null)
        val gateway = FakeGateway(
            capabilities = caps(),
            snapshot = null,
            pulls = listOf({ page(nextCursor = "6", hasMore = false) }),
        )
        val store = FakeStore(initial)
        val pusher = FakePusher(mutableListOf(PushOutcome.Done(2)))

        val outcome = SyncEngine(
            gateway = gateway,
            store = store,
            serverUrl = serverUrl,
            deviceId = "device-1",
            outbox = pusher,
        ).sync()

        assertEquals(2, (outcome as SyncOutcome.Success).pushed)
        assertEquals(1, pusher.calls)
        assertEquals(listOf("5"), gateway.pullCursors)
    }

    @Test
    fun epochMismatchDuringPushRebuildsSnapshotThenRetries() = runTest {
        val initial = LocalSyncState(serverUrl, epoch, "8", "snap-1", true, 0, null)
        val gateway = FakeGateway(
            capabilities = caps(),
            snapshot = snapshot(cursor = "20"),
            pulls = listOf({ page(nextCursor = "21", hasMore = false) }),
        )
        val store = FakeStore(initial)
        val pusher = FakePusher(mutableListOf(PushOutcome.NeedsRebase, PushOutcome.Done(1)))

        val outcome = SyncEngine(
            gateway = gateway,
            store = store,
            serverUrl = serverUrl,
            deviceId = "device-1",
            outbox = pusher,
        ).sync()

        outcome as SyncOutcome.Success
        assertTrue(outcome.usedSnapshot)
        assertEquals(1, outcome.pushed)
        assertEquals(1, gateway.snapshotCalls)
        assertEquals(2, pusher.calls)
        // 重建后用快照游标拉取，而不是旧游标。
        assertEquals(listOf("20"), gateway.pullCursors)
    }

    @Test
    fun paginationAdvancesUntilHasMoreFalse() = runTest {
        val initial = LocalSyncState(serverUrl, epoch, "1", "snap-1", true, 0, null)
        val gateway = FakeGateway(
            capabilities = caps(),
            snapshot = snapshot(cursor = "1"),
            pulls = listOf(
                { page(nextCursor = "2", hasMore = true) },
                { page(nextCursor = "3", hasMore = true) },
                { page(nextCursor = "4", hasMore = false) },
            ),
        )
        val store = FakeStore(initial)

        val outcome = SyncEngine(gateway, store, serverUrl, "device-1").sync()

        outcome as SyncOutcome.Success
        assertEquals(3, outcome.pages)
        assertEquals(listOf("1", "2", "3"), gateway.pullCursors)
        assertEquals("4", store.state?.cursor)
    }

    @Test
    fun offlineMapsToOfflineWithoutClearingState() = runTest {
        val initial = LocalSyncState(serverUrl, epoch, "9", "snap-1", true, 0, null)
        val gateway = FakeGateway(capabilities = caps(), snapshot = null, pulls = emptyList())
            .also { it.capabilitiesFailure = IOException("no network") }
        val store = FakeStore(initial)

        val outcome = SyncEngine(gateway, store, serverUrl, "device-1").sync()

        assertTrue(outcome is SyncOutcome.Offline)
        assertEquals(initial, store.state)
    }

    @Test
    fun expiredSessionMapsToAuthRequired() = runTest {
        val gateway = FakeGateway(capabilities = caps(), snapshot = null, pulls = emptyList())
            .also { it.capabilitiesFailure = SessionExpiredException("auth.session_expired") }
        val store = FakeStore(null)

        assertEquals(SyncOutcome.AuthRequired, SyncEngine(gateway, store, serverUrl, "device-1").sync())
    }

    @Test
    fun protocolMismatchFailsWithoutSnapshot() = runTest {
        val gateway = FakeGateway(
            capabilities = caps().copy(protocol = 1),
            snapshot = snapshot(),
            pulls = emptyList(),
        )
        val store = FakeStore(null)

        val outcome = SyncEngine(gateway, store, serverUrl, "device-1").sync()

        assertTrue(outcome is SyncOutcome.Failed)
        assertEquals("sync.protocol_unsupported", (outcome as SyncOutcome.Failed).code)
        assertEquals(0, gateway.snapshotCalls)
        assertEquals(listOf("sync.protocol_unsupported"), store.errors)
    }

    @Test
    fun snapshotEpochMismatchFails() = runTest {
        val gateway = FakeGateway(
            capabilities = caps(),
            snapshot = snapshot(epoch = otherEpoch),
            pulls = emptyList(),
        )
        val store = FakeStore(null)

        val outcome = SyncEngine(gateway, store, serverUrl, "device-1").sync()

        assertEquals("sync.epoch_mismatch", (outcome as SyncOutcome.Failed).code)
        assertEquals(0, store.snapshots.size)
    }

    @Test
    fun legacyCapabilitiesEpochUsesSnapshotEpoch() = runTest {
        val gateway = FakeGateway(
            capabilities = caps().copy(epoch = "ready"),
            snapshot = snapshot(cursor = "5"),
            pulls = listOf({ page(nextCursor = "6", hasMore = false) }),
        )
        val store = FakeStore(null)

        val outcome = SyncEngine(gateway, store, serverUrl, "device-1").sync()

        assertTrue(outcome is SyncOutcome.Success)
        assertEquals(1, gateway.snapshotCalls)
        assertEquals(epoch, store.state?.epoch)
        assertEquals(listOf(epoch), gateway.pullEpochs)
    }

    @Test
    fun legacyCapabilitiesWithStoredEpochSkipsSnapshot() = runTest {
        val initial = LocalSyncState(serverUrl, epoch, "8", "snap-1", true, 0, null)
        val gateway = FakeGateway(
            capabilities = caps().copy(epoch = "ready"),
            snapshot = snapshot(cursor = "5"),
            pulls = listOf({ page(nextCursor = "9", hasMore = false) }),
        )
        val store = FakeStore(initial)

        val outcome = SyncEngine(gateway, store, serverUrl, "device-1").sync()

        assertTrue(outcome is SyncOutcome.Success)
        assertFalse((outcome as SyncOutcome.Success).usedSnapshot)
        assertEquals(0, gateway.snapshotCalls)
        assertEquals(listOf(epoch), gateway.pullEpochs)
    }

    @Test
    fun placeholderSnapshotEpochFailsWithEpochMissing() = runTest {
        val gateway = FakeGateway(
            capabilities = caps().copy(epoch = "ready"),
            snapshot = snapshot(epoch = "ready"),
            pulls = emptyList(),
        )
        val store = FakeStore(null)

        val outcome = SyncEngine(gateway, store, serverUrl, "device-1").sync()

        assertEquals("sync.epoch_missing", (outcome as SyncOutcome.Failed).code)
    }

    // -----------------------------------------------------------------------

    private fun caps() = SyncCapabilitiesDto(
        protocol = 2,
        minClientProtocol = 2,
        epoch = epoch,
        migrationState = "ready",
        migrationStateDetail = "v2",
    )

    private fun snapshot(cursor: String = "5", epoch: String = this.epoch): SnapshotDto = SnapshotDto(
        protocol = 2,
        snapshotId = "snap-1",
        epoch = epoch,
        cursor = cursor,
        items = listOf(SnapshotItemDto(kind = "task", key = "t1", serverRevision = 1)),
    )

    private fun page(nextCursor: String, hasMore: Boolean): SyncPageDto = SyncPageDto(
        protocol = 2,
        epoch = epoch,
        changes = listOf(
            SyncChangeDto(
                cursor = nextCursor,
                serverRevision = 2,
                kind = "task",
                key = "t1",
                deleted = false,
                payload = WireJson.json.parseToJsonElement(
                    """{"id":"t1","title":"x","notes":"","isCompleted":false,
                       "createdAtUtc":"2026-01-01T00:00:00Z","updatedAtUtc":"2026-01-02T00:00:00Z",
                       "revision":1,"completedAtUtc":null,"archivedAtUtc":null,"restoredAtUtc":null,
                       "attachments":[]}""",
                ),
            ),
        ),
        nextCursor = nextCursor,
        hasMore = hasMore,
    )

    private class FakeGateway(
        var capabilities: SyncCapabilitiesDto,
        private val snapshot: SnapshotDto?,
        pulls: List<suspend () -> SyncPageDto>,
    ) : SyncGateway {
        private val pulls = pulls.toMutableList()
        var capabilitiesFailure: Exception? = null
        var snapshotCalls = 0
        val pullCursors = mutableListOf<String>()
        val pullEpochs = mutableListOf<String>()

        override suspend fun capabilities(): SyncCapabilitiesDto {
            capabilitiesFailure?.let { throw it }
            return capabilities
        }

        override suspend fun createSnapshot(deviceId: String): SnapshotDto {
            snapshotCalls++
            return snapshot ?: error("snapshot fixture missing")
        }

        override suspend fun pull(
            deviceId: String,
            cursor: String,
            epoch: String,
            limit: Int,
        ): SyncPageDto {
            pullCursors += cursor
            pullEpochs += epoch
            val next = pulls.removeFirstOrNull() ?: error("unexpected pull")
            return next()
        }
    }

    private class FakePusher(outcomes: MutableList<PushOutcome>) : OutboxPusher {
        private val outcomes = outcomes
        var calls = 0

        override suspend fun push(): PushOutcome {
            calls++
            return outcomes.removeFirstOrNull() ?: PushOutcome.Done(0)
        }
    }

    private class FakeStore(initial: LocalSyncState?) : SyncStore {
        var state: LocalSyncState? = initial
        val snapshots = mutableListOf<SnapshotDto>()
        val pageCalls = mutableListOf<Pair<String, List<SyncChangeDto>>>()
        val errors = mutableListOf<String>()
        var syncedAt: Long? = null

        override suspend fun load(serverUrl: String): LocalSyncState? = state

        override suspend fun replaceFromSnapshot(
            serverUrl: String,
            snapshot: SnapshotDto,
            migrationState: String?,
            migrationStateDetail: String?,
        ): ApplyResult {
            snapshots += snapshot
            state = LocalSyncState(
                serverUrl = serverUrl,
                epoch = snapshot.epoch,
                cursor = snapshot.cursor,
                snapshotId = snapshot.snapshotId,
                bootstrapped = true,
                lastSyncedAtEpochMs = 0,
                lastErrorCode = null,
            )
            return ApplyResult(applied = snapshot.items.size, skipped = 0)
        }

        override suspend fun applyPage(
            serverUrl: String,
            epoch: String,
            nextCursor: String,
            changes: List<SyncChangeDto>,
            migrationState: String?,
            migrationStateDetail: String?,
        ): ApplyResult {
            pageCalls += nextCursor to changes
            val previous = state
            state = LocalSyncState(
                serverUrl = serverUrl,
                epoch = epoch,
                cursor = CursorTools.max(previous?.cursor, nextCursor) ?: nextCursor,
                snapshotId = previous?.snapshotId,
                bootstrapped = true,
                lastSyncedAtEpochMs = 0,
                lastErrorCode = null,
            )
            return ApplyResult(applied = changes.size, skipped = 0)
        }

        override suspend fun markSynced(serverUrl: String, atEpochMs: Long) {
            syncedAt = atEpochMs
        }

        override suspend fun recordError(serverUrl: String, code: String) {
            errors += code
        }
    }
}
