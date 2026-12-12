package app.mosaic.tasks.ui.tasks

import android.content.Intent
import android.text.format.Formatter
import android.webkit.MimeTypeMap
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.expandVertically
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.shrinkVertically
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.outlined.ArrowBack
import androidx.compose.material.icons.outlined.AttachFile
import androidx.compose.material.icons.outlined.Download
import androidx.compose.material.icons.outlined.Info
import androidx.compose.material.icons.outlined.MoreVert
import androidx.compose.foundation.layout.heightIn
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.listSaver
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.core.content.FileProvider
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import app.mosaic.tasks.R
import app.mosaic.tasks.core.data.db.AttachmentEntity
import app.mosaic.tasks.core.data.db.TaskEntity
import app.mosaic.tasks.core.util.IsoTime
import app.mosaic.tasks.ui.MosaicViewModelFactory
import app.mosaic.tasks.ui.common.asString
import java.io.File

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun TaskDetailScreen(
    factory: MosaicViewModelFactory,
    taskKey: String,
    onBack: () -> Unit,
) {
    val viewModel: TaskDetailViewModel = viewModel(key = "task-$taskKey", factory = factory)
    val task by viewModel.task.collectAsStateWithLifecycle()
    val loaded by viewModel.loaded.collectAsStateWithLifecycle()
    val attachments by viewModel.attachments.collectAsStateWithLifecycle()
    val busy by viewModel.attachmentBusy.collectAsStateWithLifecycle()
    val message by viewModel.message.collectAsStateWithLifecycle()
    // 编辑态与草稿都以 taskKey 为输入键：旋转/进程重建保留草稿，切换任务时重置。
    var editing by rememberSaveable(taskKey) { mutableStateOf(false) }
    var draft by rememberSaveable(taskKey, stateSaver = InlineTaskDraftSaver) {
        mutableStateOf(InlineTaskDraft(taskKey = taskKey, title = "", notes = ""))
    }
    var confirmingDelete by rememberSaveable { mutableStateOf(false) }

    val snackbarHostState = remember { SnackbarHostState() }
    val context = LocalContext.current

    val openDocumentLauncher = rememberLauncherForActivityResult(
        contract = ActivityResultContracts.OpenDocument(),
    ) { uri -> uri?.let(viewModel::addAttachment) }

    // 一次性消息：上传/下载结果与失败提示。消费后即清空，避免旋转后重复弹出。
    message?.let { current ->
        val text = current.asString()
        LaunchedEffect(current) {
            snackbarHostState.showSnackbar(text)
            viewModel.consumeMessage()
        }
    }

    val current = task
    if (confirmingDelete) {
        DeleteTaskDialog(
            onDismiss = { confirmingDelete = false },
            onConfirm = {
                confirmingDelete = false
                viewModel.delete()
                onBack()
            },
        )
    }
    val startEditing = {
        val entity = current
        if (entity != null && !editing) {
            draft = InlineTaskDraft.forTask(entity)
            editing = true
        }
    }
    val cancelEditing = {
        current?.let { draft = InlineTaskDraft.forTask(it) }
        editing = false
    }
    val saveEditing = {
        if (editing && draft.canSave) {
            // 草稿先归一为实际提交的值，再退出编辑态；避免同一帧重进编辑读到旧文本。
            draft = draft.copy(title = draft.title.trim(), notes = draft.notes.trim())
            editing = false
            viewModel.edit(draft.title, draft.notes)
        }
    }
    Scaffold(
        snackbarHost = { SnackbarHost(snackbarHostState) },
        topBar = {
            TopAppBar(
                title = { Text(stringResource(R.string.task_detail_title)) },
                navigationIcon = {
                    IconButton(onClick = onBack, modifier = Modifier.size(48.dp)) {
                        Icon(
                            imageVector = Icons.AutoMirrored.Outlined.ArrowBack,
                            contentDescription = stringResource(R.string.action_back),
                        )
                    }
                },
            )
        },
        bottomBar = {
            if (editing && current != null) {
                Surface(tonalElevation = 3.dp) {
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .navigationBarsPadding()
                            .imePadding()
                            .padding(horizontal = 16.dp, vertical = 8.dp),
                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        TextButton(
                            onClick = cancelEditing,
                            modifier = Modifier
                                .weight(1f)
                                .heightIn(min = 48.dp)
                                .testTag("task_inline_cancel"),
                        ) {
                            Text(stringResource(R.string.action_cancel))
                        }
                        Button(
                            onClick = saveEditing,
                            enabled = draft.canSave,
                            modifier = Modifier
                                .weight(1f)
                                .heightIn(min = 48.dp)
                                .testTag("task_inline_save"),
                        ) {
                            Text(stringResource(R.string.action_save))
                        }
                    }
                }
            }
        },
    ) { padding ->
        when {
            !loaded -> Box(
                Modifier.fillMaxSize().padding(padding),
                contentAlignment = Alignment.Center,
            ) {
                CircularProgressIndicator()
            }

            current == null -> Box(
                Modifier.fillMaxSize().padding(padding),
                contentAlignment = Alignment.Center,
            ) {
                Text(stringResource(R.string.task_not_found))
            }

            else -> TaskDetailContent(
                task = current,
                attachments = attachments,
                busy = busy,
                localMode = viewModel.isLocal,
                contentPadding = padding,
                editing = editing,
                draft = draft,
                onDraftTitleChange = { draft = draft.copy(title = it) },
                onDraftNotesChange = { draft = draft.copy(notes = it) },
                onSaveEditing = saveEditing,
                onEdit = startEditing,
                onToggleCompleted = { viewModel.setCompleted(!current.isCompleted) },
                onToggleArchived = { viewModel.setArchived(current.archivedAtUtc == null) },
                onDelete = { confirmingDelete = true },
                onAddAttachment = {
                    if (!busy.uploading) {
                        if (attachments.size >= app.mosaic.tasks.core.sync.TaskCommands.MAX_ATTACHMENTS_PER_TASK) {
                            snackbarHostState.currentSnackbarData?.dismiss()
                            // 交给 ViewModel 走统一上限提示。
                            viewModel.notifyAttachmentLimit()
                        } else {
                            openDocumentLauncher.launch(arrayOf("*/*"))
                        }
                    }
                },
                onDownloadAttachment = { attachment ->
                    viewModel.downloadAttachment(attachment) { file ->
                        openAttachment(context, file, attachment.fileName)
                    }
                },
            )
        }
    }
}

