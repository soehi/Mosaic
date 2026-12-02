package app.mosaic.tasks.ui.tasks

import android.text.format.Formatter
import androidx.activity.compose.BackHandler
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.outlined.ArrowBack
import androidx.compose.material.icons.outlined.AttachFile
import androidx.compose.material.icons.outlined.Info
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import app.mosaic.tasks.R
import app.mosaic.tasks.core.data.db.AttachmentEntity
import app.mosaic.tasks.core.data.db.TaskEntity
import app.mosaic.tasks.core.util.IsoTime
import app.mosaic.tasks.ui.MosaicViewModelFactory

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
    var editing by rememberSaveable { mutableStateOf(false) }
    var confirmingDelete by rememberSaveable { mutableStateOf(false) }

    val current = task
    if (editing && current != null) {
        TaskEditorDialog(
            heading = stringResource(R.string.task_edit_title),
            initialTitle = current.title,
            initialNotes = current.notes,
            onDismiss = { editing = false },
            onConfirm = { title, notes ->
                editing = false
                viewModel.edit(title, notes)
            },
        )
    }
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

    BackHandler(onBack = onBack)

    Scaffold(
        topBar = {
            TopAppBar(
                title = { Text(stringResource(R.string.task_detail_title)) },
                navigationIcon = {
                    IconButton(onClick = onBack) {
                        Icon(
                            imageVector = Icons.AutoMirrored.Outlined.ArrowBack,
                            contentDescription = stringResource(R.string.action_back),
                        )
                    }
                },
            )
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
                contentPadding = padding,
                onEdit = { editing = true },
                onToggleCompleted = { viewModel.setCompleted(!current.isCompleted) },
                onToggleArchived = { viewModel.setArchived(current.archivedAtUtc == null) },
                onDelete = { confirmingDelete = true },
            )
        }
    }
}

@Composable
private fun TaskDetailContent(
    task: TaskEntity,
    attachments: List<AttachmentEntity>,
    contentPadding: PaddingValues,
    onEdit: () -> Unit,
    onToggleCompleted: () -> Unit,
    onToggleArchived: () -> Unit,
    onDelete: () -> Unit,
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
                Text(
                    text = task.title.ifBlank { stringResource(R.string.label_unknown) },
                    style = MaterialTheme.typography.headlineSmall,
                )
                StatusChip(task)
                Row {
                    Text(
                        text = stringResource(R.string.task_revision, task.revision),
                        style = MaterialTheme.typography.labelMedium,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                    Spacer(Modifier.width(12.dp))
                    Text(
                        text = stringResource(R.string.task_server_revision, task.serverRevision),
                        style = MaterialTheme.typography.labelMedium,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                }
            }
        }

        item {
            Column(verticalArrangement = Arrangement.spacedBy(2.dp)) {
                Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                    TextButton(onClick = onEdit, modifier = Modifier.testTag("task_action_edit")) {
                        Text(stringResource(R.string.action_edit))
                    }
                    TextButton(
                        onClick = onToggleCompleted,
                        modifier = Modifier.testTag("task_action_complete"),
                    ) {
                        Text(
                            stringResource(
                                if (task.isCompleted) R.string.task_mark_open else R.string.task_mark_completed,
                            ),
                        )
                    }
                }
                Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                    TextButton(
                        onClick = onToggleArchived,
                        modifier = Modifier.testTag("task_action_archive"),
                    ) {
                        Text(
                            stringResource(
                                if (task.archivedAtUtc != null) R.string.task_unarchive else R.string.task_archive,
                            ),
                        )
                    }
                    TextButton(
                        onClick = onDelete,
                        modifier = Modifier.testTag("task_action_delete"),
                    ) {
                        Text(
                            text = stringResource(R.string.action_delete),
                            color = MaterialTheme.colorScheme.error,
                        )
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

        item {
            Card(
                colors = CardDefaults.cardColors(
                    containerColor = MaterialTheme.colorScheme.surfaceContainerLow,
                ),
            ) {
                Column(modifier = Modifier.padding(16.dp)) {
                    Text(
                        text = stringResource(R.string.task_attachments),
                        style = MaterialTheme.typography.titleSmall,
                    )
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
                            AttachmentRow(attachment, sizeText = Formatter.formatShortFileSize(context, attachment.sizeBytes))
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
private fun AttachmentRow(attachment: AttachmentEntity, sizeText: String) {
    Row(verticalAlignment = Alignment.CenterVertically) {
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
    }
}
