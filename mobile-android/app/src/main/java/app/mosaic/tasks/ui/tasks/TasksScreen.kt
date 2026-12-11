package app.mosaic.tasks.ui.tasks

import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.heightIn
import androidx.compose.ui.semantics.Role
import org.json.JSONObject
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
import androidx.compose.foundation.lazy.LazyListState
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.outlined.Sort
import androidx.compose.material.icons.outlined.Add
import androidx.compose.material.icons.outlined.Archive
import androidx.compose.material.icons.outlined.AttachFile
import androidx.compose.material.icons.outlined.CheckCircle
import androidx.compose.material.icons.outlined.ChevronRight
import androidx.compose.material.icons.outlined.Close
import androidx.compose.material.icons.outlined.CloudOff
import androidx.compose.material.icons.outlined.CloudUpload
import androidx.compose.material.icons.outlined.ErrorOutline
import androidx.compose.material.icons.outlined.RadioButtonUnchecked
import androidx.compose.material.icons.outlined.Refresh
import androidx.compose.material.icons.outlined.Schedule
import androidx.compose.material.icons.outlined.Search
import androidx.compose.material.icons.outlined.Sync
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FloatingActionButton
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.SegmentedButton
import androidx.compose.material3.SegmentedButtonDefaults
import androidx.compose.material3.SingleChoiceSegmentedButtonRow
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.pulltorefresh.PullToRefreshBox
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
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
import app.mosaic.tasks.core.data.TaskConflict
import app.mosaic.tasks.core.data.TaskMutations
import app.mosaic.tasks.core.data.TaskSortOrder
import app.mosaic.tasks.core.data.db.OutboxEntity
import app.mosaic.tasks.core.data.db.SyncStateEntity
import app.mosaic.tasks.core.data.db.TaskEntity
import app.mosaic.tasks.core.model.TaskScope
import app.mosaic.tasks.core.util.IsoTime
import app.mosaic.tasks.ui.MosaicViewModelFactory
import app.mosaic.tasks.ui.UiMessage
import app.mosaic.tasks.ui.common.EmptyState
import app.mosaic.tasks.ui.common.MosaicModalContainer
import app.mosaic.tasks.ui.common.asString

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun TasksScreen(
    factory: MosaicViewModelFactory,
    onOpenTask: (String) -> Unit,
) {
    val viewModel: TasksViewModel = viewModel(factory = factory)
    val localMode = viewModel.isLocal

    val tasks by viewModel.tasks.collectAsStateWithLifecycle()
    val scope by viewModel.selectedScope.collectAsStateWithLifecycle()
    val query by viewModel.searchQuery.collectAsStateWithLifecycle()
    val sortOrder by viewModel.sortOrder.collectAsStateWithLifecycle()
    val syncState by viewModel.syncState.collectAsStateWithLifecycle()
    val syncing by viewModel.syncing.collectAsStateWithLifecycle()
    val syncError by viewModel.syncError.collectAsStateWithLifecycle()
    val session by viewModel.sessionState.collectAsStateWithLifecycle()
    val outbox by viewModel.outbox.collectAsStateWithLifecycle()
    val conflict by viewModel.conflict.collectAsStateWithLifecycle()
    val message by viewModel.message.collectAsStateWithLifecycle()
    val scrollToTop by viewModel.scrollToTop.collectAsStateWithLifecycle()
    val listState = rememberLazyListState()
    val snackbarHostState = remember { SnackbarHostState() }
    var creating by rememberSaveable { mutableStateOf(false) }
    var showingOutbox by remember { mutableStateOf(false) }
    val canShowOutbox = viewModel.isCurrentAccount(session)
    val visibleOutbox = if (canShowOutbox) outbox else emptyList()

    // 完成状态乐观写入失败时回滚并提示；本机模式没有同步栏，Snackbar 是唯一反馈。
    message?.let { current ->
        val text = current.asString()
        LaunchedEffect(current) {
            snackbarHostState.showSnackbar(text)
            viewModel.consumeMessage()
        }
    }

    LaunchedEffect(canShowOutbox) {
        if (!canShowOutbox) showingOutbox = false
    }
    if (showingOutbox && canShowOutbox) {
        OutboxDetailsDialog(visibleOutbox, onDismiss = { showingOutbox = false })
    }

    LaunchedEffect(scrollToTop) {
        if (scrollToTop > 0) listState.animateScrollToItem(0)
    }
    val degraded = (session as? SessionState.Active)?.degraded == true

    if (creating) {
        TaskEditorDialog(
            heading = stringResource(R.string.tasks_new_task),
            initialTitle = "",
            initialNotes = "",
            onDismiss = { creating = false },
            onConfirm = { title, notes ->
                creating = false
                viewModel.create(title, notes)
            },
            supportingText = stringResource(
                if (localMode) R.string.task_editor_supporting_local else R.string.task_editor_supporting,
            ),
        )
    }

    Box(modifier = Modifier.fillMaxSize()) {
        Column(modifier = Modifier.fillMaxSize()) {
        TopAppBar(
            title = { Text(stringResource(R.string.tasks_title)) },
            actions = {
                SortToggleButton(sortOrder = sortOrder, onToggle = viewModel::toggleSortOrder)
                // 本机模式没有服务端可同步，隐藏手动同步入口。
                if (!localMode) {
                    IconButton(
                        onClick = viewModel::refresh,
                        enabled = !syncing,
                        modifier = Modifier.size(48.dp),
                    ) {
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
                    IconButton(
                        onClick = { viewModel.setQuery("") },
                        modifier = Modifier.size(48.dp),
                    ) {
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
                    modifier = Modifier.heightIn(min = 48.dp),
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

        if (localMode) {
            // 常驻说明替代同步状态条：本机模式没有同步、失败或冲突提示。
            LocalModeBar(modifier = Modifier.padding(horizontal = 16.dp, vertical = 8.dp))
        } else {
            SyncStatusBar(
                syncState = syncState,
                syncing = syncing,
                failedCount = visibleOutbox.count {
                    it.status == OutboxEntity.FAILED || it.status == OutboxEntity.CONFLICT
                },
                pendingCount = visibleOutbox.count {
                    it.status == OutboxEntity.PENDING || it.status == OutboxEntity.SENDING
                },
                onOpenOutbox = { showingOutbox = true },
                error = syncError,
                degraded = degraded,
                modifier = Modifier.padding(horizontal = 16.dp, vertical = 8.dp),
            )
        }

        androidx.compose.animation.AnimatedVisibility(
            visible = !localMode && conflict != null,
            enter = androidx.compose.animation.expandVertically(
                animationSpec = app.mosaic.tasks.ui.MosaicMotion.spatialSpec(),
            ) + androidx.compose.animation.fadeIn(
                animationSpec = app.mosaic.tasks.ui.MosaicMotion.effectsSpec(),
            ),
            exit = androidx.compose.animation.shrinkVertically(
                animationSpec = app.mosaic.tasks.ui.MosaicMotion.spatialSpec(),
            ) + androidx.compose.animation.fadeOut(
                animationSpec = app.mosaic.tasks.ui.MosaicMotion.effectsSpec(),
            ),
        ) {
            conflict?.let { current ->
                ConflictBanner(
                    conflict = current,
                    onUseServer = { viewModel.resolveConflict(current.operationId, useServer = true) },
                    onKeepLocal = { viewModel.resolveConflict(current.operationId, useServer = false) },
                    modifier = Modifier.padding(horizontal = 16.dp, vertical = 4.dp),
                )
            }
        }

        if (localMode) {
            // 本机模式没有可同步的服务端，收起下拉刷新手势，避免用户误以为在同步。
            TasksListContent(
                tasks = tasks,
                query = query,
                scope = scope,
                listState = listState,
                onOpenTask = onOpenTask,
                onToggleCompleted = { key, completed -> viewModel.setCompleted(key, completed) },
            )
        } else {
            PullToRefreshBox(
                isRefreshing = syncing,
                onRefresh = viewModel::refresh,
                modifier = Modifier.fillMaxSize(),
            ) {
                TasksListContent(
                    tasks = tasks,
                    query = query,
                    scope = scope,
                    listState = listState,
                    onOpenTask = onOpenTask,
                    onToggleCompleted = { key, completed -> viewModel.setCompleted(key, completed) },
                )
            }
        }
        }

        FloatingActionButton(
            onClick = { creating = true },
            modifier = Modifier
                .align(Alignment.BottomEnd)
                .padding(20.dp)
                .testTag("tasks_add"),
        ) {
            Icon(
                imageVector = Icons.Outlined.Add,
                contentDescription = stringResource(R.string.tasks_new_task),
            )
        }

        SnackbarHost(
            hostState = snackbarHostState,
            modifier = Modifier
                .align(Alignment.BottomCenter)
                .padding(start = 16.dp, end = 16.dp, bottom = 88.dp),
        )
    }
}

@Composable
private fun SortToggleButton(sortOrder: TaskSortOrder, onToggle: () -> Unit) {
    TextButton(
        onClick = onToggle,
        modifier = Modifier.heightIn(min = 48.dp).testTag("tasks_sort_toggle"),
    ) {
        Icon(
            imageVector = if (sortOrder == TaskSortOrder.UPDATED) {
                Icons.Outlined.Schedule
            } else {
                Icons.AutoMirrored.Outlined.Sort
            },
            contentDescription = null,
            modifier = Modifier.size(18.dp),
        )
        Spacer(Modifier.width(4.dp))
        Text(
            text = stringResource(
                if (sortOrder == TaskSortOrder.UPDATED) {
                    R.string.tasks_sort_by_updated
                } else {
                    R.string.tasks_sort_by_title
                },
            ),
        )
    }
}

@Composable
private fun ConflictBanner(
    conflict: OutboxEntity,
    onUseServer: () -> Unit,
    onKeepLocal: () -> Unit,
    modifier: Modifier = Modifier,
) {
    val view = remember(conflict.conflictJson) { TaskConflict.parse(conflict.conflictJson) }
    val serverTitle = view.serverTitle
    val deleted = view.serverDeleted
    Card(
        modifier = modifier.fillMaxWidth(),
        colors = CardDefaults.cardColors(
            containerColor = MaterialTheme.colorScheme.errorContainer,
            contentColor = MaterialTheme.colorScheme.onErrorContainer,
        ),
    ) {
        Column(modifier = Modifier.padding(horizontal = 14.dp, vertical = 10.dp)) {
            Text(
                text = stringResource(R.string.tasks_conflict_title),
                style = MaterialTheme.typography.titleSmall,
            )
            Spacer(Modifier.height(4.dp))
            Text(
                text = when {
                    deleted -> stringResource(R.string.tasks_conflict_server_deleted)
                    serverTitle != null -> stringResource(R.string.tasks_conflict_server_version, serverTitle)
                    else -> stringResource(R.string.tasks_conflict_server_changed)
                },
                style = MaterialTheme.typography.bodySmall,
            )
            Row(horizontalArrangement = Arrangement.End, modifier = Modifier.fillMaxWidth()) {
                TextButton(
                    onClick = onUseServer,
                    modifier = Modifier.heightIn(min = 48.dp),
                ) {
                    Text(stringResource(R.string.tasks_conflict_use_server))
                }
                TextButton(
                    onClick = onKeepLocal,
                    modifier = Modifier.heightIn(min = 48.dp),
                ) {
                    Text(stringResource(R.string.tasks_conflict_keep_local))
                }
            }
        }
    }
}

@Composable
internal fun TaskRow(
    task: TaskEntity,
    onClick: () -> Unit,
    onToggleCompleted: () -> Unit,
    modifier: Modifier = Modifier,
) {
    val locale = LocalConfiguration.current.locales[0]
    Card(
        onClick = onClick,
        modifier = modifier.fillMaxWidth().heightIn(min = 48.dp).testTag("task_row"),
        colors = CardDefaults.cardColors(
            containerColor = MaterialTheme.colorScheme.surfaceContainerLow,
        ),
    ) {
        Row(
            modifier = Modifier.padding(start = 6.dp, end = 14.dp, top = 6.dp, bottom = 6.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            val (icon, tint) = when {
                task.archivedAtUtc != null -> Icons.Outlined.Archive to MaterialTheme.colorScheme.outline
                task.isCompleted -> Icons.Outlined.CheckCircle to MaterialTheme.colorScheme.primary
                else -> Icons.Outlined.RadioButtonUnchecked to MaterialTheme.colorScheme.outline
            }
            if (task.archivedAtUtc != null) {
                Box(modifier = Modifier.size(48.dp), contentAlignment = Alignment.Center) {
                    Icon(
                        imageVector = icon,
                        contentDescription = null,
                        tint = tint,
                        modifier = Modifier.size(24.dp),
                    )
                }
            } else {
                IconButton(
                    onClick = onToggleCompleted,
                    modifier = Modifier.size(48.dp).testTag("task_toggle_completed"),
                ) {
                    Icon(
                        imageVector = icon,
                        contentDescription = stringResource(
                            if (task.isCompleted) R.string.task_mark_open else R.string.task_mark_completed,
                        ),
                        tint = tint,
                        modifier = Modifier.size(24.dp),
                    )
                }
            }
            Spacer(Modifier.width(2.dp))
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
internal fun OutboxDetailsDialog(operations: List<OutboxEntity>, onDismiss: () -> Unit) {
    MosaicModalContainer(
        title = stringResource(R.string.outbox_title),
        icon = Icons.Outlined.CloudUpload,
        supportingText = null,
        onDismiss = onDismiss,
        actions = {
            TextButton(
                onClick = onDismiss,
                modifier = Modifier.heightIn(min = 48.dp),
            ) {
                Text(stringResource(R.string.action_close))
            }
        },
    ) {
        if (operations.isEmpty()) {
            Text(stringResource(R.string.outbox_empty))
        } else {
            LazyColumn(
                modifier = Modifier.fillMaxWidth().heightIn(max = 360.dp).testTag("outbox_operations"),
                verticalArrangement = Arrangement.spacedBy(12.dp),
            ) {
                items(operations, key = { it.operationId }) { operation ->
                    val title = remember(operation.payloadJson) {
                        operation.payloadJson?.let { payload ->
                            runCatching { JSONObject(payload).opt("title") as? String }.getOrNull()
                        }?.takeIf { it.isNotBlank() }
                    }
                    val operationLabel = stringResource(
                        if (operation.deleted) R.string.outbox_operation_delete else R.string.outbox_operation_save,
                    )
                    val status = stringResource(when (operation.status) {
                        OutboxEntity.PENDING -> R.string.outbox_status_pending
                        OutboxEntity.SENDING -> R.string.outbox_status_sending
                        OutboxEntity.CONFLICT -> R.string.outbox_status_conflict
                        OutboxEntity.FAILED -> R.string.outbox_status_failed
                        else -> R.string.outbox_status_unknown
                    })
                    Column {
                        if (title != null) Text(title, style = MaterialTheme.typography.titleSmall)
                        Text(
                            stringResource(R.string.outbox_task_key, operation.taskKey),
                            style = MaterialTheme.typography.bodySmall,
                        )
                        Text(
                            stringResource(R.string.outbox_operation_status, operationLabel, status),
                            style = MaterialTheme.typography.labelMedium,
                        )
                    }
                }
            }
        }
    }
}

@Composable
internal fun LocalModeBar(modifier: Modifier = Modifier) {
    Surface(
        shape = RoundedCornerShape(12.dp),
        color = MaterialTheme.colorScheme.secondaryContainer,
        contentColor = MaterialTheme.colorScheme.onSecondaryContainer,
        modifier = modifier.fillMaxWidth().testTag("tasks_local_mode"),
    ) {
        Row(
            modifier = Modifier.padding(horizontal = 12.dp, vertical = 8.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Icon(
                imageVector = Icons.Outlined.CloudOff,
                contentDescription = null,
                modifier = Modifier.size(16.dp),
            )
            Spacer(Modifier.width(8.dp))
            Text(
                text = stringResource(R.string.tasks_local_mode_banner),
                style = MaterialTheme.typography.labelMedium,
            )
        }
    }
}

@Composable
internal fun SyncStatusBar(
    syncState: SyncStateEntity?,
    syncing: Boolean,
    failedCount: Int,
    pendingCount: Int,
    onOpenOutbox: () -> Unit,
    error: UiMessage?,
    degraded: Boolean,
    modifier: Modifier = Modifier,
) {
    val locale = LocalConfiguration.current.locales[0]
    val lastErrorCode = syncState?.lastErrorCode
    val (icon, text, container, content) = when {
        // 失败与冲突优先：只要 outbox 里有真实错误，就不能再用「待同步」把它们盖住。
        failedCount > 0 -> SyncBarSpec(
            Icons.Outlined.ErrorOutline,
            stringResource(R.string.tasks_sync_attention, failedCount),
            MaterialTheme.colorScheme.errorContainer,
            MaterialTheme.colorScheme.onErrorContainer,
        )

        syncing -> SyncBarSpec(
            Icons.Outlined.Sync,
            stringResource(R.string.tasks_sync_running),
            MaterialTheme.colorScheme.secondaryContainer,
            MaterialTheme.colorScheme.onSecondaryContainer,
        )

        pendingCount > 0 -> SyncBarSpec(
            Icons.Outlined.CloudUpload,
            stringResource(R.string.tasks_offline_pending, pendingCount),
            MaterialTheme.colorScheme.tertiaryContainer,
            MaterialTheme.colorScheme.onTertiaryContainer,
        )

        error != null -> SyncBarSpec(
            Icons.Outlined.ErrorOutline,
            error.asString(),
            MaterialTheme.colorScheme.errorContainer,
            MaterialTheme.colorScheme.onErrorContainer,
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

    val openable = failedCount > 0 || pendingCount > 0
    val actionModifier = if (openable) {
        Modifier.heightIn(min = 48.dp).testTag("outbox_open").clickable(
            onClickLabel = stringResource(R.string.outbox_title),
            role = Role.Button,
            onClick = onOpenOutbox,
        )
    } else {
        Modifier
    }
    Surface(
        modifier = modifier.fillMaxWidth(),
        shape = RoundedCornerShape(12.dp),
        color = container,
        contentColor = content,
    ) {
        Row(
            modifier = Modifier.then(actionModifier).padding(horizontal = 12.dp, vertical = 8.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Icon(icon, contentDescription = null, modifier = Modifier.size(16.dp))
            Spacer(Modifier.width(8.dp))
            Column(Modifier.weight(1f)) {
                Text(text = text, style = MaterialTheme.typography.labelMedium)
                if (syncing && pendingCount > 0) {
                    Text(
                        stringResource(R.string.tasks_offline_pending, pendingCount),
                        style = MaterialTheme.typography.labelMedium,
                    )
                }
            }
            if (openable) Icon(Icons.Outlined.ChevronRight, contentDescription = null)
        }
    }
}

private data class SyncBarSpec(
    val icon: androidx.compose.ui.graphics.vector.ImageVector,
    val text: String,
    val container: androidx.compose.ui.graphics.Color,
    val content: androidx.compose.ui.graphics.Color,
)

/** 任务列表主体；本机模式与可下拉刷新两种外壳共用，避免复制空态/条目逻辑。 */
@Composable
private fun TasksListContent(
    tasks: List<TaskEntity>,
    query: String,
    scope: TaskScope,
    listState: LazyListState,
    onOpenTask: (String) -> Unit,
    onToggleCompleted: (String, Boolean) -> Unit,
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
            state = listState,
            modifier = Modifier.fillMaxSize(),
            contentPadding = PaddingValues(start = 16.dp, end = 16.dp, top = 4.dp, bottom = 96.dp),
            verticalArrangement = Arrangement.spacedBy(6.dp),
        ) {
            items(tasks, key = { it.key }) { task ->
                TaskRow(
                    task = task,
                    onClick = { onOpenTask(task.key) },
                    onToggleCompleted = { onToggleCompleted(task.key, !task.isCompleted) },
                    modifier = Modifier.animateItem(
                        fadeInSpec = null,
                        placementSpec = app.mosaic.tasks.ui.MosaicMotion.spatialSpec(),
                        fadeOutSpec = null,
                    ),
                )
            }
        }
    }
}