/** rememberSaveable 的草稿编码；纯逻辑部分见 InlineTaskDraft.toSaved/fromSaved。 */
private val InlineTaskDraftSaver = listSaver<InlineTaskDraft, String>(
    save = { it.toSaved() },
    restore = { InlineTaskDraft.fromSaved(it) },
)

/**
 * 详情内容顶部的内联编辑器：标题进入编辑态后自动聚焦，备注共用同一草稿。
 * 保存/取消在底部操作条，不弹出对话框。
 */
@Composable
private fun InlineTaskEditor(
    draft: InlineTaskDraft,
    onTitleChange: (String) -> Unit,
    onNotesChange: (String) -> Unit,
    onSave: () -> Unit,
) {
    val titleFocus = remember { FocusRequester() }
    val notesFocus = remember { FocusRequester() }
    LaunchedEffect(Unit) { titleFocus.requestFocus() }
    Column(verticalArrangement = Arrangement.spacedBy(12.dp)) {
        OutlinedTextField(
            value = draft.title,
            onValueChange = onTitleChange,
            modifier = Modifier
                .fillMaxWidth()
                .focusRequester(titleFocus)
                .testTag("task_inline_title"),
            label = { Text(stringResource(R.string.task_field_title)) },
            singleLine = true,
            shape = RoundedCornerShape(16.dp),
            keyboardOptions = KeyboardOptions(imeAction = ImeAction.Next),
            keyboardActions = KeyboardActions(onNext = { notesFocus.requestFocus() }),
        )
        OutlinedTextField(
            value = draft.notes,
            onValueChange = onNotesChange,
            modifier = Modifier
                .fillMaxWidth()
                .focusRequester(notesFocus)
                .testTag("task_inline_notes"),
            label = { Text(stringResource(R.string.task_field_notes)) },
            minLines = 4,
            maxLines = 8,
            shape = RoundedCornerShape(16.dp),
            keyboardOptions = KeyboardOptions(imeAction = ImeAction.Done),
            keyboardActions = KeyboardActions(onDone = { onSave() }),
        )
    }
}

