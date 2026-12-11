package app.mosaic.tasks.ui.tasks

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import app.mosaic.tasks.AccountCache
import app.mosaic.tasks.AppContainer
import app.mosaic.tasks.core.auth.SessionState
import app.mosaic.tasks.core.auth.isLocal
import app.mosaic.tasks.core.data.TaskSortOrder
import app.mosaic.tasks.core.data.db.OutboxEntity
import app.mosaic.tasks.core.data.db.SyncStateEntity
import app.mosaic.tasks.core.data.db.TaskEntity
import app.mosaic.tasks.core.model.TaskScope
import app.mosaic.tasks.ui.ErrorMessages
import app.mosaic.tasks.ui.UiMessage
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.flatMapLatest
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.launch

@OptIn(ExperimentalCoroutinesApi::class)
class TasksViewModel(
    private val container: AppContainer,
    private val cache: AccountCache,
) : ViewModel() {
    private val scope = MutableStateFlow(TaskScope.PENDING)
    private val query = MutableStateFlow("")
    private val _sortOrder = MutableStateFlow(TaskSortOrder.UPDATED)

    val selectedScope: StateFlow<TaskScope> = scope
    val searchQuery: StateFlow<String> = query
    val sortOrder: StateFlow<TaskSortOrder> = _sortOrder

    /** 本机（离线）账户：界面隐藏同步入口/失败提示，CRUD 只写本地库。 */
    val isLocal: Boolean = cache.account.isLocal

    /** 列表圈圈的乐观完成层（taskKey → completed），只参与投影，不写设置/数据库。 */
    private val optimisticCompleted = OptimisticCompletions()

    private val completionWrites = TaskCompletionQueue(
        tracker = optimisticCompleted,
        writer = TaskCompletionWriter { key, completed -> cache.writer.setCompleted(key, completed) },
        onApplied = {
            container.refreshTaskWidget()
            refresh()
        },
        onFailure = { _message.value = ErrorMessages.of(it) },
        scope = viewModelScope,
    )

    private data class TaskListRequest(
        val scope: TaskScope,
        val query: String,
        val sortOrder: TaskSortOrder,
        val optimistic: Map<String, Boolean>,
    )

    val tasks: StateFlow<List<TaskEntity>> = combine(
        scope,
        query,
        _sortOrder,
        optimisticCompleted.values,
    ) { selected, search, order, overlay ->
        TaskListRequest(selected, search, order, overlay)
    }.flatMapLatest { request ->
        cache.repository.observeTasks(request.scope, request.query, request.sortOrder)
            .map { raw ->
                // 任务删除/归档或被写入移出当前分区后，清理对应乐观条目；
                // 投影仍使用本次快照，下一次 combine 会带上裁剪后的 map。
                optimisticCompleted.retain(raw.mapTo(mutableSetOf()) { it.key })
                projectTasks(raw, request.scope, request.optimistic)
            }
    }.stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), emptyList())

    val syncState: StateFlow<SyncStateEntity?> = cache.repository.observeSyncState()
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), null)

    val sessionState: StateFlow<SessionState> = container.session.state

    val syncing: StateFlow<Boolean> = cache.syncRunner.running

    val outbox: StateFlow<List<OutboxEntity>> = cache.repository.observeOutbox()
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), emptyList())

    val conflict: StateFlow<OutboxEntity?> = cache.repository.observeConflict()
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), null)

    private val _syncError = MutableStateFlow<UiMessage?>(null)
    val syncError: StateFlow<UiMessage?> = _syncError

    /** 乐观完成写入失败时的一次性提示，本机模式也走 Snackbar。 */
    private val _message = MutableStateFlow<UiMessage?>(null)
    val message: StateFlow<UiMessage?> = _message

    fun consumeMessage() {
        _message.value = null
    }

    /** 新建成功后自增，界面据此把列表滚回顶部，避免新行被列表锚点顶到视口外。 */
    private val _scrollToTop = MutableStateFlow(0)
    val scrollToTop: StateFlow<Int> = _scrollToTop

    init {
        viewModelScope.launch {
            _sortOrder.value = cache.repository.loadSortOrder()
        }
        if (container.session.state.value is SessionState.Active) {
            refresh()
        }
    }

    /** 会话（含本机模式）与当前缓存账号一致时才展示 outbox/冲突；本机模式 outbox 恒为空。 */
    fun isCurrentAccount(session: SessionState): Boolean = when (session) {
        is SessionState.Active -> session.identity.account == cache.account
        is SessionState.Local -> session.identity.account == cache.account
        else -> false
    }

    fun selectScope(value: TaskScope) {
        if (scope.value == value) return
        // scope 切换后分区内容不同，旧分区的乐观意图不再适用。
        optimisticCompleted.clearAll()
        scope.value = value
    }

    fun setQuery(value: String) {
        query.value = value
    }

    /** 在「按更新时间」与「按标题」之间切换，切换后列表立即重排并持久化选择。 */
    fun toggleSortOrder() {
        setSortOrder(
            if (_sortOrder.value == TaskSortOrder.UPDATED) TaskSortOrder.TITLE else TaskSortOrder.UPDATED,
        )
    }

    fun setSortOrder(value: TaskSortOrder) {
        if (_sortOrder.value == value) return
        _sortOrder.value = value
        viewModelScope.launch { cache.repository.saveSortOrder(value) }
    }

    fun refresh() {
        // 本机模式与服务端会话之外的任何状态都不得触发同步（含 syncRunner.run）。
        if (container.session.state.value !is SessionState.Active) return
        viewModelScope.launch {
            _syncError.value = null
            val outcome = cache.syncRunner.run()
            _syncError.value = ErrorMessages.ofSync(outcome)
            container.refreshTaskWidget()
        }
    }

    /** 新建任务：本地立即出现，命令进入 outbox 后按序发送。 */
    fun create(title: String, notes: String) {
        viewModelScope.launch {
            if (cache.writer.create(title, notes) != null) {
                _scrollToTop.value += 1
            }
            container.refreshTaskWidget()
            refresh()
        }
    }

    /**
     * 列表行圆圈：先翻转该行并按 scope 移出/移入，再后台写入 Room 与 outbox。
     * 本机模式与离线同样即时；失败时移除乐观值让该行恢复并 Snackbar 提示。
     */
    fun setCompleted(taskKey: String, completed: Boolean) {
        completionWrites.submit(taskKey, completed)
    }

    fun resolveConflict(operationId: String, useServer: Boolean) {
        viewModelScope.launch {
            cache.writer.resolveConflict(operationId, useServer)
            container.refreshTaskWidget()
            refresh()
        }
    }
}
