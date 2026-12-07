package app.mosaic.tasks.ui.auth

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawing
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.CloudOff
import androidx.compose.material.icons.outlined.GridView
import androidx.compose.material.icons.outlined.QrCodeScanner
import androidx.compose.material.icons.outlined.Visibility
import androidx.compose.material.icons.outlined.VisibilityOff
import androidx.compose.material3.Button
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.SegmentedButton
import androidx.compose.material3.SegmentedButtonDefaults
import androidx.compose.material3.SingleChoiceSegmentedButtonRow
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.text.input.VisualTransformation
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import app.mosaic.tasks.AppContainer
import app.mosaic.tasks.BuildConfig
import app.mosaic.tasks.core.config.PairingLink
import app.mosaic.tasks.R
import app.mosaic.tasks.ui.MosaicViewModelFactory
import app.mosaic.tasks.ui.common.MessageBanner
import app.mosaic.tasks.ui.pairing.PairingScreen
import kotlinx.coroutines.flow.MutableStateFlow

@Composable
fun AuthFlow(
    container: AppContainer,
    pendingPairing: MutableStateFlow<PairingLink?>,
    expired: Boolean,
) {
    val deepLink by pendingPairing.collectAsStateWithLifecycle()
    var pairing by rememberSaveable { mutableStateOf(false) }

    androidx.compose.runtime.LaunchedEffect(deepLink) {
        if (deepLink != null) pairing = true
    }

    if (pairing) {
        PairingScreen(
            container = container,
            initialLink = deepLink,
            onClose = {
                pairing = false
                pendingPairing.value = null
            },
        )
    } else {
        AuthScreen(
            container = container,
            expired = expired,
            onOpenPairing = { pairing = true },
        )
    }
}