@Composable
private fun TaskDetailContent(
    task: TaskEntity,
    attachments: List<AttachmentEntity>,
    busy: AttachmentBusy,
    localMode: Boolean,
    contentPadding: PaddingValues,
    editing: Boolean,
    draft: InlineTaskDraft,
    onDraftTitleChange: (String) -> Unit,
    onDraftNotesChange: (String) -> Unit,
    onSaveEditing: () -> Unit,
    onEdit: () -> Unit,
    onToggleCompleted: () -> Unit,
    onToggleArchived: () -> Unit,
    onDelete: () -> Unit,
    onAddAttachment: () -> Unit,
    onDownloadAttachment: (AttachmentEntity) -> Unit,
) {
    val locale = LocalConfiguration.current.locales[0]
    val context = LocalContext.current
    LazyColumn(
        modifier = Modifier.fillMaxSize(),
        contentPadding = PaddingValues(
            start = 16.dp,
            end = 16.dp,
            top = contentPadding.calculateTopPadding() + 8.dp,
            bottom = contentPadding.calculateBottomPadding() + 24.dp,
        ),
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        item {
            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                if (editing) {
                    InlineTaskEditor(
                        draft = draft,
                        onTitleChange = onDraftTitleChange,
                        onNotesChange = onDraftNotesChange,
                        onSave = onSaveEditing,
                    )
                } else {
                    Text(
                        text = task.title.ifBlank { stringResource(R.string.label_unknown) },
                        style = MaterialTheme.typography.headlineSmall,
                    )
                }
                StatusChip(task)
                Row {
                    Text(
                        text = stringResource(R.string.task_revision, task.revision),
                        style = MaterialTheme.typography.labelMedium,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                    // 本机任务没有服务端版本；不展示服务端伪数据（0）。
                    if (!localMode) {
                        Spacer(Modifier.width(12.dp))
                        Text(
                            text = stringResource(R.string.task_server_revision, task.serverRevision),
                            style = MaterialTheme.typography.labelMedium,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    }
                }
            }
        }

        item {
            TaskDetailActions(
                completed = task.isCompleted,
                archived = task.archivedAtUtc != null,
                onToggleCompleted = onToggleCompleted,
                onEdit = onEdit,
                onToggleArchived = onToggleArchived,
                onDelete = onDelete,
            )
        }

        item {
            Card(
                colors = CardDefaults.cardColors(
                    containerColor = MaterialTheme.colorScheme.surfaceContainerLow,
                ),
            ) {
                Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    InfoRow(
                        stringResource(R.string.task_created),
                        IsoTime.formatForDisplay(task.createdAtUtc, locale),
                    )
                    InfoRow(
                        stringResource(R.string.task_updated),
                        IsoTime.formatForDisplay(task.updatedAtUtc, locale),
                    )
                    task.completedAtUtc?.let {
                        InfoRow(
                            stringResource(R.string.task_completed),
                            IsoTime.formatForDisplay(it, locale),
                        )
                    }
                    task.archivedAtUtc?.let {
                        InfoRow(
                            stringResource(R.string.task_archived),
                            IsoTime.formatForDisplay(it, locale),
                        )
                    }
                }
            }
        }

        if (!editing) {
            item {
                Card(
                    colors = CardDefaults.cardColors(
                        containerColor = MaterialTheme.colorScheme.surfaceContainerLow,
                    ),
                ) {
                    Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        Text(
                            text = stringResource(R.string.task_notes),
                            style = MaterialTheme.typography.titleSmall,
                        )
                        androidx.compose.foundation.text.selection.SelectionContainer {
                            Text(
                                text = task.notes.ifBlank { stringResource(R.string.task_notes_empty) },
                                style = MaterialTheme.typography.bodyMedium,
                            )
                        }
                    }
                }
            }
        }

        item {
            Card(
                colors = CardDefaults.cardColors(
                    containerColor = MaterialTheme.colorScheme.surfaceContainerLow,
                ),
            ) {
                Column(modifier = Modifier.padding(16.dp)) {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Text(
                            text = stringResource(R.string.task_attachments),
                            style = MaterialTheme.typography.titleSmall,
                            modifier = Modifier.weight(1f),
                        )
                        if (localMode) {
                            // 本机模式没有会话令牌，上传入口不可用；已有附件（若有）只读展示。
                        } else {
                            if (busy.uploading) {
                                CircularProgressIndicator(modifier = Modifier.size(16.dp), strokeWidth = 2.dp)
                                Spacer(Modifier.width(8.dp))
                            }
                            TextButton(
                                onClick = onAddAttachment,
                                enabled = !busy.uploading,
                                modifier = Modifier.heightIn(min = 48.dp).testTag("attachment_add"),
                            ) {
                                Text(stringResource(R.string.attachment_add))
                            }
                        }
                    }
                    if (localMode) {
                        Spacer(Modifier.height(8.dp))
                        Text(
                            text = stringResource(R.string.task_local_attachment_note),
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    }
                    if (attachments.isEmpty()) {
                        Spacer(Modifier.height(8.dp))
                        Text(
                            text = stringResource(R.string.task_attachments_empty),
                            style = MaterialTheme.typography.bodyMedium,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    } else {
                        attachments.forEachIndexed { index, attachment ->
                            if (index == 0) Spacer(Modifier.height(8.dp)) else HorizontalDivider(Modifier.padding(vertical = 8.dp))
                            AnimatedVisibility(
                                visible = true,
                                enter = fadeIn() + expandVertically(),
                                exit = fadeOut() + shrinkVertically(),
                            ) {
                                AttachmentRow(
                                    attachment = attachment,
                                    sizeText = Formatter.formatShortFileSize(context, attachment.sizeBytes),
                                    downloading = attachment.id in busy.downloadingIds,
                                    readOnly = localMode,
                                    onDownload = { onDownloadAttachment(attachment) },
                                )
                            }
                        }
                    }
                }
            }
        }

        item {
            Surface(
                shape = RoundedCornerShape(12.dp),
                color = MaterialTheme.colorScheme.secondaryContainer,
                contentColor = MaterialTheme.colorScheme.onSecondaryContainer,
            ) {
                Row(
                    modifier = Modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 10.dp),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Icon(Icons.Outlined.Info, contentDescription = null, modifier = Modifier.size(18.dp))
                    Spacer(Modifier.width(8.dp))
                    Text(
                        text = stringResource(R.string.task_read_only),
                        style = MaterialTheme.typography.bodySmall,
                    )
                }
            }
        }
    }
}

