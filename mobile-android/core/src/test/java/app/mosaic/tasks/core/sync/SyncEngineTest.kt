package app.mosaic.tasks.core.sync

import app.mosaic.tasks.core.auth.SessionExpiredException
import app.mosaic.tasks.core.util.CursorTools
import app.mosaic.tasks.core.wire.ApiException
import app.mosaic.tasks.core.wire.ItemLookupDto
import app.mosaic.tasks.core.wire.SnapshotDto
import app.mosaic.tasks.core.wire.SnapshotItemDto
import app.mosaic.tasks.core.wire.SyncCapabilitiesDto
import app.mosaic.tasks.core.wire.SyncChangeDto
import app.mosaic.tasks.core.wire.SyncPageDto
import app.mosaic.tasks.core.wire.WireJson
import kotlinx.coroutines.test.runTest
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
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
    // 单项对账：顶层版本 / 已删除项 / 存在 outbox 的项
    // -----------------------------------------------------------------------

    @Test
    fun reconcileAppliesServerCurrentRevisionWithoutMovingCursor() = runTest {
        val initial = LocalSyncState(serverUrl, epoch, "8", "snap-1", true, 0, null)
        val gateway = FakeGateway(capabilities = caps(), snapshot = null, pulls = emptyList())
            .also { it.item = serverItem(revision = 12, title = "服务端当前") }
        val store = FakeStore(initial)

        val outcome = SyncEngine(gateway, store, serverUrl, "device-1").reconcile("task", "t1")

        val reconciled = outcome as ItemReconcileOutcome.Reconciled
        assertEquals("task", reconciled.kind)
        assertEquals("t1", reconciled.key)
        assertEquals(12L, reconciled.serverRevision)
        assertFalse(reconciled.deleted)
        assertEquals(1, reconciled.applied)
        assertFalse(reconciled.localIntentKept)
        assertEquals(listOf("task/t1"), gateway.itemCalls)

        val change = store.reconciled.single()
        assertEquals(12L, change.serverRevision)
        assertEquals(epoch, change.epoch)
        assertEquals("8", change.cursor)
        assertEquals(epoch, store.reconcileEpochs.single())
        assertEquals("ready", store.reconcileMigrationStates.single())
        assertTrue(store.projections.getValue("t1").contains("服务端当前"))
        // 单项校正不改同步游标。
        assertEquals("8", store.state?.cursor)
    }

    @Test
    fun reconcileDeletedItemUsesTombstoneWithoutResurrecting() = runTest {
        val initial = LocalSyncState(serverUrl, epoch, "8", "snap-1", true, 0, null)
        val gateway = FakeGateway(capabilities = caps(), snapshot = null, pulls = emptyList())
            .also { it.item = serverItem(revision = 9, deleted = true) }
        val store = FakeStore(initial)
        store.projections["t1"] = "删除前的内容"

        val outcome = SyncEngine(gateway, store, serverUrl, "device-1").reconcile("task", "t1")

        val reconciled = outcome as ItemReconcileOutcome.Reconciled
        assertTrue(reconciled.deleted)
        assertEquals(9L, reconciled.serverRevision)
        assertFalse(reconciled.localIntentKept)
        val change = store.reconciled.single()
        assertTrue(change.deleted)
        assertNull(change.payload)
        // 墓碑只删除投影，不会把已删除任务复活。
        assertFalse(store.projections.containsKey("t1"))
    }

    @Test
    fun reconcileKeepsPendingOutboxIntent() = runTest {
        val initial = LocalSyncState(serverUrl, epoch, "8", "snap-1", true, 0, null)
        val gateway = FakeGateway(capabilities = caps(), snapshot = null, pulls = emptyList())
            .also { it.item = serverItem(revision = 12, title = "服务端新值") }
        val store = FakeStore(initial)
        store.projections["t1"] = "本地待发送"
        store.pendingOutboxKeys += "t1"

        val outcome = SyncEngine(gateway, store, serverUrl, "device-1").reconcile("task", "t1")

        val reconciled = outcome as ItemReconcileOutcome.Reconciled
        assertTrue(reconciled.localIntentKept)
        assertEquals(0, reconciled.applied)
        assertEquals(1, reconciled.skipped)
        // 服务端项没有覆盖本地待发意图，冲突留给 UI 处理。
        assertEquals("本地待发送", store.projections["t1"])
        assertTrue("t1" in store.pendingOutboxKeys)
    }

    @Test
    fun reconcileNotFoundLeavesLocalUntouched() = runTest {
        val initial = LocalSyncState(serverUrl, epoch, "8", "snap-1", true, 0, null)
        val gateway = FakeGateway(capabilities = caps(), snapshot = null, pulls = emptyList())
            .also { it.itemFailure = ApiException(404, "sync.item_not_found", "项目从未存在。") }
        val store = FakeStore(initial)
        store.projections["t1"] = "本地新建未发送"

        val outcome = SyncEngine(gateway, store, serverUrl, "device-1").reconcile("task", "t1")

        assertEquals(ItemReconcileOutcome.NotFound("task", "t1"), outcome)
        assertTrue(store.reconciled.isEmpty())
        assertEquals("本地新建未发送", store.projections["t1"])
    }

    @Test
    fun reconcileEpochDriftDoesNotWrite() = runTest {
        val initial = LocalSyncState(serverUrl, otherEpoch, "8", "snap-1", true, 0, null)
        val gateway = FakeGateway(capabilities = caps(), snapshot = null, pulls = emptyList())
            .also { it.item = serverItem(revision = 12) }
        val store = FakeStore(initial)

        val outcome = SyncEngine(gateway, store, serverUrl, "device-1").reconcile("task", "t1")

        assertEquals(ItemReconcileOutcome.EpochMismatch(expected = epoch, actual = otherEpoch), outcome)
        assertTrue(gateway.itemCalls.isEmpty())
        assertTrue(store.reconciled.isEmpty())
    }

    @Test
    fun syncReconcilesConflictedItemRightAfterBlockedReceipt() = runTest {
        val initial = LocalSyncState(serverUrl, epoch, "8", "snap-1", true, 0, null)
        val gateway = FakeGateway(
            capabilities = caps(),
            snapshot = null,
            pulls = listOf({ page("9", hasMore = false) }),
        ).also { it.item = serverItem(revision = 12, title = "服务端当前") }
        val store = FakeStore(initial)
        val pusher = FakePusher(mutableListOf(PushOutcome.Blocked)).also { it.lastConflictKey = "t1" }
        val conflicts = mutableListOf<String>()
        lateinit var engine: SyncEngine

        engine = SyncEngine(
            gateway = gateway,
            store = store,
            serverUrl = serverUrl,
            deviceId = "device-1",
            outbox = pusher,
            onConflict = { kind, key ->
                conflicts += "$kind/$key"
                engine.reconcile(kind, key)
            },
        )
        val outcome = engine.sync()

        assertTrue(outcome is SyncOutcome.Success)
        assertEquals(1, pusher.calls)
        // 冲突回执（Blocked）之后、本轮同步继续拉取之前，对账被触发一次。
        assertEquals(listOf("task/t1"), conflicts)
        assertEquals(listOf("task/t1"), gateway.itemCalls)
        assertEquals(1, store.reconciled.size)
    }

    @Test
    fun reconcileSurfacesStoreEpochDriftWithoutProjectionChange() = runTest {
        val initial = LocalSyncState(serverUrl, epoch, "8", "snap-1", true, 0, null)
        val gateway = FakeGateway(capabilities = caps(), snapshot = null, pulls = emptyList())
            .also { it.item = serverItem(revision = 12) }
        val store = FakeStore(initial).also { it.forcedEpochMismatch = otherEpoch }
        store.projections["t1"] = "本地旧投影"

        val outcome = SyncEngine(gateway, store, serverUrl, "device-1").reconcile("task", "t1")

        assertEquals(ItemReconcileOutcome.EpochMismatch(epoch, otherEpoch), outcome)
        assertEquals("本地旧投影", store.projections["t1"])
    }

    /** `GET /v1/sync/items/{kind}/{key}` 的顶层信封：`{ item, epoch }`。 */
    @Test
    fun itemLookupParsesServerEnvelope() {
        val lookup = WireJson.json.decodeFromString<ItemLookupDto>(
            """{"item":{"kind":"task","key":"t1","serverRevision":7,"deleted":false,"payload":{"id":"t1","title":"服务端当前"},"attachments":[]},"epoch":"0123456789abcdef0123456789abcdef"}""",
        )

        assertEquals("task", lookup.item?.kind)
        assertEquals(7L, lookup.item?.serverRevision)
        assertFalse(lookup.item?.deleted ?: true)
        assertEquals("0123456789abcdef0123456789abcdef", lookup.epoch)
        assertEquals("服务端当前", lookup.item?.payload?.jsonObject?.get("title")?.jsonPrimitive?.content)
    }

    // -----------------------------------------------------------------------

    private fun serverItem(
        revision: Long,
        title: String = "x",
        deleted: Boolean = false,
    ): ServerItem = ServerItem(
        kind = "task",
        key = "t1",
        serverRevision = revision,
        deleted = deleted,
        payload = WireJson.json.parseToJsonElement(
            """{"id":"t1","title":"$title","notes":"","isCompleted":false,
               "createdAtUtc":"2026-01-01T00:00:00Z","updatedAtUtc":"2026-01-02T00:00:00Z",
               "revision":$revision,"completedAtUtc":null,"archivedAtUtc":null,"restoredAtUtc":null,
               "attachments":[]}""",
        ),
        epoch = epoch,
    )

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
        var item: ServerItem? = null
        var itemFailure: Exception? = null
        val itemCalls = mutableListOf<String>()
        var serverState: SyncServerState? = null
        var stateFailure: Exception? = null
        var stateCalls = 0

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

        override suspend fun currentItem(kind: String, key: String): ServerItem {
            itemCalls += "$kind/$key"
            itemFailure?.let { throw it }
            return item ?: error("item fixture missing")
        }

        override suspend fun getState(): SyncServerState {
            stateCalls++
            stateFailure?.let { throw it }
            return serverState ?: error("state fixture missing")
        }
    }

    private class FakePusher(outcomes: MutableList<PushOutcome>) : OutboxPusher {
        private val outcomes = outcomes
        var calls = 0

        override var lastConflictKey: String? = null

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
        // 单项对账：投影与“该任务存在 pending/sending outbox”的标记，
        // 行为对齐 RoomSyncStore.applyPage 的 outbox 保护与墓碑分支。
        val reconciled = mutableListOf<SyncChangeDto>()
        val reconcileEpochs = mutableListOf<String>()
        val reconcileMigrationStates = mutableListOf<String?>()
        val projections = mutableMapOf<String, String>()
        val pendingOutboxKeys = mutableSetOf<String>()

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

        var forcedEpochMismatch: String? = null

        override suspend fun applyReconciledItem(
            serverUrl: String,
            epoch: String,
            change: SyncChangeDto,
            migrationState: String?,
            migrationStateDetail: String?,
        ): ReconcileApplyResult {
            reconciled += change
            reconcileEpochs += epoch
            reconcileMigrationStates += migrationState
            forcedEpochMismatch?.let { return ReconcileApplyResult.EpochMismatch(epoch, it) }
            if (change.key in pendingOutboxKeys) {
                return ReconcileApplyResult.Applied(applied = 0, skipped = 1)
            }
            if (change.deleted) {
                projections.remove(change.key)
                return ReconcileApplyResult.Applied(applied = 0, skipped = 0)
            }
            projections[change.key] = change.payload?.toString().orEmpty()
            return ReconcileApplyResult.Applied(applied = 1, skipped = 0)
        }

        override suspend fun markSynced(serverUrl: String, atEpochMs: Long) {
            syncedAt = atEpochMs
        }

        override suspend fun recordError(serverUrl: String, code: String) {
            errors += code
        }
    }
}
