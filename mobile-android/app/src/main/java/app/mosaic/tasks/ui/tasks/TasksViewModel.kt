package app.mosaic.tasks.ui.tasks

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import app.mosaic.tasks.AccountCache
import app.mosaic.tasks.AppContainer
import app.mosaic.tasks.core.auth.SessionState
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
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.launch

@OptIn(ExperimentalCoroutinesApi::class)
class TasksViewModel(
    private val container: AppContainer,
    private val cache: AccountCache,
) : ViewModel() {
    private val scope = MutableStateFlow(TaskScope.PENDING)
    private val query = MutableStateFlow("")

    val selectedScope: StateFlow<TaskScope> = scope
    val searchQuery: StateFlow<String> = query

    val tasks: StateFlow<List<TaskEntity>> = combine(scope, query) { selected, search ->
        selected to search
    }.flatMapLatest { (selected, search) ->
        cache.repository.observeTasks(selected, search)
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

    /** 新建成功后自增，界面据此把列表滚回顶部，避免新行被列表锚点顶到视口外。 */
    private val _scrollToTop = MutableStateFlow(0)
    val scrollToTop: StateFlow<Int> = _scrollToTop

    init {
        if (container.session.state.value is SessionState.Active) {
            refresh()
        }
    }

    fun isCurrentAccount(session: SessionState): Boolean =
        (session as? SessionState.Active)?.identity?.account == cache.account

    fun selectScope(value: TaskScope) {
        scope.value = value
    }

    fun setQuery(value: String) {
        query.value = value
    }

    fun refresh() {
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
     * 列表行圆圈：只翻转完成状态，不进入详情。本地先落库（列表立即按 scope 移入已完成/待办），
     * 命令进 outbox 后按既有顺序同步，离线时留待恢复网络补发。
     */
    fun setCompleted(taskKey: String, completed: Boolean) {
        viewModelScope.launch {
            if (!cache.writer.setCompleted(taskKey, completed)) return@launch
            container.refreshTaskWidget()
            refresh()
        }
    }

    fun resolveConflict(operationId: String, useServer: Boolean) {
        viewModelScope.launch {
            cache.writer.resolveConflict(operationId, useServer)
            container.refreshTaskWidget()
            refresh()
        }
    }
}
