package app.mosaic.tasks.core.sync

import app.mosaic.tasks.core.wire.SnapshotDto
import app.mosaic.tasks.core.wire.SyncCapabilitiesDto
import app.mosaic.tasks.core.wire.SyncChangeDto
import app.mosaic.tasks.core.wire.SyncPageDto

class SyncProtocolException(val code: String, message: String? = null) : Exception(message ?: code)

/** 远端同步能力，隔离网络实现以便纯 JVM 单测。 */
interface SyncGateway {
    suspend fun capabilities(): SyncCapabilitiesDto

    suspend fun createSnapshot(deviceId: String): SnapshotDto

    suspend fun pull(deviceId: String, cursor: String, epoch: String, limit: Int): SyncPageDto
}

data class LocalSyncState(
    val serverUrl: String,
    val epoch: String?,
    val cursor: String?,
    val snapshotId: String?,
    val bootstrapped: Boolean,
    val lastSyncedAtEpochMs: Long?,
    val lastErrorCode: String?,
)

data class ApplyResult(val applied: Int, val skipped: Int)

/** 本地同步落盘端口；Room 实现见 [app.mosaic.tasks.core.data.RoomSyncStore]。 */
interface SyncStore {
    suspend fun load(serverUrl: String): LocalSyncState?

    suspend fun replaceFromSnapshot(
        serverUrl: String,
        snapshot: SnapshotDto,
        migrationState: String?,
        migrationStateDetail: String?,
    ): ApplyResult

    suspend fun applyPage(
        serverUrl: String,
        epoch: String,
        nextCursor: String,
        changes: List<SyncChangeDto>,
        migrationState: String?,
        migrationStateDetail: String?,
    ): ApplyResult

    suspend fun markSynced(serverUrl: String, atEpochMs: Long)

    suspend fun recordError(serverUrl: String, code: String)
}

sealed interface SyncOutcome {
    data class Success(
        val applied: Int,
        val skipped: Int,
        val pages: Int,
        val usedSnapshot: Boolean,
        val truncated: Boolean = false,
        val pushed: Int = 0,
    ) : SyncOutcome

    data object AuthRequired : SyncOutcome

    data class Offline(val message: String?) : SyncOutcome

    data class Failed(val code: String, val message: String?) : SyncOutcome
}
