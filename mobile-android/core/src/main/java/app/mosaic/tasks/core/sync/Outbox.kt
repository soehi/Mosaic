package app.mosaic.tasks.core.sync

import app.mosaic.tasks.core.wire.ApiException
import app.mosaic.tasks.core.wire.SyncReceiptDto
import java.io.IOException
import kotlin.math.min
import kotlinx.coroutines.CancellationException

/** 一条待发送命令的只读视图，纯 Kotlin 便于单测。 */
data class PendingOperation(
    val id: Long,
    val operationId: String,
    val taskKey: String,
    val payloadJson: String?,
    val deleted: Boolean,
    val baseServerRevision: Long,
    val clientRevision: Long,
    val attempts: Int,
    val nextAttemptAtEpochMs: Long,
    val status: String,
    val conflictJson: String?,
)

/** outbox 的持久化边界；Room 实现见 `RoomOutboxStore`。 */
interface OutboxStore {
    suspend fun next(now: Long): PendingOperation?
    suspend fun markSending(op: PendingOperation)
    suspend fun complete(op: PendingOperation, receipt: SyncReceiptDto)

    suspend fun retryLater(
        op: PendingOperation,
        attempts: Int,
        nextAttemptAtEpochMs: Long,
        code: String?,
    )

    suspend fun markConflict(op: PendingOperation, conflictJson: String, code: String)
    suspend fun fail(op: PendingOperation, code: String)

    /** 全量重建后重设基线并换新 operationId；返回重排的条数。 */
    suspend fun rebaseAll(now: Long): Int
    suspend fun pendingCount(): Int

    /** 进程在发送途中断开时，把遗留的 sending 恢复为 pending。 */
    suspend fun recoverSending()
}

interface OutboxGateway {
    suspend fun push(commandJson: String): SyncReceiptDto
}

sealed interface PushOutcome {
    data class Done(val pushed: Int) : PushOutcome
    data object Blocked : PushOutcome
    data object NeedsRebase : PushOutcome
    data object AuthRequired : PushOutcome
    data class Offline(val message: String?) : PushOutcome
    data class Failed(val code: String, val message: String?) : PushOutcome
}

interface OutboxPusher {
    suspend fun push(): PushOutcome

    /**
     * 最近一次 [push] 因 409 `sync.conflict` 阻塞的任务键；没有冲突时为 null。
     *
     * 供同步引擎在冲突回执到达后、用户选择前对账该单项当前版本。
     */
    val lastConflictKey: String?
        get() = null
}

/**
 * 串行发送 outbox：一次只发队首一条，成功即删除并应用回执。
 * 网络错误按指数退避写回 `nextAttemptAtEpochMs`，进程重启后从 Room 恢复。
 */
class RoomOutboxPusher(
    private val store: OutboxStore,
    private val gateway: OutboxGateway,
    private val deviceId: String,
    private val clock: () -> Long = System::currentTimeMillis,
    private val maxOperations: Int = 200,
) : OutboxPusher {

    @Volatile
    override var lastConflictKey: String? = null
        private set

    override suspend fun push(): PushOutcome {
        lastConflictKey = null
        store.recoverSending()
        var pushed = 0
        while (pushed < maxOperations) {
            val op = store.next(clock()) ?: return PushOutcome.Done(pushed)
            store.markSending(op)
            val command = TaskCommands.commandJson(
                deviceId = deviceId,
                taskKey = op.taskKey,
                payloadJson = op.payloadJson,
                deleted = op.deleted,
                baseServerRevision = op.baseServerRevision,
                clientRevision = op.clientRevision,
                operationId = op.operationId,
            )
            try {
                val receipt = gateway.push(command)
                store.complete(op, receipt)
                pushed++
            } catch (e: CancellationException) {
                throw e
            } catch (e: ApiException) {
                when {
                    e.code == "sync.conflict" -> {
                        store.markConflict(op, e.details?.toString() ?: "{}", e.code)
                        lastConflictKey = op.taskKey
                        return PushOutcome.Blocked
                    }

                    e.code in REBASE_CODES -> return PushOutcome.NeedsRebase

                    e.isAuthFailure -> return PushOutcome.AuthRequired

                    e.status == 429 || e.status == 408 || e.status >= 500 -> {
                        val attempts = op.attempts + 1
                        store.retryLater(op, attempts, clock() + backoff(attempts), e.code)
                        return PushOutcome.Offline(e.serverMessage)
                    }

                    else -> {
                        store.fail(op, e.code)
                        return PushOutcome.Failed(e.code, e.serverMessage)
                    }
                }
            } catch (e: IOException) {
                val attempts = op.attempts + 1
                store.retryLater(op, attempts, clock() + backoff(attempts), null)
                return PushOutcome.Offline(e.message)
            }
        }
        return PushOutcome.Done(pushed)
    }

    companion object {
        private val REBASE_CODES = setOf("sync.epoch_floor_mismatch", "sync.cursor_invalid")
        private const val MAX_BACKOFF_MS = 60_000L

        fun backoff(attempts: Int): Long {
            val shift = min(attempts.coerceAtLeast(1), 6)
            return min(MAX_BACKOFF_MS, 1_000L shl shift)
        }
    }
}
