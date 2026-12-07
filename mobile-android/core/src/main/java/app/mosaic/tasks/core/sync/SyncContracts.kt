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

/**
 * `GET /v1/sync/state` 的轻量状态标记（服务端 N24）。
 *
 * 只含协议版本、epoch、游标与最后变更时间，不含任何任务/附件内容。
 * 新账号由服务端返回 `epoch=""`、`cursor="0"`、`lastChangeAtUtc=null`。
 * 本端把 `cursor` 解析成 [Long]；非十进制整数的响应按协议错误处理。
 */
data class SyncServerState(
    val protocol: Int,
    val epoch: String,
    val cursor: Long,
    val lastChangeAtUtc: String?,
)

/** 远端同步能力，隔离网络实现以便纯 JVM 单测。 */
interface SyncGateway {
    suspend fun capabilities(): SyncCapabilitiesDto

    suspend fun createSnapshot(deviceId: String): SnapshotDto

    suspend fun pull(deviceId: String, cursor: String, epoch: String, limit: Int): SyncPageDto

    /** `GET /v1/sync/items/{kind}/{key}`：单项对账读取服务端当前项。 */
    suspend fun currentItem(kind: String, key: String): ServerItem

    /**
     * `GET /v1/sync/state`：读取服务端轻量状态标记。
     *
     * 401 交由 [SessionManager] 的既有失效/刷新处理；网络失败抛出可重试错误，
     * 由调用方按现有退避重试，不产生用户可见错误。
     */
    suspend fun getState(): SyncServerState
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
     * 单项对账落盘：把服务端当前项当一条增量变更写入，游标与 epoch 都不推进。
     *
     * 落盘前必须重新读取本地基线 epoch：调用方持有的 epoch 是取数前读到的，读取服务端
     * 当前项期间可能已被另一轮同步重建为新基线（TOCTOU）。不一致时不得写投影，返回
     * [ReconcileApplyResult.EpochMismatch] 交给下一轮快照重建。
     *
     * Room 实现在同一事务内完成“读基线 → 比较 → 写投影”，见 `RoomSyncStore`。
     * 默认实现只做非事务性复核，无法提供同样的原子性。
     *
     * 单项变更的落盘规则与 [applyPage] 一致：
     * - 同任务存在 pending/sending/conflict 行时跳过（`skipped++`），本地意图保留；
     * - `deleted=true` 时走墓碑分支，不复活本地任务；
     * - 对账项 revision 低于本地 `serverRevision` 时跳过，不用旧值覆盖新投影；
     * - 无待发意图且 revision 不旧时用服务端当前值覆盖投影。
     */
    suspend fun applyReconciledItem(
        serverUrl: String,
        epoch: String,
        change: SyncChangeDto,
        migrationState: String?,
        migrationStateDetail: String?,
    ): ReconcileApplyResult {
        val state = load(serverUrl)
        val currentEpoch = state?.epoch?.takeIf { it.isNotBlank() }
        if (state == null || !state.bootstrapped || currentEpoch != epoch) {
            return ReconcileApplyResult.EpochMismatch(epoch, currentEpoch)
        }
        val result = applyPage(serverUrl, epoch, state.cursor ?: "0", listOf(change), migrationState, migrationStateDetail)
        return ReconcileApplyResult.Applied(result.applied, result.skipped)
    }
}

/** 单项对账落盘结果。 */
sealed interface ReconcileApplyResult {
    /** 已按对账规则处理：`skipped` 表示本地待发意图或更旧的 revision 拦下了写入。 */
    data class Applied(val applied: Int, val skipped: Int) : ReconcileApplyResult

    /** 事务内读到的基线 epoch 与取数前不一致，未写投影、未改同步基线。 */
    data class EpochMismatch(val expectedEpoch: String, val actualEpoch: String?) : ReconcileApplyResult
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
