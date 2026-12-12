package app.mosaic.tasks.ui.tasks

import app.mosaic.tasks.core.data.db.TaskEntity
import app.mosaic.tasks.core.model.TaskScope
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update

/**
 * 详情页内联编辑草稿。`taskKey` 一并保存，界面用
 * `rememberSaveable(taskKey, saver = ...)` 让旋转/进程重建后草稿仍在，
 * 切换到别的任务时由输入键重置。
 */
internal data class InlineTaskDraft(
    val taskKey: String,
    val title: String,
    val notes: String,
) {
    /** 标题去除首尾空白后为空时禁用保存，与 [app.mosaic.tasks.core.data.TaskMutations] 一致。 */
    val canSave: Boolean get() = title.isNotBlank()

    fun toSaved(): List<String> = listOf(taskKey, title, notes)

    companion object {
        /** 进入编辑态或取消编辑时都从这里取原值。 */
        fun forTask(task: TaskEntity): InlineTaskDraft =
            InlineTaskDraft(task.key, task.title, task.notes)

        fun fromSaved(saved: List<String>): InlineTaskDraft = InlineTaskDraft(
            taskKey = saved.getOrElse(0) { "" },
            title = saved.getOrElse(1) { "" },
            notes = saved.getOrElse(2) { "" },
        )
    }
}

/**
 * 详情与列表共用的内存乐观完成状态（taskKey → completed）。
 *
 * 只影响界面投影，不写设置或数据库；[begin] 返回的序号保证同一任务并发点击时
 * 只有最后一次意图能触发失败回滚，旧写入结果不会覆盖新意图。
 * 成功后不立即移除，而是等 Room Flow 给出相同的权威值后由 [confirm] 清除，
 * 避免从乐观值闪回旧实体。
 */
internal class OptimisticCompletions {
    data class Token(val taskKey: String, val sequence: Long, val completed: Boolean)

    private val _values = MutableStateFlow<Map<String, Boolean>>(emptyMap())
    val values: StateFlow<Map<String, Boolean>> = _values.asStateFlow()

    private val latestSequence = mutableMapOf<String, Long>()
    private var nextSequence = 0L

    /** 点击后立即登记意图并翻转界面。 */
    fun begin(taskKey: String, completed: Boolean): Token {
        val token = Token(taskKey, ++nextSequence, completed)
        latestSequence[taskKey] = token.sequence
        _values.update { it + (taskKey to completed) }
        return token
    }

    fun isLatest(token: Token): Boolean = latestSequence[token.taskKey] == token.sequence

    /** 写入失败：仅当该意图仍是最新时回滚到数据库状态，被后续点击取代的失败直接忽略。 */
    fun fail(token: Token): Boolean {
        if (!isLatest(token)) return false
        clear(token.taskKey)
        return true
    }

    /** Room 已给出权威值：与乐观值一致时才移除，写入落库前的旧值不会引起闪回。 */
    fun confirm(taskKey: String, completed: Boolean) {
        if (_values.value[taskKey] != completed) return
        clear(taskKey)
    }

    fun clear(taskKey: String) {
        latestSequence.remove(taskKey)
        if (taskKey in _values.value) {
            _values.update { it - taskKey }
        }
    }

    /** scope 切换只清界面投影；保留序号，已排队的最后意图仍会落库。 */
    fun clearAll() {
        if (_values.value.isNotEmpty()) {
            _values.value = emptyMap()
        }
    }

    /**
     * 任务删除/归档或已不在当前数据源时清理对应值。
     * 序号保留：正在排队/写入的意图不能被误判为旧值而整笔跳过。
     */
    fun retain(taskKeys: Set<String>) {
        val stale = _values.value.keys - taskKeys
        if (stale.isEmpty()) return
        _values.update { it - stale }
    }
}

/** 详情页标题/备注的乐观投影值；标题已按保存规则 trim。 */
internal data class TaskEdit(val title: String, val notes: String)

/**
 * 内联编辑的内存乐观层（taskKey → [TaskEdit]）。
 *
 * 保存时先登记意图，详情内容立即显示新值；本地写入成功后不主动移除，
 * 等 Room Flow 给出相同值后由 [confirm] 清除，避免闪回旧实体。
 * 写入失败由 [fail] 回滚；任务删除/归档或 taskKey 变化时由 [clear] 清理。
 */
internal class OptimisticEdits {
    data class Token(val taskKey: String, val sequence: Long, val edit: TaskEdit)

    private val _values = MutableStateFlow<Map<String, TaskEdit>>(emptyMap())
    val values: StateFlow<Map<String, TaskEdit>> = _values.asStateFlow()

    private val latestSequence = mutableMapOf<String, Long>()
    private var nextSequence = 0L

    fun begin(taskKey: String, title: String, notes: String): Token {
        val token = Token(taskKey, ++nextSequence, TaskEdit(title, notes))
        latestSequence[taskKey] = token.sequence
        _values.update { it + (taskKey to token.edit) }
        return token
    }

    fun isLatest(token: Token): Boolean = latestSequence[token.taskKey] == token.sequence

    /** 写入失败：仅当该意图仍是最新时回滚，已被后续保存取代的失败直接忽略。 */
    fun fail(token: Token): Boolean {
        if (!isLatest(token)) return false
        clear(token.taskKey)
        return true
    }

    /** Room 已给出权威值：与乐观值一致时才移除，落库前的旧值不会引起闪回。 */
    fun confirm(taskKey: String, title: String, notes: String) {
        if (_values.value[taskKey] != TaskEdit(title, notes)) return
        clear(taskKey)
    }

    fun clear(taskKey: String) {
        latestSequence.remove(taskKey)
        if (taskKey in _values.value) {
            _values.update { it - taskKey }
        }
    }
}

/** 详情页投影：标题与备注用乐观值，成功后由 Room 实体接管。 */
internal fun TaskEntity.withOptimisticEdit(edit: TaskEdit?): TaskEntity {
    if (edit == null || (edit.title == title && edit.notes == notes)) return this
    return copy(title = edit.title, notes = edit.notes)
}

/** 详情页投影：完成时间随乐观状态同步，成功后由 Room 实体接管。 */
internal fun TaskEntity.withOptimisticCompletion(completed: Boolean?): TaskEntity {
    if (completed == null || completed == isCompleted) return this
    return copy(
        isCompleted = completed,
        completedAtUtc = if (completed) completedAtUtc else null,
    )
}

/**
 * 列表投影：乐观完成值参与 scope 过滤，未完成列表点完成后该行立即消失；
 * 写入失败时调用方移除乐观值，行按数据库状态恢复。
 */
internal fun projectTasks(
    tasks: List<TaskEntity>,
    scope: TaskScope,
    optimistic: Map<String, Boolean>,
): List<TaskEntity> = tasks.mapNotNull { task ->
    val completed = optimistic[task.key] ?: task.isCompleted
    if (scope.matches(completed, task.archivedAtUtc)) {
        task.withOptimisticCompletion(completed)
    } else {
        null
    }
}
