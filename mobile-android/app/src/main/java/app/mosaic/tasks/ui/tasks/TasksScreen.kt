package app.mosaic.tasks.ui.tasks

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.Archive
import androidx.compose.material.icons.outlined.AttachFile
import androidx.compose.material.icons.outlined.CheckCircle
import androidx.compose.material.icons.outlined.ChevronRight
import androidx.compose.material.icons.outlined.Close
import androidx.compose.material.icons.outlined.CloudOff
import androidx.compose.material.icons.outlined.ErrorOutline
import androidx.compose.material.icons.outlined.RadioButtonUnchecked
import androidx.compose.material.icons.outlined.Refresh
import androidx.compose.material.icons.outlined.Search
import androidx.compose.material.icons.outlined.Sync
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.SegmentedButton
import androidx.compose.material3.SegmentedButtonDefaults
import androidx.compose.material3.SingleChoiceSegmentedButtonRow
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.pulltorefresh.PullToRefreshBox
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import app.mosaic.tasks.R
import app.mosaic.tasks.core.auth.SessionState
import app.mosaic.tasks.core.data.db.SyncStateEntity
import app.mosaic.tasks.core.data.db.TaskEntity
import app.mosaic.tasks.core.model.TaskScope
import app.mosaic.tasks.core.util.IsoTime
import app.mosaic.tasks.ui.MosaicViewModelFactory
import app.mosaic.tasks.ui.UiMessage
import app.mosaic.tasks.ui.common.EmptyState
import app.mosaic.tasks.ui.common.asString

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun TasksScreen(
    factory: MosaicViewModelFactory,
    onOpenTask: (String) -> Unit,
) {
    val viewModel: TasksViewModel = viewModel(factory = factory)

    val tasks by viewModel.tasks.collectAsStateWithLifecycle()
    val scope by viewModel.selectedScope.collectAsStateWithLifecycle()
    val query by viewModel.searchQuery.collectAsStateWithLifecycle()
    val syncState by viewModel.syncState.collectAsStateWithLifecycle()
    val syncing by viewModel.syncing.collectAsStateWithLifecycle()
    val syncError by viewModel.syncError.collectAsStateWithLifecycle()
    val session by viewModel.sessionState.collectAsStateWithLifecycle()
    val degraded = (session as? SessionState.Active)?.degraded == true

    Column(modifier = Modifier.fillMaxSize()) {
        TopAppBar(
            title = { Text(stringResource(R.string.tasks_title)) },
            actions = {
                IconButton(onClick = viewModel::refresh, enabled = !syncing) {
                    if (syncing) {
                        CircularProgressIndicator(
                            modifier = Modifier.size(20.dp),
                            strokeWidth = 2.dp,
                        )
                    } else {
                        Icon(
                            imageVector = Icons.Outlined.Refresh,
                            contentDescription = stringResource(R.string.action_retry),
                        )
                    }
                }
            },
            windowInsets = WindowInsets(0),
        )

        OutlinedTextField(
            value = query,
            onValueChange = viewModel::setQuery,
            modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp).testTag("tasks_search"),
            placeholder = { Text(stringResource(R.string.tasks_search_hint)) },
            singleLine = true,
            leadingIcon = { Icon(Icons.Outlined.Search, contentDescription = null) },
            trailingIcon = if (query.isNotEmpty()) {
                {
                    IconButton(onClick = { viewModel.setQuery("") }) {
                        Icon(
                            imageVector = Icons.Outlined.Close,
                            contentDescription = stringResource(R.string.action_clear),
                            tint = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    }
                }
            } else {
                null
            },
        )

        Spacer(Modifier.height(8.dp))

        SingleChoiceSegmentedButtonRow(
            modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp),
        ) {
            TaskScope.entries.forEachIndexed { index, item ->
                SegmentedButton(
                    selected = scope == item,
                    onClick = { viewModel.selectScope(item) },
                    shape = SegmentedButtonDefaults.itemShape(index, TaskScope.entries.size),
                ) {
                    Text(
                        when (item) {
                            TaskScope.PENDING -> stringResource(R.string.tasks_scope_pending)
                            TaskScope.COMPLETED -> stringResource(R.string.tasks_scope_completed)
                            TaskScope.ARCHIVED -> stringResource(R.string.tasks_scope_archived)
                        },
                    )
                }
            }
        }

        SyncStatusBar(
            syncState = syncState,
            syncing = syncing,
            error = syncError,
            degraded = degraded,
            modifier = Modifier.padding(horizontal = 16.dp, vertical = 8.dp),
        )

        PullToRefreshBox(
            isRefreshing = syncing,
            onRefresh = viewModel::refresh,
            modifier = Modifier.fillMaxSize(),
        ) {
            if (tasks.isEmpty()) {
                Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
                    EmptyState(
                        title = if (query.isNotBlank()) {
                            stringResource(R.string.tasks_empty_search)
                        } else {
                            when (scope) {
                                TaskScope.PENDING -> stringResource(R.string.tasks_empty_open)
                                TaskScope.COMPLETED -> stringResource(R.string.tasks_empty_completed)
                                TaskScope.ARCHIVED -> stringResource(R.string.tasks_empty_archived)
                            }
                        },
                        subtitle = "",
                    )
                }
            } else {
                LazyColumn(
                    modifier = Modifier.fillMaxSize(),
                    contentPadding = PaddingValues(start = 16.dp, end = 16.dp, top = 4.dp, bottom = 24.dp),
                    verticalArrangement = Arrangement.spacedBy(6.dp),
                ) {
                    items(tasks, key = { it.key }) { task ->
                        TaskRow(task = task, onClick = { onOpenTask(task.key) })
                    }
                }
            }
        }
    }
}

