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
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.onEach
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock

/** 完成状态写入的最小依赖；测试可注入 fake，生产实现落到 [app.mosaic.tasks.core.data.TaskWriter]。 */
internal fun interface TaskCompletionWriter {
    suspend fun setCompleted(taskKey: String, completed: Boolean): Boolean
}

/**
 * 详情与列表共用的完成写入流水线：登记乐观意图 → 串行落库 → 失败回滚/提示。
 *
 * 锁内先检查意图是否仍是最新，已被后续点击取代的旧写入整笔跳过；
 * 已开始的旧写入若失败，[OptimisticCompletions.fail] 也会因序号过期而不回滚、不提示。
 * 成功时不立即清除乐观值，由 Room Flow 的权威值经 `confirm` 清除，避免闪回。
 */
internal class TaskCompletionQueue(
    private val tracker: OptimisticCompletions,
    private val writer: TaskCompletionWriter,
    private val onApplied: suspend () -> Unit,
    private val onFailure: (Throwable) -> Unit,
    private val scope: CoroutineScope,
) {
    private val gate = Mutex()

    fun submit(taskKey: String, completed: Boolean) {
        val token = tracker.begin(taskKey, completed)
        scope.launch {
            var applied = false
            gate.withLock {
                if (!tracker.isLatest(token)) return@withLock
                applied = try {
                    writer.setCompleted(taskKey, completed)
                } catch (cancelled: kotlinx.coroutines.CancellationException) {
                    throw cancelled
                } catch (error: Throwable) {
                    if (tracker.fail(token)) onFailure(error)
                    return@withLock
                }
                if (!applied) tracker.fail(token)
            }
            if (applied) onApplied()
        }
    }
}

/** 内联编辑写入的最小依赖；测试可注入 fake，生产实现落到 [app.mosaic.tasks.core.data.TaskWriter]。 */
internal fun interface TaskEditWriter {
    suspend fun edit(taskKey: String, title: String, notes: String): Boolean
}

/** 编辑保存后的同步端口；返回 null 表示本机/未登录模式，未尝试同步。 */
internal fun interface TaskEditSyncer {
    suspend fun sync(): SyncOutcome?
}

/** 本地写入返回 false（没有可应用的变更）时用于生成提示。 */
internal class TaskEditNotAppliedException : IllegalStateException("task edit was not applied")

/**
 * 详情编辑保存流水线：与原值相同则整笔跳过；有改动先登记乐观值再落库。
 *
 * 与完成状态的 [TaskCompletionQueue] 不同，编辑保存成功不产生任何提示：
 * 只有本地写入失败（异常或 false）才回滚并提示；服务端同步失败保留本地已保存值，
 * 只提示现有失败原因。重复保存（含 Room 尚未确认时再次保存）由当前投影比对拦住，
 * 只提交一次。
 */
internal class TaskEditQueue(
    private val tracker: OptimisticEdits,
    private val currentEdit: () -> TaskEdit?,
    private val writer: TaskEditWriter,
    private val syncer: TaskEditSyncer,
    private val onApplied: suspend () -> Unit,
    private val onLocalFailure: (Throwable) -> Unit,
    private val onSyncOutcome: suspend (SyncOutcome) -> Unit,
    private val scope: CoroutineScope,
) {
    private val gate = Mutex()

    fun submit(taskKey: String, title: String, notes: String) {
        // 与 TaskMutations 一致：标题与备注都按 trim 后的值比较和落库。
        val cleanTitle = title.trim()
        val cleanNotes = notes.trim()
        if (cleanTitle.isEmpty()) return
        // 乐观值优先：Room 尚未确认的第一次保存在这里拦住重复提交。
        val current = tracker.values.value[taskKey] ?: currentEdit()
        if (current != null && current.title == cleanTitle && current.notes == cleanNotes) return

        val token = tracker.begin(taskKey, cleanTitle, cleanNotes)
        scope.launch {
            var applied = false
            gate.withLock {
                if (!tracker.isLatest(token)) return@withLock
                applied = try {
                    writer.edit(taskKey, cleanTitle, cleanNotes)
                } catch (cancelled: kotlinx.coroutines.CancellationException) {
                    throw cancelled
                } catch (error: Throwable) {
                    if (tracker.fail(token)) onLocalFailure(error)
                    return@withLock
                }
                if (!applied && tracker.fail(token)) {
                    onLocalFailure(TaskEditNotAppliedException())
                }
            }
            if (!applied) return@launch
            onApplied()
            val outcome = try {
                syncer.sync()
            } catch (cancelled: kotlinx.coroutines.CancellationException) {
                throw cancelled
            } catch (error: Throwable) {
                // 同步本身抛错也属于同步失败：本地已保存，只提示原因。
                onLocalFailure(error)
                return@launch
            } ?: return@launch
            // 成功也回调：SyncEngine 把 409 记进 outbox 后仍返回 Success，需由调用方查冲突。
            onSyncOutcome(outcome)
        }
    }
}

