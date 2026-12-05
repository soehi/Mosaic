package app.mosaic.tasks.core.sync

import app.mosaic.tasks.core.wire.SnapshotDto
import app.mosaic.tasks.core.wire.SyncCapabilitiesDto
import app.mosaic.tasks.core.wire.SyncChangeDto
import app.mosaic.tasks.core.wire.SyncPageDto
import kotlinx.serialization.json.JsonElement

class SyncProtocolException(val code: String, message: String? = null) : Exception(message ?: code)

/** 单项对账读到的服务端当前项；已与 wire DTO 解耦，便于纯 JVM 单测。 */
data class ServerItem(
    val kind: String,
    val key: String,
    val serverRevision: Long,
    val deleted: Boolean,
    val payload: JsonElement?,
    val epoch: String,
)

/** 远端同步能力，隔离网络实现以便纯 JVM 单测。 */
interface SyncGateway {
    suspend fun capabilities(): SyncCapabilitiesDto

    suspend fun createSnapshot(deviceId: String): SnapshotDto

    suspend fun pull(deviceId: String, cursor: String, epoch: String, limit: Int): SyncPageDto

    /** `GET /v1/sync/items/{kind}/{key}`：单项对账读取服务端当前项。 */
    suspend fun currentItem(kind: String, key: String): ServerItem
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

    /**
     * 单项对账落盘：把服务端当前项当一条增量变更写入，游标取本地现值不推进。
     *
     * 默认实现复用 [applyPage]，由 Room 实现内置的 outbox 保护决定结果：
     * - 同任务存在 pending/sending/conflict 行时跳过（`skipped++`），本地意图保留；
     * - `deleted=true` 时走墓碑分支，不复活本地任务；
     * - 无待发意图时用服务端当前 revision 覆盖投影。
     *
     * 默认游标不推进，避免单项校正把后续增量拉取范围带偏。
     */
    suspend fun applyReconciledItem(
        serverUrl: String,
        epoch: String,
        change: SyncChangeDto,
        migrationState: String?,
        migrationStateDetail: String?,
    ): ApplyResult {
        val cursor = load(serverUrl)?.cursor ?: "0"
        return applyPage(serverUrl, epoch, cursor, listOf(change), migrationState, migrationStateDetail)
    }
}

/**
 * 单项对账结果。触发场景：409 冲突回执后用户选择前刷新服务端当前版本，
 * 或恢复流程进入前校正某一项的投影；不参与每轮同步的全量拉取。
 */
sealed interface ItemReconcileOutcome {
    /**
     * 已读取服务端当前项。`serverRevision/deleted/epoch` 是服务端事实；
     * [applied] 是写入投影的条数，[skipped] 是本地待发意图拦下的条数。
     */
    data class Reconciled(
        val kind: String,
        val key: String,
        val serverRevision: Long,
        val deleted: Boolean,
        val epoch: String,
        val applied: Int,
        val skipped: Int,
    ) : ItemReconcileOutcome {
        /** 本地有 pending/sending outbox，服务端项没有覆盖本地投影，冲突留给 UI 处理。 */
        val localIntentKept: Boolean get() = skipped > 0
    }

    /** 服务端报告该项从未存在（404 `sync.item_not_found`），本地保持原样。 */
    data class NotFound(val kind: String, val key: String) : ItemReconcileOutcome

    /** 对账期间 epoch 与基线不一致，交给下一轮快照重建。 */
    data class EpochMismatch(val expected: String, val actual: String) : ItemReconcileOutcome

    /** 协议、会话、网络或前置基线不可用；outbox 与投影都不变。 */
    data class Unavailable(val code: String, val message: String?) : ItemReconcileOutcome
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