@Composable
private fun TaskRow(task: TaskEntity, onClick: () -> Unit) {
    val locale = LocalConfiguration.current.locales[0]
    Card(
        onClick = onClick,
        modifier = Modifier.fillMaxWidth(),
        colors = CardDefaults.cardColors(
            containerColor = MaterialTheme.colorScheme.surfaceContainerLow,
        ),
    ) {
        Row(
            modifier = Modifier.padding(horizontal = 14.dp, vertical = 12.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            val (icon, tint) = when {
                task.archivedAtUtc != null -> Icons.Outlined.Archive to MaterialTheme.colorScheme.outline
                task.isCompleted -> Icons.Outlined.CheckCircle to MaterialTheme.colorScheme.primary
                else -> Icons.Outlined.RadioButtonUnchecked to MaterialTheme.colorScheme.outline
            }
            Icon(
                imageVector = icon,
                contentDescription = null,
                tint = tint,
                modifier = Modifier.size(24.dp),
            )
            Spacer(Modifier.width(12.dp))
            Column(modifier = Modifier.weight(1f)) {
                Text(
                    text = task.title.ifBlank { stringResource(R.string.label_unknown) },
                    style = MaterialTheme.typography.titleMedium,
                    maxLines = 2,
                    overflow = TextOverflow.Ellipsis,
                )
                if (task.notes.isNotBlank()) {
                    Text(
                        text = task.notes,
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                    )
                }
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Text(
                        text = IsoTime.formatForDisplay(
                            task.archivedAtUtc ?: task.completedAtUtc ?: task.updatedAtUtc,
                            locale,
                        ),
                        style = MaterialTheme.typography.labelSmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                    if (task.attachmentCount > 0) {
                        Spacer(Modifier.width(10.dp))
                        Icon(
                            imageVector = Icons.Outlined.AttachFile,
                            contentDescription = null,
                            modifier = Modifier.size(14.dp),
                            tint = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                        Spacer(Modifier.width(2.dp))
                        Text(
                            text = stringResource(
                                R.string.tasks_attachments_count,
                                task.attachmentCount,
                            ),
                            style = MaterialTheme.typography.labelSmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    }
                }
            }
            Icon(
                imageVector = Icons.Outlined.ChevronRight,
                contentDescription = null,
                tint = MaterialTheme.colorScheme.onSurfaceVariant,
            )
        }
    }
}

@Composable
private fun SyncStatusBar(
    syncState: SyncStateEntity?,
    syncing: Boolean,
    error: UiMessage?,
    degraded: Boolean,
    modifier: Modifier = Modifier,
) {
    val locale = LocalConfiguration.current.locales[0]
    val lastErrorCode = syncState?.lastErrorCode
    val (icon, text, container, content) = when {
        error != null -> SyncBarSpec(
            Icons.Outlined.ErrorOutline,
            error.asString(),
            MaterialTheme.colorScheme.errorContainer,
            MaterialTheme.colorScheme.onErrorContainer,
        )

        syncing -> SyncBarSpec(
            Icons.Outlined.Sync,
            stringResource(R.string.tasks_sync_running),
            MaterialTheme.colorScheme.secondaryContainer,
            MaterialTheme.colorScheme.onSecondaryContainer,
        )

        degraded -> SyncBarSpec(
            Icons.Outlined.CloudOff,
            stringResource(R.string.tasks_sync_degraded),
            MaterialTheme.colorScheme.tertiaryContainer,
            MaterialTheme.colorScheme.onTertiaryContainer,
        )

        lastErrorCode != null -> SyncBarSpec(
            Icons.Outlined.ErrorOutline,
            stringResource(R.string.tasks_sync_failed, lastErrorCode),
            MaterialTheme.colorScheme.errorContainer,
            MaterialTheme.colorScheme.onErrorContainer,
        )

        syncState?.lastSyncedAtEpochMs != null -> SyncBarSpec(
            Icons.Outlined.Sync,
            stringResource(
                R.string.tasks_sync_at,
                IsoTime.formatMillisForDisplay(syncState.lastSyncedAtEpochMs, locale),
            ),
            MaterialTheme.colorScheme.surfaceContainerHigh,
            MaterialTheme.colorScheme.onSurfaceVariant,
        )

        else -> SyncBarSpec(
            Icons.Outlined.CloudOff,
            stringResource(R.string.tasks_sync_never),
            MaterialTheme.colorScheme.surfaceContainerHigh,
            MaterialTheme.colorScheme.onSurfaceVariant,
        )
    }

    Surface(
        modifier = modifier.fillMaxWidth(),
        shape = RoundedCornerShape(12.dp),
        color = container,
        contentColor = content,
    ) {
        Row(
            modifier = Modifier.padding(horizontal = 12.dp, vertical = 8.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Icon(icon, contentDescription = null, modifier = Modifier.size(16.dp))
            Spacer(Modifier.width(8.dp))
            Text(text = text, style = MaterialTheme.typography.labelMedium)
        }
    }
}

private data class SyncBarSpec(
    val icon: androidx.compose.ui.graphics.vector.ImageVector,
    val text: String,
    val container: androidx.compose.ui.graphics.Color,
    val content: androidx.compose.ui.graphics.Color,
)
