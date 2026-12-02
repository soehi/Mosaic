package app.mosaic.tasks.core.data

import app.mosaic.tasks.core.data.db.TaskEntity

/** 用户在任务详情/列表里能做的写操作。 */
sealed interface TaskAction {
    data class Edit(val title: String, val notes: String) : TaskAction
    data class SetCompleted(val completed: Boolean) : TaskAction
    data class SetArchived(val archived: Boolean) : TaskAction
    data object Delete : TaskAction
}

/**
 * 纯函数式本地变更：返回 null 表示这次操作没有产生新状态
 * （标题为空、重复完成/归档、已删除）。调用方据此避免重复入队，
 * 从根上保证“重复点击只产生一条命令”。
 */
object TaskMutations {
    fun apply(task: TaskEntity, action: TaskAction, nowIso: String): TaskEntity? {
        if (task.deleted) return null
        return when (action) {
            is TaskAction.Edit -> {
                val title = action.title.trim()
                if (title.isEmpty()) return null
                val notes = action.notes.trim()
                if (title == task.title && notes == task.notes) {
                    null
                } else {
                    task.copy(
                        title = title,
                        notes = notes,
                        updatedAtUtc = nowIso,
                        revision = task.revision + 1,
                    )
                }
            }

            is TaskAction.SetCompleted -> {
                if (task.isCompleted == action.completed) {
                    null
                } else {
                    task.copy(
                        isCompleted = action.completed,
                        completedAtUtc = if (action.completed) nowIso else null,
                        updatedAtUtc = nowIso,
                        revision = task.revision + 1,
                    )
                }
            }

            is TaskAction.SetArchived -> {
                val archived = task.archivedAtUtc != null
                if (archived == action.archived) {
                    null
                } else if (action.archived) {
                    task.copy(
                        archivedAtUtc = nowIso,
                        restoredAtUtc = null,
                        updatedAtUtc = nowIso,
                        revision = task.revision + 1,
                    )
                } else {
                    task.copy(
                        archivedAtUtc = null,
                        restoredAtUtc = nowIso,
                        updatedAtUtc = nowIso,
                        revision = task.revision + 1,
                    )
                }
            }

            TaskAction.Delete -> task.copy(deleted = true)
        }
    }
}
