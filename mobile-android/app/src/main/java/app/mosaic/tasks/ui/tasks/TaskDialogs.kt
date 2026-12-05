package app.mosaic.tasks.ui.tasks

import androidx.activity.BackEventCompat
import androidx.activity.compose.LocalOnBackPressedDispatcherOwner
import androidx.activity.compose.PredictiveBackHandler
import androidx.activity.findViewTreeOnBackPressedDispatcherOwner
import androidx.compose.animation.core.Animatable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.DialogProperties
import app.mosaic.tasks.R
import app.mosaic.tasks.ui.MosaicMotion
import kotlin.math.abs
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.withContext

/** 新建与编辑共用；标题必填，备注可选。 */
@Composable
fun TaskEditorDialog(
    heading: String,
    initialTitle: String,
    initialNotes: String,
    onDismiss: () -> Unit,
    onConfirm: (title: String, notes: String) -> Unit,
) {
    var title by rememberSaveable { mutableStateOf(initialTitle) }
    var notes by rememberSaveable { mutableStateOf(initialNotes) }
    val backProgress = remember { Animatable(0f) }
    val returnSpec = MosaicMotion.spatialSpec<Float>()
    val dismissSpec = MosaicMotion.effectsSpec<Float>()

    AlertDialog(
        onDismissRequest = onDismiss,
        properties = DialogProperties(dismissOnBackPress = false),
        modifier = Modifier.graphicsLayer {
            val progress = abs(backProgress.value).coerceIn(0f, 1f)
            translationX = backProgress.value.coerceIn(-1f, 1f) * size.width * 0.12f
            scaleX = 1f - progress * 0.12f
            scaleY = scaleX
            alpha = 1f - progress
        },
        title = { Text(heading) },
        text = {
            // 弹窗有独立的返回分发器，沿用外层 Activity 的 owner 会把回调注册到错误窗口。
            val dialogOwner = requireNotNull(LocalView.current.findViewTreeOnBackPressedDispatcherOwner())
            CompositionLocalProvider(LocalOnBackPressedDispatcherOwner provides dialogOwner) {
                PredictiveBackHandler { events ->
                    var direction = 1f
                    try {
                        events.collect { event ->
                            direction = if (event.swipeEdge == BackEventCompat.EDGE_RIGHT) -1f else 1f
                            backProgress.snapTo(event.progress * direction)
                        }
                    } catch (cancelled: CancellationException) {
                        withContext(NonCancellable) { backProgress.animateTo(0f, returnSpec) }
                        throw cancelled
                    }
                    backProgress.animateTo(direction, dismissSpec)
                    onDismiss()
                }
            }
            Column(verticalArrangement = Arrangement.spacedBy(12.dp)) {
                OutlinedTextField(
                    value = title,
                    onValueChange = { title = it },
                    modifier = Modifier.fillMaxWidth().testTag("task_editor_title"),
                    label = { Text(stringResource(R.string.task_field_title)) },
                    singleLine = true,
                )
                OutlinedTextField(
                    value = notes,
                    onValueChange = { notes = it },
                    modifier = Modifier.fillMaxWidth().testTag("task_editor_notes"),
                    label = { Text(stringResource(R.string.task_field_notes)) },
                    minLines = 3,
                    maxLines = 6,
                )
            }
        },
        confirmButton = {
            TextButton(
                onClick = { onConfirm(title, notes) },
                enabled = title.isNotBlank(),
                modifier = Modifier.testTag("task_editor_confirm"),
            ) {
                Text(stringResource(R.string.action_save))
            }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) {
                Text(stringResource(R.string.action_cancel))
            }
        },
    )
}

/** 软删除：本地立即消失，服务端收到 deleted=true 的写命令。 */
@Composable
fun DeleteTaskDialog(onDismiss: () -> Unit, onConfirm: () -> Unit) {
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(stringResource(R.string.task_delete_title)) },
        text = { Text(stringResource(R.string.task_delete_body)) },
        confirmButton = {
            TextButton(
                onClick = onConfirm,
                modifier = Modifier.testTag("task_delete_confirm"),
            ) {
                Text(stringResource(R.string.action_delete))
            }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) {
                Text(stringResource(R.string.action_cancel))
            }
        },
    )
}
