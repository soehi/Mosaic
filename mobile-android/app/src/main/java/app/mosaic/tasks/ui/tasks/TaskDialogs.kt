package app.mosaic.tasks.ui.tasks

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.AddTask
import androidx.compose.material.icons.outlined.DeleteOutline
import androidx.compose.material.icons.outlined.EditNote
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.platform.LocalFocusManager
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.unit.dp
import app.mosaic.tasks.R
import app.mosaic.tasks.ui.common.MosaicModalContainer

/** 新建与编辑共用；标题必填，备注可选。[supportingText] 由调用方按会话状态（如本机模式）覆盖。 */
@Composable
fun TaskEditorDialog(
    heading: String,
    initialTitle: String,
    initialNotes: String,
    onDismiss: () -> Unit,
    onConfirm: (title: String, notes: String) -> Unit,
    supportingText: String = stringResource(R.string.task_editor_supporting),
) {
    var title by rememberSaveable { mutableStateOf(initialTitle) }
    var notes by rememberSaveable { mutableStateOf(initialNotes) }
    val titleFocus = remember { FocusRequester() }
    val notesFocus = remember { FocusRequester() }
    val focusManager = LocalFocusManager.current
    val isEditing = heading == stringResource(R.string.task_edit_title)

    LaunchedEffect(Unit) {
        titleFocus.requestFocus()
    }

    MosaicModalContainer(
        title = heading,
        icon = if (isEditing) Icons.Outlined.EditNote else Icons.Outlined.AddTask,
        supportingText = supportingText,
        onDismiss = onDismiss,
        actions = {
            TextButton(
                onClick = onDismiss,
                modifier = Modifier
                    .heightIn(min = 48.dp)
                    .testTag("task_editor_dismiss"),
            ) {
                Text(stringResource(R.string.action_cancel))
            }
            FilledTonalButton(
                onClick = { onConfirm(title, notes) },
                enabled = title.isNotBlank(),
                modifier = Modifier
                    .heightIn(min = 48.dp)
                    .testTag("task_editor_confirm"),
            ) {
                Text(stringResource(R.string.action_save))
            }
        },
    ) {
        Column(
            modifier = Modifier
                .fillMaxWidth()
                .verticalScroll(rememberScrollState()),
            verticalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            OutlinedTextField(
                value = title,
                onValueChange = { title = it },
                modifier = Modifier
                    .fillMaxWidth()
                    .focusRequester(titleFocus)
                    .testTag("task_editor_title"),
                label = { Text(stringResource(R.string.task_field_title)) },
                singleLine = true,
                shape = RoundedCornerShape(16.dp),
                keyboardOptions = KeyboardOptions(imeAction = ImeAction.Next),
                keyboardActions = KeyboardActions(onNext = { notesFocus.requestFocus() }),
            )
            OutlinedTextField(
                value = notes,
                onValueChange = { notes = it },
                modifier = Modifier
                    .fillMaxWidth()
                    .focusRequester(notesFocus)
                    .testTag("task_editor_notes"),
                label = { Text(stringResource(R.string.task_field_notes)) },
                minLines = 4,
                maxLines = 8,
                shape = RoundedCornerShape(16.dp),
                keyboardOptions = KeyboardOptions(imeAction = ImeAction.Done),
                keyboardActions = KeyboardActions(
                    onDone = {
                        if (title.isNotBlank()) {
                            onConfirm(title, notes)
                        } else {
                            focusManager.clearFocus()
                        }
                    },
                ),
            )
        }
    }
}

/** 软删除：本地立即消失，服务端收到 deleted=true 的写命令。 */
@Composable
fun DeleteTaskDialog(onDismiss: () -> Unit, onConfirm: () -> Unit) {
    MosaicModalContainer(
        title = stringResource(R.string.task_delete_title),
        icon = Icons.Outlined.DeleteOutline,
        supportingText = null,
        onDismiss = onDismiss,
        actions = {
            TextButton(
                onClick = onDismiss,
                modifier = Modifier.heightIn(min = 48.dp),
            ) {
                Text(stringResource(R.string.action_cancel))
            }
            FilledTonalButton(
                onClick = onConfirm,
                colors = ButtonDefaults.filledTonalButtonColors(
                    containerColor = MaterialTheme.colorScheme.errorContainer,
                    contentColor = MaterialTheme.colorScheme.onErrorContainer,
                ),
                modifier = Modifier
                    .heightIn(min = 48.dp)
                    .testTag("task_delete_confirm"),
            ) {
                Icon(
                    imageVector = Icons.Outlined.DeleteOutline,
                    contentDescription = null,
                    modifier = Modifier.size(18.dp),
                )
                androidx.compose.foundation.layout.Spacer(Modifier.width(8.dp))
                Text(stringResource(R.string.action_delete))
            }
        },
    ) {
        Text(
            text = stringResource(R.string.task_delete_body),
            style = MaterialTheme.typography.bodyMedium,
        )
    }
}