@Composable
internal fun TaskDetailActions(
    completed: Boolean,
    archived: Boolean,
    onToggleCompleted: () -> Unit,
    onEdit: () -> Unit,
    onToggleArchived: () -> Unit,
    onDelete: () -> Unit,
) {
    var menuOpen by remember { mutableStateOf(false) }
    Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
        Button(
            onClick = onToggleCompleted,
            modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp).testTag("task_action_complete"),
        ) {
            Text(stringResource(if (completed) R.string.task_mark_open else R.string.task_mark_completed))
        }
        Row(
            horizontalArrangement = Arrangement.spacedBy(8.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            OutlinedButton(
                onClick = onEdit,
                modifier = Modifier.weight(1f).heightIn(min = 48.dp).testTag("task_action_edit"),
            ) {
                Text(stringResource(R.string.action_edit))
            }
            Box {
                IconButton(
                    onClick = { menuOpen = true },
                    modifier = Modifier.size(48.dp).testTag("task_action_more"),
                ) {
                    Icon(Icons.Outlined.MoreVert, stringResource(R.string.task_more_actions))
                }
                DropdownMenu(expanded = menuOpen, onDismissRequest = { menuOpen = false }) {
                    DropdownMenuItem(
                        text = { Text(stringResource(if (archived) R.string.task_unarchive else R.string.task_archive)) },
                        onClick = {
                            menuOpen = false
                            onToggleArchived()
                        },
                        modifier = Modifier.testTag("task_action_archive"),
                    )
                    DropdownMenuItem(
                        text = { Text(stringResource(R.string.action_delete), color = MaterialTheme.colorScheme.error) },
                        onClick = {
                            menuOpen = false
                            onDelete()
                        },
                        modifier = Modifier.testTag("task_action_delete"),
                    )
                }
            }
        }
    }
}

