package app.mosaic.tasks.ui.pairing

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.outlined.ArrowBack
import androidx.compose.material.icons.outlined.QrCode2
import androidx.compose.material.icons.outlined.QrCodeScanner
import androidx.compose.material3.Button
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SegmentedButton
import androidx.compose.material3.SegmentedButtonDefaults
import androidx.compose.material3.SingleChoiceSegmentedButtonRow
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import app.mosaic.tasks.AppContainer
import app.mosaic.tasks.R
import app.mosaic.tasks.core.config.PairingLink
import app.mosaic.tasks.ui.MosaicViewModelFactory
import app.mosaic.tasks.ui.auth.ServerChoice
import app.mosaic.tasks.ui.UiMessage
import app.mosaic.tasks.ui.common.MessageBanner

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun PairingScreen(
    container: AppContainer,
    initialLink: PairingLink?,
    onClose: () -> Unit,
) {
    val factory = remember(container) { MosaicViewModelFactory(container) }
    val viewModel: PairingViewModel = viewModel(factory = factory)
    val state by viewModel.state.collectAsStateWithLifecycle()

    LaunchedEffect(initialLink) {
        viewModel.prefillLink(initialLink)
    }

    val close = {
        viewModel.close()
        onClose()
    }
    BackHandler(onBack = close)

    val waiting = state.phase as? PairingPhase.Waiting
    val busy = state.phase is PairingPhase.Claiming || waiting != null
    var scanning by rememberSaveable { mutableStateOf(false) }

    if (scanning) {
        QrScannerDialog(
            onDismiss = { scanning = false },
            onScanned = { value ->
                scanning = false
                viewModel.onScanned(value)
            },
        )
    }

    Scaffold(
        topBar = {
            TopAppBar(
                title = { Text(stringResource(R.string.pairing_title)) },
                navigationIcon = {
                    IconButton(onClick = close, modifier = Modifier.size(48.dp)) {
                        Icon(
                            imageVector = Icons.AutoMirrored.Outlined.ArrowBack,
                            contentDescription = stringResource(R.string.action_back),
                        )
                    }
                },
            )
        },
    ) { padding ->
        Column(
            modifier = Modifier
                .fillMaxSize()
                .padding(padding)
                .verticalScroll(rememberScrollState())
                .imePadding()
                .padding(horizontal = 24.dp, vertical = 16.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            Icon(
                imageVector = Icons.Outlined.QrCode2,
                contentDescription = null,
                modifier = Modifier.size(44.dp),
                tint = MaterialTheme.colorScheme.primary,
            )
            Text(
                text = stringResource(R.string.pairing_subtitle),
                style = MaterialTheme.typography.bodyMedium,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )

            Button(
                onClick = { scanning = true },
                modifier = Modifier.fillMaxWidth().height(52.dp),
                enabled = !busy,
            ) {
                Icon(
                    imageVector = Icons.Outlined.QrCodeScanner,
                    contentDescription = null,
                    modifier = Modifier.size(20.dp),
                )
                Spacer(Modifier.width(8.dp))
                Text(stringResource(R.string.pairing_scan_button))
            }

            SingleChoiceSegmentedButtonRow(modifier = Modifier.fillMaxWidth()) {
                ServerChoice.entries.forEachIndexed { index, choice ->
                    SegmentedButton(
                        selected = state.serverChoice == choice,
                        onClick = { viewModel.setServerChoice(choice) },
                        shape = SegmentedButtonDefaults.itemShape(index, ServerChoice.entries.size),
                        enabled = !busy,
                        modifier = Modifier
                            .heightIn(min = 48.dp)
                            .testTag(
                                when (choice) {
                                    ServerChoice.DEFAULT -> "pairing_server_default"
                                    ServerChoice.OTHER -> "pairing_server_other"
                                },
                            ),
                    ) {
                        Text(
                            when (choice) {
                                ServerChoice.DEFAULT -> stringResource(R.string.server_choice_default)
                                ServerChoice.OTHER -> stringResource(R.string.server_choice_other)
                            },
                        )
                    }
                }
            }

            if (state.serverChoice == ServerChoice.OTHER) {
                OutlinedTextField(
                    value = state.serverAddress,
                    onValueChange = viewModel::onServerChanged,
                    modifier = Modifier.fillMaxWidth().testTag("pairing_server"),
                    label = { Text(stringResource(R.string.pairing_server_label)) },
                    singleLine = true,
                    enabled = !busy,
                    keyboardOptions = KeyboardOptions(
                        keyboardType = KeyboardType.Uri,
                        imeAction = androidx.compose.ui.text.input.ImeAction.Next,
                    ),
                )
            } else {
                Text(
                    text = stringResource(R.string.auth_server_default_note),
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
            }

            OutlinedTextField(
                value = state.reference,
                onValueChange = viewModel::onReferenceChanged,
                modifier = Modifier.fillMaxWidth(),
                label = { Text(stringResource(R.string.pairing_reference_label)) },
                singleLine = true,
                enabled = !busy,
                keyboardOptions = KeyboardOptions(
                    keyboardType = KeyboardType.Ascii,
                    imeAction = androidx.compose.ui.text.input.ImeAction.Done,
                ),
            )

            if (waiting == null) {
                Button(
                    onClick = viewModel::start,
                    modifier = Modifier.fillMaxWidth().height(52.dp),
                    enabled = state.phase !is PairingPhase.Claiming,
                ) {
                    if (state.phase is PairingPhase.Claiming) {
                        CircularProgressIndicator(
                            modifier = Modifier.size(20.dp),
                            strokeWidth = 2.dp,
                            color = MaterialTheme.colorScheme.onPrimary,
                        )
                    } else {
                        Text(stringResource(R.string.pairing_start))
                    }
                }
            }

            when (val phase = state.phase) {
                is PairingPhase.Waiting -> PairingCodeCard(phase)
                is PairingPhase.Failed -> MessageBanner(message = phase.message, isError = true)
                PairingPhase.Denied -> MessageBanner(
                    message = UiMessage.code(R.string.pairing_denied),
                    isError = true,
                )

                PairingPhase.Expired -> MessageBanner(
                    message = UiMessage.code(R.string.pairing_expired),
                    isError = true,
                )

                PairingPhase.Approved -> MessageBanner(
                    message = UiMessage.code(R.string.pairing_approved),
                    isError = false,
                )

                PairingPhase.Idle, PairingPhase.Claiming -> Unit
            }

            if (busy) {
                OutlinedButton(
                    onClick = viewModel::cancel,
                    modifier = Modifier.fillMaxWidth(),
                ) {
                    Text(stringResource(R.string.pairing_cancel))
                }
            }

            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.Center,
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Text(
                    text = stringResource(R.string.pairing_code_hint),
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                    textAlign = TextAlign.Center,
                )
            }
            Spacer(Modifier.height(24.dp))
        }
    }
}

@Composable
private fun PairingCodeCard(phase: PairingPhase.Waiting) {
    Surface(
        modifier = Modifier.fillMaxWidth(),
        shape = MaterialTheme.shapes.large,
        color = MaterialTheme.colorScheme.primaryContainer,
        contentColor = MaterialTheme.colorScheme.onPrimaryContainer,
    ) {
        Column(
            modifier = Modifier.padding(horizontal = 24.dp, vertical = 24.dp),
            horizontalAlignment = Alignment.CenterHorizontally,
            verticalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            Text(
                text = stringResource(R.string.pairing_code_caption),
                style = MaterialTheme.typography.labelLarge,
            )
            Text(
                text = phase.shortCode.chunked(3).joinToString(" "),
                style = MaterialTheme.typography.displayMedium,
                fontFamily = FontFamily.Monospace,
                letterSpacing = 2.sp,
            )
            Row(verticalAlignment = Alignment.CenterVertically) {
                CircularProgressIndicator(
                    modifier = Modifier.size(16.dp),
                    strokeWidth = 2.dp,
                    color = MaterialTheme.colorScheme.onPrimaryContainer,
                )
                Spacer(Modifier.width(8.dp))
                Text(
                    text = stringResource(R.string.pairing_waiting),
                    style = MaterialTheme.typography.bodyMedium,
                )
            }
        }
    }
}
