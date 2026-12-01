package app.mosaic.tasks.core.model

/** 任务列表的三个只读分区，语义与 v2 payload 字段一致。 */
enum class TaskScope {
    PENDING,
    COMPLETED,
    ARCHIVED;

    fun matches(isCompleted: Boolean, archivedAtUtc: String?): Boolean = when (this) {
        PENDING -> !isCompleted && archivedAtUtc == null
        COMPLETED -> isCompleted && archivedAtUtc == null
        ARCHIVED -> archivedAtUtc != null
    }
}