@Composable
private fun StatusChip(task: TaskEntity) {
    val (label, container, content) = when {
        task.archivedAtUtc != null -> Triple(
            stringResource(R.string.task_status_archived),
            MaterialTheme.colorScheme.tertiaryContainer,
            MaterialTheme.colorScheme.onTertiaryContainer,
        )

        task.isCompleted -> Triple(
            stringResource(R.string.task_status_completed),
            MaterialTheme.colorScheme.primaryContainer,
            MaterialTheme.colorScheme.onPrimaryContainer,
        )

        else -> Triple(
            stringResource(R.string.task_status_open),
            MaterialTheme.colorScheme.secondaryContainer,
            MaterialTheme.colorScheme.onSecondaryContainer,
        )
    }
    Surface(shape = RoundedCornerShape(8.dp), color = container, contentColor = content) {
        Text(
            text = label,
            style = MaterialTheme.typography.labelMedium,
            modifier = Modifier.padding(horizontal = 10.dp, vertical = 4.dp),
        )
    }
}

@Composable
private fun InfoRow(label: String, value: String) {
    Row(modifier = Modifier.fillMaxWidth(), verticalAlignment = Alignment.Top) {
        Text(
            text = label,
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            modifier = Modifier.width(110.dp),
        )
        Text(text = value, style = MaterialTheme.typography.bodyMedium)
    }
}

@Composable
private fun AttachmentRow(
    attachment: AttachmentEntity,
    sizeText: String,
    downloading: Boolean,
    readOnly: Boolean,
    onDownload: () -> Unit,
) {
    Row(
        verticalAlignment = Alignment.CenterVertically,
        modifier = Modifier
            .fillMaxWidth()
            .heightIn(min = 48.dp)
            .clickable(enabled = !readOnly && !downloading, onClick = onDownload),
    ) {
        Icon(
            imageVector = Icons.Outlined.AttachFile,
            contentDescription = null,
            tint = MaterialTheme.colorScheme.primary,
        )
        Spacer(Modifier.width(12.dp))
        Column(modifier = Modifier.weight(1f)) {
            Text(
                text = attachment.fileName.ifBlank { stringResource(R.string.label_unknown) },
                style = MaterialTheme.typography.bodyMedium,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
            )
            Text(
                text = "$sizeText · " + stringResource(
                    R.string.task_attachment_hash,
                    attachment.sha256.take(12),
                ),
                style = MaterialTheme.typography.labelSmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
            )
        }
        if (downloading) {
            CircularProgressIndicator(
                modifier = Modifier.size(20.dp).padding(2.dp),
                strokeWidth = 2.dp,
            )
        } else if (!readOnly) {
            IconButton(onClick = onDownload, modifier = Modifier.size(48.dp).testTag("attachment_download_${attachment.id}")) {
                Icon(
                    imageVector = Icons.Outlined.Download,
                    contentDescription = stringResource(R.string.attachment_open),
                )
            }
        }
    }
}

/** 用 FileProvider 共享缓存文件并交给系统处理 MIME 类型，匹配不到应用时回退通用类型。 */
private fun openAttachment(context: android.content.Context, file: File, fileName: String) {
    val uri = FileProvider.getUriForFile(context, context.packageName + ".attachments", file)
    val mime = mimeTypeOf(fileName)
    val intent = Intent(Intent.ACTION_VIEW).apply {
        setDataAndType(uri, mime)
        addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
        addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
    }
    runCatching { context.startActivity(Intent.createChooser(intent, fileName)) }
}

private fun mimeTypeOf(fileName: String): String {
    val extension = MimeTypeMap.getFileExtensionFromUrl(fileName)
    return MimeTypeMap.getSingleton().getMimeTypeFromExtension(extension.lowercase()) ?: "*/*"
}
