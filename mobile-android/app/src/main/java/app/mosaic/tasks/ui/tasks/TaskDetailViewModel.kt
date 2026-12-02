package app.mosaic.tasks.ui.tasks

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import app.mosaic.tasks.AccountCache
import app.mosaic.tasks.AppContainer
import app.mosaic.tasks.core.auth.SessionState
import app.mosaic.tasks.core.data.db.AttachmentEntity
import app.mosaic.tasks.core.data.db.TaskEntity
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.onEach
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.launch

class TaskDetailViewModel(
    private val container: AppContainer,
    private val cache: AccountCache,
    private val taskKey: String,
) : ViewModel() {
    private val _loaded = MutableStateFlow(false)
    val loaded: StateFlow<Boolean> = _loaded.asStateFlow()

    val task: StateFlow<TaskEntity?> = cache.repository.observeTask(taskKey)
        .onEach { _loaded.value = true }
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), null)

    val attachments: StateFlow<List<AttachmentEntity>> = cache.repository.observeAttachments(taskKey)
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), emptyList())

    fun edit(title: String, notes: String) = mutate { cache.writer.edit(taskKey, title, notes) }

    fun setCompleted(completed: Boolean) = mutate { cache.writer.setCompleted(taskKey, completed) }

    fun setArchived(archived: Boolean) = mutate { cache.writer.setArchived(taskKey, archived) }

    fun delete() = mutate { cache.writer.delete(taskKey) }

    /** 本地先落库，再尝试同步；离线时命令留在 outbox，恢复网络后自动补发。 */
    private fun mutate(block: suspend () -> Boolean) {
        viewModelScope.launch {
            if (!block()) return@launch
            container.refreshTaskWidget()
            if (container.session.state.value is SessionState.Active) {
                cache.syncRunner.run()
                container.refreshTaskWidget()
            }
        }
    }
}