@Composable
private fun AuthScreen(
    container: AppContainer,
    expired: Boolean,
    onOpenPairing: () -> Unit,
) {
    val factory = remember(container) { MosaicViewModelFactory(container) }
    val viewModel: AuthViewModel = viewModel(factory = factory)
    val state by viewModel.state.collectAsStateWithLifecycle()
    var passwordVisible by rememberSaveable { mutableStateOf(false) }
    var confirmVisible by rememberSaveable { mutableStateOf(false) }

    val suggested = remember {
        BuildConfig.SUGGESTED_SERVER.takeIf { it.isNotBlank() } ?: "https://mosaic.example.com"
    }

    Column(
        modifier = Modifier
            .fillMaxSize()
            .verticalScroll(rememberScrollState())
            .windowInsetsPadding(WindowInsets.safeDrawing)
            .imePadding()
            .padding(horizontal = 24.dp, vertical = 16.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        Spacer(Modifier.height(24.dp))
        Icon(
            imageVector = Icons.Outlined.GridView,
            contentDescription = null,
            modifier = Modifier.size(48.dp),
            tint = MaterialTheme.colorScheme.primary,
        )
        Text(stringResource(R.string.auth_title), style = MaterialTheme.typography.headlineMedium)
        Text(
            text = stringResource(R.string.auth_subtitle),
            style = MaterialTheme.typography.bodyMedium,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
        )
        Spacer(Modifier.height(8.dp))

        if (expired) {
            MessageBanner(
                message = app.mosaic.tasks.ui.UiMessage.code(R.string.auth_expired_banner),
                isError = true,
            )
        }

        SingleChoiceSegmentedButtonRow(modifier = Modifier.fillMaxWidth()) {
            ServerChoice.entries.forEachIndexed { index, choice ->
                SegmentedButton(
                    selected = state.serverChoice == choice,
                    onClick = { viewModel.setServerChoice(choice) },
                    shape = SegmentedButtonDefaults.itemShape(index, ServerChoice.entries.size),
                    enabled = !state.busy,
                    modifier = Modifier
                        .heightIn(min = 48.dp)
                        .testTag(
                            when (choice) {
                                ServerChoice.DEFAULT -> "auth_server_default"
                                ServerChoice.OTHER -> "auth_server_other"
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
                modifier = Modifier.fillMaxWidth().testTag("auth_server"),
                label = { Text(stringResource(R.string.auth_server_label)) },
                placeholder = { Text(suggested) },
                singleLine = true,
                keyboardOptions = KeyboardOptions(
                    keyboardType = KeyboardType.Uri,
                    imeAction = ImeAction.Next,
                ),
                supportingText = {
                    Text(
                        text = stringResource(R.string.auth_server_help),
                        style = MaterialTheme.typography.bodySmall,
                    )
                },
            )
        } else {
            Text(
                text = stringResource(R.string.auth_server_default_note),
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
        }

        SingleChoiceSegmentedButtonRow(modifier = Modifier.fillMaxWidth()) {
            AuthMode.entries.forEachIndexed { index, mode ->
                SegmentedButton(
                    selected = state.mode == mode,
                    onClick = { viewModel.setMode(mode) },
                    shape = SegmentedButtonDefaults.itemShape(index, AuthMode.entries.size),
                    enabled = !state.busy,
                    modifier = Modifier.heightIn(min = 48.dp),
                ) {
                    Text(
                        when (mode) {
                            AuthMode.LOGIN -> stringResource(R.string.auth_mode_login)
                            AuthMode.REGISTER -> stringResource(R.string.auth_mode_register)
                            AuthMode.FORGOT -> stringResource(R.string.auth_mode_forgot)
                        },
                    )
                }
            }
        }

        OutlinedTextField(
            value = state.email,
            onValueChange = viewModel::onEmailChanged,
            modifier = Modifier.fillMaxWidth().testTag("auth_email"),
            label = { Text(stringResource(R.string.auth_email_label)) },
            singleLine = true,
            enabled = !state.busy,
            keyboardOptions = KeyboardOptions(
                keyboardType = KeyboardType.Email,
                imeAction = ImeAction.Next,
            ),
        )

        if (state.mode == AuthMode.REGISTER) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                OutlinedTextField(
                    value = state.code,
                    onValueChange = viewModel::onCodeChanged,
                    modifier = Modifier.weight(1f),
                    label = { Text(stringResource(R.string.auth_code_label)) },
                    singleLine = true,
                    enabled = !state.busy,
                    keyboardOptions = KeyboardOptions(
                        keyboardType = KeyboardType.Number,
                        imeAction = ImeAction.Next,
                    ),
                )
                Spacer(Modifier.width(8.dp))
                OutlinedButton(
                    onClick = viewModel::requestRegisterCode,
                    enabled = !state.busy,
                ) {
                    Text(stringResource(R.string.auth_send_register_code))
                }
            }
        }

        if (state.mode == AuthMode.FORGOT) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                OutlinedTextField(
                    value = state.code,
                    onValueChange = viewModel::onCodeChanged,
                    modifier = Modifier.weight(1f),
                    label = { Text(stringResource(R.string.auth_code_label)) },
                    singleLine = true,
                    enabled = !state.busy,
                    keyboardOptions = KeyboardOptions(
                        keyboardType = KeyboardType.Number,
                        imeAction = ImeAction.Next,
                    ),
                )
                Spacer(Modifier.width(8.dp))
                OutlinedButton(
                    onClick = viewModel::requestResetCode,
                    enabled = !state.busy,
                ) {
                    Text(stringResource(R.string.auth_send_reset_code))
                }
            }
        }

        OutlinedTextField(
            value = state.password,
            onValueChange = viewModel::onPasswordChanged,
            modifier = Modifier.fillMaxWidth().testTag("auth_password"),
            label = {
                Text(
                    if (state.mode == AuthMode.FORGOT) {
                        stringResource(R.string.auth_password_label)
                    } else {
                        stringResource(R.string.auth_password_label)
                    },
                )
            },
            singleLine = true,
            enabled = !state.busy,
            visualTransformation = if (passwordVisible) {
                VisualTransformation.None
            } else {
                PasswordVisualTransformation()
            },
            trailingIcon = {
                IconButton(
                    onClick = { passwordVisible = !passwordVisible },
                    modifier = Modifier.size(48.dp),
                ) {
                    Icon(
                        imageVector = if (passwordVisible) {
                            Icons.Outlined.VisibilityOff
                        } else {
                            Icons.Outlined.Visibility
                        },
                        contentDescription = stringResource(
                            if (passwordVisible) R.string.auth_password_hide
                            else R.string.auth_password_show,
                        ),
                    )
                }
            },
            supportingText = if (state.mode != AuthMode.LOGIN) {
                {
                    Text(
                        stringResource(
                            R.string.auth_password_hint,
                            AuthViewModel.MIN_PASSWORD_LENGTH,
                        ),
                    )
                }
            } else {
                null
            },
            keyboardOptions = KeyboardOptions(
                keyboardType = KeyboardType.Password,
                imeAction = ImeAction.Next,
            ),
        )

        if (state.mode != AuthMode.LOGIN) {
            OutlinedTextField(
                value = state.confirmPassword,
                onValueChange = viewModel::onConfirmPasswordChanged,
                modifier = Modifier.fillMaxWidth(),
                label = { Text(stringResource(R.string.auth_password_confirm)) },
                singleLine = true,
                enabled = !state.busy,
                visualTransformation = if (confirmVisible) {
                    VisualTransformation.None
                } else {
                    PasswordVisualTransformation()
                },
                trailingIcon = {
                    IconButton(
                        onClick = { confirmVisible = !confirmVisible },
                        modifier = Modifier.size(48.dp),
                    ) {
                        Icon(
                            imageVector = if (confirmVisible) {
                                Icons.Outlined.VisibilityOff
                            } else {
                                Icons.Outlined.Visibility
                            },
                            contentDescription = stringResource(
                                if (confirmVisible) R.string.auth_password_hide
                                else R.string.auth_password_show,
                            ),
                        )
                    }
                },
                keyboardOptions = KeyboardOptions(
                    keyboardType = KeyboardType.Password,
                    imeAction = ImeAction.Done,
                ),
            )
        }

        Button(
            onClick = {
                when (state.mode) {
                    AuthMode.LOGIN -> viewModel.signIn()
                    AuthMode.REGISTER -> viewModel.register()
                    AuthMode.FORGOT -> viewModel.resetPassword()
                }
            },
            modifier = Modifier.fillMaxWidth().height(52.dp).testTag("auth_submit"),
            enabled = !state.busy,
        ) {
            if (state.busy) {
                CircularProgressIndicator(
                    modifier = Modifier.size(20.dp),
                    strokeWidth = 2.dp,
                    color = MaterialTheme.colorScheme.onPrimary,
                )
            } else {
                Text(
                    when (state.mode) {
                        AuthMode.LOGIN -> stringResource(R.string.auth_sign_in)
                        AuthMode.REGISTER -> stringResource(R.string.auth_create_account)
                        AuthMode.FORGOT -> stringResource(R.string.auth_reset_password)
                    },
                )
            }
        }

        state.error?.let { MessageBanner(message = it, isError = true) }
        state.info?.let { MessageBanner(message = it, isError = false) }

        if (state.mode == AuthMode.LOGIN) {
            TextButton(
                onClick = onOpenPairing,
                modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp),
                enabled = !state.busy,
            ) {
                Icon(
                    imageVector = Icons.Outlined.QrCodeScanner,
                    contentDescription = null,
                    modifier = Modifier.size(18.dp),
                )
                Spacer(Modifier.width(8.dp))
                Text(stringResource(R.string.auth_pairing_entry))
            }
        }

        // 离线使用：不访问网络、不读令牌，直接进入本机任务空间。
        OutlinedButton(
            onClick = viewModel::useOffline,
            modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp).testTag("auth_offline"),
            enabled = !state.busy,
        ) {
            Icon(
                imageVector = Icons.Outlined.CloudOff,
                contentDescription = null,
                modifier = Modifier.size(18.dp),
            )
            Spacer(Modifier.width(8.dp))
            Text(stringResource(R.string.auth_offline_use))
        }
        Text(
            text = stringResource(R.string.auth_offline_note),
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
        )

        Spacer(Modifier.height(24.dp))
    }
}
