package app.mosaic.tasks.ui.account

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.CheckCircle
import androidx.compose.material.icons.outlined.Logout
import androidx.compose.material.icons.outlined.VerifiedUser
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import app.mosaic.tasks.BuildConfig
import app.mosaic.tasks.R
import app.mosaic.tasks.core.auth.SessionState
import app.mosaic.tasks.core.data.db.SyncStateEntity
import app.mosaic.tasks.core.util.IsoTime
import app.mosaic.tasks.ui.MosaicViewModelFactory
import app.mosaic.tasks.ui.auth.ServerChoices
import app.mosaic.tasks.ui.common.ConfirmDialog
import app.mosaic.tasks.ui.common.MessageBanner
import app.mosaic.tasks.ui.common.SectionTitle

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun AccountScreen(factory: MosaicViewModelFactory) {
    val viewModel: AccountViewModel = viewModel(factory = factory)
    val session by viewModel.sessionState.collectAsStateWithLifecycle()
    val syncState by viewModel.syncState.collectAsStateWithLifecycle()
    val ui by viewModel.ui.collectAsStateWithLifecycle()
    var confirmSignOut by remember { mutableStateOf(false) }
    val locale = LocalConfiguration.current.locales[0]

    val active = session as? SessionState.Active
    val identity = active?.identity

    Column(modifier = Modifier.fillMaxSize()) {
        TopAppBar(
            title = { Text(stringResource(R.string.account_title)) },
            windowInsets = WindowInsets(0),
        )

        LazyColumn(
            modifier = Modifier.fillMaxSize(),
            contentPadding = PaddingValues(16.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            item {
                Card(
                    colors = CardDefaults.cardColors(
                        containerColor = MaterialTheme.colorScheme.surfaceContainerLow,
                    ),
                ) {
                    Column(
                        modifier = Modifier.padding(16.dp),
                        verticalArrangement = Arrangement.spacedBy(10.dp),
                    ) {
                        InfoRow(stringResource(R.string.account_email), identity?.email.orEmpty())
                        InfoRow(stringResource(R.string.account_user_id), identity?.userId.orEmpty())
                        InfoRow(
                            stringResource(R.string.account_server),
                            identity?.serverUrl.orEmpty().let { url ->
                                if (ServerChoices.isDefaultServer(url, BuildConfig.DEFAULT_SERVER_URL)) {
                                    stringResource(R.string.settings_default_server_value)
                                } else {
                                    url
                                }
                            },
                        )
                        InfoRow(stringResource(R.string.account_device), identity?.deviceLabel.orEmpty())

                        SessionBadge(degraded = active?.degraded != false)

                        Button(
                            onClick = viewModel::verify,
                            enabled = !ui.checking,
                            modifier = Modifier.fillMaxWidth(),
                        ) {
                            if (ui.checking) {
                                CircularProgressIndicator(
                                    modifier = Modifier.height(18.dp).width(18.dp),
                                    strokeWidth = 2.dp,
                                    color = MaterialTheme.colorScheme.onPrimary,
                                )
                            } else {
                                Icon(
                                    imageVector = Icons.Outlined.VerifiedUser,
                                    contentDescription = null,
                                    modifier = Modifier.height(18.dp).width(18.dp),
                                )
                                Spacer(Modifier.width(8.dp))
                                Text(stringResource(R.string.account_verify))
                            }
                        }
                    }
                }
            }

            ui.account?.let { account ->
                item {
                    Card(
                        colors = CardDefaults.cardColors(
                            containerColor = MaterialTheme.colorScheme.surfaceContainerLow,
                        ),
                    ) {
                        Column(
                            modifier = Modifier.padding(16.dp),
                            verticalArrangement = Arrangement.spacedBy(8.dp),
                        ) {
                            account.createdAt?.let {
                                InfoRow(
                                    stringResource(R.string.account_created),
                                    IsoTime.formatForDisplay(it, locale),
                                )
                            }
                            InfoRow(
                                stringResource(
                                    if (account.emailVerifiedAt != null) {
                                        R.string.account_email_verified
                                    } else {
                                        R.string.account_email_unverified
                                    },
                                ),
                                if (account.emailVerifiedAt != null) {
                                    IsoTime.formatForDisplay(account.emailVerifiedAt, locale)
                                } else {
                                    stringResource(R.string.account_never)
                                },
                            )
                        }
                    }
                }
            }

            ui.message?.let { message ->
                item { MessageBanner(message = message, isError = ui.messageIsError) }
            }

            item { SectionTitle(stringResource(R.string.account_sync_status)) }

            item { SyncCard(syncState, locale) }

            item {
                OutlinedButton(
                    onClick = { confirmSignOut = true },
                    modifier = Modifier.fillMaxWidth(),
                ) {
                    Icon(
                        imageVector = Icons.Outlined.Logout,
                        contentDescription = null,
                        modifier = Modifier.height(18.dp).width(18.dp),
                    )
                    Spacer(Modifier.width(8.dp))
                    Text(stringResource(R.string.account_sign_out))
                }
            }
        }
    }

    if (confirmSignOut) {
        ConfirmDialog(
            title = stringResource(R.string.account_sign_out_confirm),
            message = stringResource(R.string.account_sign_out_message),
            confirmLabel = stringResource(R.string.account_sign_out),
            dismissLabel = stringResource(R.string.action_cancel),
            onConfirm = {
                confirmSignOut = false
                viewModel.signOut()
            },
            onDismiss = { confirmSignOut = false },
        )
    }
}

@Composable
private fun SessionBadge(degraded: Boolean) {
    val container = if (degraded) {
        MaterialTheme.colorScheme.tertiaryContainer
    } else {
        MaterialTheme.colorScheme.primaryContainer
    }
    val content = if (degraded) {
        MaterialTheme.colorScheme.onTertiaryContainer
    } else {
        MaterialTheme.colorScheme.onPrimaryContainer
    }
    Surface(shape = RoundedCornerShape(8.dp), color = container, contentColor = content) {
        Row(
            modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Icon(
                imageVector = Icons.Outlined.CheckCircle,
                contentDescription = null,
                modifier = Modifier.height(16.dp).width(16.dp),
            )
            Spacer(Modifier.width(6.dp))
            Text(
                text = stringResource(
                    if (degraded) R.string.account_session_degraded else R.string.account_session_verified,
                ),
                style = MaterialTheme.typography.labelMedium,
            )
        }
    }
}

@Composable
private fun SyncCard(state: SyncStateEntity?, locale: java.util.Locale) {
    Card(
        colors = CardDefaults.cardColors(
            containerColor = MaterialTheme.colorScheme.surfaceContainerLow,
        ),
    ) {
        Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            InfoRow(stringResource(R.string.account_epoch), state?.epoch ?: stringResource(R.string.account_never))
            InfoRow(
                stringResource(R.string.account_migration),
                state?.migrationState ?: stringResource(R.string.account_never),
            )
            InfoRow(
                stringResource(R.string.account_last_sync),
                state?.lastSyncedAtEpochMs?.let { IsoTime.formatMillisForDisplay(it, locale) }
                    ?: stringResource(R.string.account_never),
            )
            state?.lastErrorCode?.let {
                InfoRow(stringResource(R.string.account_last_error), it)
            }
        }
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
        Text(
            text = value.ifBlank { stringResource(R.string.label_not_set) },
            style = MaterialTheme.typography.bodyMedium,
        )
    }
}
