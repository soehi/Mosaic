package app.mosaic.tasks.ui.tasks

import android.net.Uri
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import app.mosaic.tasks.AccountCache
import app.mosaic.tasks.AppContainer
import app.mosaic.tasks.R
import app.mosaic.tasks.core.auth.SessionState
import app.mosaic.tasks.core.auth.isLocal
import app.mosaic.tasks.core.data.AttachmentException
import app.mosaic.tasks.core.data.db.AttachmentEntity
import app.mosaic.tasks.core.data.db.OutboxEntity
import app.mosaic.tasks.core.data.db.TaskEntity
import app.mosaic.tasks.core.sync.SyncOutcome
import app.mosaic.tasks.core.sync.TaskCommands
import app.mosaic.tasks.ui.ErrorMessages
import app.mosaic.tasks.ui.UiMessage
import java.io.File
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.onEach
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch

/** 附件上传/下载的内存态（上传为全局单次，下载按附件 id 记录）。 */
data class AttachmentBusy(
    val uploading: Boolean = false,
    val downloadingIds: Set<String> = emptySet(),
)

class TaskDetailViewModel(
    private val container: AppContainer,
    private val cache: AccountCache,
    private val taskKey: String,
) : ViewModel() {
    private val _loaded = MutableStateFlow(false)
    val loaded: StateFlow<Boolean> = _loaded.asStateFlow()

    /** 本机（离线）账户：不显示附件上传入口，附件区只读；变更只落本地库。 */
    val isLocal: Boolean = cache.account.isLocal

    val task: StateFlow<TaskEntity?> = cache.repository.observeTask(taskKey)
        .onEach { _loaded.value = true }
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), null)

    val attachments: StateFlow<List<AttachmentEntity>> = cache.repository.observeAttachments(taskKey)
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), emptyList())

    fun edit(title: String, notes: String) = mutate { cache.writer.edit(taskKey, title, notes) }

    fun setCompleted(completed: Boolean) = mutate { cache.writer.setCompleted(taskKey, completed) }

    fun setArchived(archived: Boolean) = mutate { cache.writer.setArchived(taskKey, archived) }

    fun delete() = mutate { cache.writer.delete(taskKey) }

    // ---------------------------------------------------------------------
    // 附件：进度放内存态，错误/提示走一次性 UiMessage。
    // ---------------------------------------------------------------------

    private val _attachmentBusy = MutableStateFlow(AttachmentBusy())
    val attachmentBusy: StateFlow<AttachmentBusy> = _attachmentBusy.asStateFlow()

    private val _message = MutableStateFlow<UiMessage?>(null)
    val message: StateFlow<UiMessage?> = _message.asStateFlow()

    fun consumeMessage() {
        _message.value = null
    }

    fun addAttachment(uri: Uri) {
        if (_attachmentBusy.value.uploading) return
        viewModelScope.launch {
            _attachmentBusy.update { it.copy(uploading = true) }
            try {
                cache.attachments.add(taskKey, uri)
                _message.value = UiMessage.code(R.string.attachment_added)
                afterAttachmentChange()
            } catch (error: AttachmentException) {
                _message.value = attachmentError(error)
            } catch (cancelled: kotlinx.coroutines.CancellationException) {
                throw cancelled
            } catch (error: Throwable) {
                _message.value = ErrorMessages.of(error)
            } finally {
                _attachmentBusy.update { it.copy(uploading = false) }
            }
        }
    }

    /** 已达附件上限时给明确提示，不打开系统文件选择器。 */
    fun notifyAttachmentLimit() {
        _message.value = UiMessage.number(
            R.string.attachment_limit_reached,
            TaskCommands.MAX_ATTACHMENTS_PER_TASK,
        )
    }

    /** 下载并校验后通过 [onReady] 交回 File，供界面用 FileProvider 打开。 */
    fun downloadAttachment(attachment: AttachmentEntity, onReady: (File) -> Unit) {
        if (attachment.id in _attachmentBusy.value.downloadingIds) return
        viewModelScope.launch {
            _attachmentBusy.update { it.copy(downloadingIds = it.downloadingIds + attachment.id) }
            try {
                val file = cache.attachments.download(attachment.id, attachment.fileName)
                onReady(file)
            } catch (error: AttachmentException) {
                _message.value = attachmentError(error)
            } catch (cancelled: kotlinx.coroutines.CancellationException) {
                throw cancelled
            } catch (error: Throwable) {
                _message.value = ErrorMessages.of(error)
            } finally {
                _attachmentBusy.update { it.copy(downloadingIds = it.downloadingIds - attachment.id) }
            }
        }
    }

    private fun attachmentError(error: AttachmentException): UiMessage = when (error.code) {
        AttachmentException.LIMIT -> UiMessage.number(
            R.string.attachment_limit_reached,
            TaskCommands.MAX_ATTACHMENTS_PER_TASK,
        )
        AttachmentException.EMPTY -> UiMessage.code(R.string.attachment_empty)
        AttachmentException.READ_FAILED -> UiMessage.code(R.string.attachment_read_failed)
        AttachmentException.TOO_LARGE -> UiMessage.code(R.string.attachment_too_large)
        AttachmentException.QUOTA -> UiMessage.code(R.string.attachment_quota_exceeded)
        AttachmentException.VERIFY_FAILED -> UiMessage.code(R.string.attachment_verify_failed)
        AttachmentException.NOT_FOUND -> UiMessage.code(R.string.attachment_not_found)
        AttachmentException.SYNC_PENDING -> UiMessage.code(R.string.attachment_sync_pending)
        else -> UiMessage.code(R.string.error_generic)
    }

    private suspend fun afterAttachmentChange() {
        container.refreshTaskWidget()
        if (container.session.state.value is SessionState.Active) {
            cache.syncRunner.run()
            container.refreshTaskWidget()
        }
    }

    /**
     * 本地先落库，再尝试同步；离线时命令留在 outbox，恢复网络后自动补发。
     *
     * 保存必须把 [SyncRunner.run] 的结果如实带回界面：离线/可重试只说「已保存在本机」，
     * 不可重试失败与冲突则给出原因；本地写入与同步本身的异常也要转成提示，不能静默吞掉。
     */
    private fun mutate(block: suspend () -> Boolean) {
        viewModelScope.launch {
            val applied = try {
                block()
            } catch (cancelled: kotlinx.coroutines.CancellationException) {
                throw cancelled
            } catch (error: Throwable) {
                _message.value = ErrorMessages.of(error)
                return@launch
            }
            if (!applied) return@launch
            container.refreshTaskWidget()
            if (container.session.state.value !is SessionState.Active) return@launch
            val outcome = try {
                cache.syncRunner.run()
            } catch (cancelled: kotlinx.coroutines.CancellationException) {
                throw cancelled
            } catch (error: Throwable) {
                _message.value = ErrorMessages.of(error)
                return@launch
            }
            container.refreshTaskWidget()
            syncFeedback(outcome)?.let { _message.value = it }
        }
    }

    /** 保存后的同步结果：成功静默；暂时不可达提示已存本机；失败/冲突给出原因。 */
    private suspend fun syncFeedback(outcome: SyncOutcome): UiMessage? {
        if (taskHasConflict()) return UiMessage.code(R.string.sync_conflict_kept_local)
        return when {
            outcome is SyncOutcome.Success -> null
            outcome == SyncOutcome.AuthRequired -> UiMessage.code(R.string.sync_auth_kept_local)
            ErrorMessages.isTransient(outcome) -> UiMessage.code(R.string.sync_saved_local)
            outcome is SyncOutcome.Failed -> UiMessage.detail(R.string.sync_failed_kept_local, outcome.code)
            else -> null
        }
    }

    /** 冲突在 outbox 中占位时不随本轮同步消失，需单独识别才能提示用户处理。 */
    private suspend fun taskHasConflict(): Boolean =
        cache.repository.observeOutbox().first().any {
            it.taskKey == taskKey && it.status == OutboxEntity.CONFLICT
        }
}
