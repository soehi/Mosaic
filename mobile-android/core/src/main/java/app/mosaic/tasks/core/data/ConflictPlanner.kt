package app.mosaic.tasks.core.data

import app.mosaic.tasks.core.wire.ReceiptItemDto

/** 409 冲突的两个选择：以服务端为准，或保留本地意图并以服务端 revision 为基线重试。 */
sealed interface ConflictDecision {
    data object ApplyServer : ConflictDecision
    data class RebuildLocal(
        val baseServerRevision: Long,
        val serverDeleted: Boolean,
    ) : ConflictDecision
}

object ConflictPlanner {
    fun decide(useServer: Boolean, current: ReceiptItemDto?): ConflictDecision =
        if (useServer) {
            ConflictDecision.ApplyServer
        } else {
            ConflictDecision.RebuildLocal(
                baseServerRevision = current?.serverRevision ?: 0L,
                serverDeleted = current?.deleted == true,
            )
        }
}