/**
 * 编辑保存的 ViewModel 级协调器：持有乐观层与消息出口，便于在 JVM 上覆盖
 * 「成功静默 / 409 冲突提示 / 同步失败保留并提示 / 本地失败回滚提示」。
 * 生产由 [TaskDetailViewModel] 使用，测试注入 fake writer、同步结果与冲突谓词。
 */
internal class TaskEditCoordinator(
    private val taskKey: String,
    private val tracker: OptimisticEdits,
    currentEdit: () -> TaskEdit?,
    writer: TaskEditWriter,
    syncer: TaskEditSyncer,
    private val hasConflict: suspend () -> Boolean,
    onApplied: suspend () -> Unit,
    private val message: MutableStateFlow<UiMessage?>,
    scope: CoroutineScope,
) {
    private val queue = TaskEditQueue(
        tracker = tracker,
        currentEdit = currentEdit,
        writer = writer,
        syncer = syncer,
        onApplied = onApplied,
        onLocalFailure = { message.value = ErrorMessages.of(it) },
        onSyncOutcome = { outcome ->
            syncFeedbackMessage(outcome, hasConflict())?.let { message.value = it }
        },
        scope = scope,
    )

    fun submit(title: String, notes: String) = queue.submit(taskKey, title, notes)
}

/** 同步结果文案：冲突优先；成功且无冲突为 null（编辑保存成功后完全静默）。 */
internal suspend fun syncFeedbackMessage(outcome: SyncOutcome, hasConflict: Boolean): UiMessage? {
    if (hasConflict) return UiMessage.code(R.string.sync_conflict_kept_local)
    return when {
        outcome is SyncOutcome.Success -> null
        outcome == SyncOutcome.AuthRequired -> UiMessage.code(R.string.sync_auth_kept_local)
        ErrorMessages.isTransient(outcome) -> UiMessage.code(R.string.sync_saved_local)
        outcome is SyncOutcome.Failed -> UiMessage.detail(R.string.sync_failed_kept_local, outcome.code)
        else -> null
    }
}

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

    private val _message = MutableStateFlow<UiMessage?>(null)
    val message: StateFlow<UiMessage?> = _message.asStateFlow()

    /** 完成状态的乐观层；Room Flow 到达相同值后自动移除，成功时不闪回旧实体。 */
    private val optimisticCompleted = OptimisticCompletions()

    private val completionWrites = TaskCompletionQueue(
        tracker = optimisticCompleted,
        writer = TaskCompletionWriter { key, completed -> cache.writer.setCompleted(key, completed) },
        onApplied = { afterLocalWrite() },
        onFailure = { _message.value = ErrorMessages.of(it) },
        scope = viewModelScope,
    )

    /** 标题/备注的乐观层；Room Flow 到达相同值后移除，保存成功不提示。 */
    private val optimisticEdits = OptimisticEdits()

    private val editWrites = TaskEditCoordinator(
        taskKey = taskKey,
        tracker = optimisticEdits,
        // 优先使用详情投影（含尚未确认的乐观值），无投影时取当前实体。
        currentEdit = { task.value?.let { TaskEdit(it.title, it.notes) } },
        writer = TaskEditWriter { key, title, notes -> cache.writer.edit(key, title, notes) },
        syncer = TaskEditSyncer {
            if (container.session.state.value !is SessionState.Active) return@TaskEditSyncer null
            try {
                cache.syncRunner.run()
            } finally {
                container.refreshTaskWidget()
            }
        },
        hasConflict = ::taskHasConflict,
        onApplied = { container.refreshTaskWidget() },
        message = _message,
        scope = viewModelScope,
    )

    val task: StateFlow<TaskEntity?> = combine(
        cache.repository.observeTask(taskKey),
        optimisticCompleted.values,
        optimisticEdits.values,
    ) { entity, completions, edits ->
        entity
            ?.withOptimisticCompletion(completions[taskKey])
            ?.withOptimisticEdit(edits[taskKey])
    }
        .onEach { _loaded.value = true }
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), null)

    init {
        // Room 是完成状态与编辑内容的权威来源：旧值不清乐观层，写入落库后的相同值才清除。
        // 任务消失、删除或归档时立即清理，避免乐观条目残留。
        viewModelScope.launch {
            cache.repository.observeTask(taskKey).collect { entity ->
                when {
                    entity == null || entity.deleted || entity.archivedAtUtc != null -> {
                        optimisticCompleted.clear(taskKey)
                        optimisticEdits.clear(taskKey)
                    }

                    else -> {
                        optimisticCompleted.confirm(taskKey, entity.isCompleted)
                        optimisticEdits.confirm(taskKey, entity.title, entity.notes)
                    }
                }
            }
        }
    }

    val attachments: StateFlow<List<AttachmentEntity>> = cache.repository.observeAttachments(taskKey)
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), emptyList())

    fun edit(title: String, notes: String) = editWrites.submit(title, notes)

    /**
     * 详情完成按钮：先翻转界面，再后台写入；失败回滚并提示。
     * 旧意图若已被新点击取代，其成功/失败都不再影响当前界面。
     */
    fun setCompleted(completed: Boolean) {
        completionWrites.submit(taskKey, completed)
    }

    fun setArchived(archived: Boolean) {
        optimisticCompleted.clear(taskKey)
        optimisticEdits.clear(taskKey)
        mutate { cache.writer.setArchived(taskKey, archived) }
    }

    fun delete() {
        optimisticCompleted.clear(taskKey)
        optimisticEdits.clear(taskKey)
        mutate { cache.writer.delete(taskKey) }
    }

    // ---------------------------------------------------------------------
    // 附件：进度放内存态，错误/提示走一次性 UiMessage。
    // ---------------------------------------------------------------------

    private val _attachmentBusy = MutableStateFlow(AttachmentBusy())
    val attachmentBusy: StateFlow<AttachmentBusy> = _attachmentBusy.asStateFlow()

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
            afterLocalWrite()
        }
    }

    /** 本地写入成功后的固定收尾：刷新小组件，在线时立即同步并如实提示结果。 */
    private suspend fun afterLocalWrite() {
        container.refreshTaskWidget()
        if (container.session.state.value !is SessionState.Active) return
        val outcome = try {
            cache.syncRunner.run()
        } catch (cancelled: kotlinx.coroutines.CancellationException) {
            throw cancelled
        } catch (error: Throwable) {
            _message.value = ErrorMessages.of(error)
            return
        }
        container.refreshTaskWidget()
        syncFeedback(outcome)?.let { _message.value = it }
    }

    /** 保存后的同步结果：成功静默；暂时不可达提示已存本机；失败/冲突给出原因。 */
    private suspend fun syncFeedback(outcome: SyncOutcome): UiMessage? =
        syncFeedbackMessage(outcome, taskHasConflict())

    /** 冲突在 outbox 中占位时不随本轮同步消失，需单独识别才能提示用户处理。 */
    private suspend fun taskHasConflict(): Boolean =
        cache.repository.observeOutbox().first().any {
            it.taskKey == taskKey && it.status == OutboxEntity.CONFLICT
        }
}
