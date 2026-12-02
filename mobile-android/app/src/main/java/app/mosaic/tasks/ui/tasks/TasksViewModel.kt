package app.mosaic.tasks.ui.tasks

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import app.mosaic.tasks.AccountCache
import app.mosaic.tasks.AppContainer
import app.mosaic.tasks.core.auth.SessionState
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

    private val _syncError = MutableStateFlow<UiMessage?>(null)
    val syncError: StateFlow<UiMessage?> = _syncError

    init {
        if (container.session.state.value is SessionState.Active) {
            refresh()
        }
    }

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
}
