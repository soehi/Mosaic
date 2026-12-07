package app.mosaic.tasks.ui.settings

import android.appwidget.AppWidgetManager
import android.content.ComponentName
import android.os.Build
import android.widget.Toast
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.selection.toggleable
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.outlined.Logout
import androidx.compose.material.icons.outlined.DeleteSweep
import androidx.compose.material.icons.outlined.Widgets
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.SegmentedButton
import androidx.compose.material3.SegmentedButtonDefaults
import androidx.compose.material3.SingleChoiceSegmentedButtonRow
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import app.mosaic.tasks.R
import app.mosaic.tasks.prefs.LanguageMode
import app.mosaic.tasks.prefs.SyncMode
import app.mosaic.tasks.prefs.SyncPreferences
import app.mosaic.tasks.prefs.ThemeMode
import app.mosaic.tasks.ui.MosaicViewModelFactory
import app.mosaic.tasks.ui.common.ConfirmDialog
import app.mosaic.tasks.ui.common.MessageBanner
import app.mosaic.tasks.ui.common.SectionTitle
import app.mosaic.tasks.ui.common.findActivity
import app.mosaic.tasks.widget.TaskWidgetProvider

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun SettingsScreen(factory: MosaicViewModelFactory) {
    val viewModel: SettingsViewModel = viewModel(factory = factory)
    val localMode = viewModel.isLocal
    val preferences by viewModel.preferences.collectAsStateWithLifecycle()
    val message by viewModel.message.collectAsStateWithLifecycle()
    val syncState by viewModel.syncState.collectAsStateWithLifecycle()
    val activity = LocalContext.current.findActivity()
    var confirmMode by remember { mutableStateOf<LocalDataClearMode?>(null) }

    Column(modifier = Modifier.fillMaxSize()) {
        TopAppBar(
            title = { Text(stringResource(R.string.settings_title)) },
            windowInsets = WindowInsets(0),
        )

        LazyColumn(
            modifier = Modifier.fillMaxSize(),
            contentPadding = PaddingValues(16.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            if (localMode) {
                // 本机模式卡片置顶：说明任务只在本机、无服务端同步。
                item {
                    Card(
                        colors = CardDefaults.cardColors(
                            containerColor = MaterialTheme.colorScheme.secondaryContainer,
                        ),
                        modifier = Modifier.testTag("settings_local_card"),
                    ) {
                        Column(
                            modifier = Modifier.padding(16.dp),
                            verticalArrangement = Arrangement.spacedBy(8.dp),
                        ) {
                            Text(
                                text = stringResource(R.string.settings_local_mode_title),
                                style = MaterialTheme.typography.titleSmall,
                            )
                            Text(
                                text = stringResource(R.string.settings_local_mode_note),
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                            OutlinedButton(
                                onClick = viewModel::exitLocalMode,
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .heightIn(min = 48.dp)
                                    .testTag("settings_exit_local"),
                            ) {
                                Icon(Icons.AutoMirrored.Outlined.Logout, contentDescription = null)
                                Spacer(Modifier.width(8.dp))
                                Text(stringResource(R.string.settings_exit_local))
                            }
                        }
                    }
                }
            }

            item { SectionTitle(stringResource(R.string.settings_appearance)) }

            item {
                Card(
                    colors = CardDefaults.cardColors(
                        containerColor = MaterialTheme.colorScheme.surfaceContainerLow,
                    ),
                ) {
                    Column(
                        modifier = Modifier.padding(16.dp),
                        verticalArrangement = Arrangement.spacedBy(12.dp),
                    ) {
                        Text(
                            text = stringResource(R.string.settings_theme),
                            style = MaterialTheme.typography.titleSmall,
                        )
                        SingleChoiceSegmentedButtonRow(modifier = Modifier.fillMaxWidth()) {
                            ThemeMode.entries.forEachIndexed { index, mode ->
                                SegmentedButton(
                                    selected = preferences.themeMode == mode,
                                    onClick = { viewModel.setTheme(mode) },
                                    shape = SegmentedButtonDefaults.itemShape(index, ThemeMode.entries.size),
                                    modifier = Modifier.heightIn(min = 48.dp),
                                ) {
                                    Text(
                                        text = stringResource(
                                            when (mode) {
                                                ThemeMode.SYSTEM -> R.string.settings_theme_system
                                                ThemeMode.LIGHT -> R.string.settings_theme_light
                                                ThemeMode.DARK -> R.string.settings_theme_dark
                                            },
                                        ),
                                        style = MaterialTheme.typography.labelMedium,
                                    )
                                }
                            }
                        }

                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .heightIn(min = 48.dp)
                                .toggleable(
                                    value = preferences.dynamicColor,
                                    enabled = Build.VERSION.SDK_INT >= Build.VERSION_CODES.S,
                                    role = Role.Switch,
                                    onValueChange = viewModel::setDynamicColor,
                                )
                                .testTag("settings_toggle_dynamic_color"),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Column(modifier = Modifier.weight(1f)) {
                                Text(
                                    text = stringResource(R.string.settings_dynamic_color),
                                    style = MaterialTheme.typography.titleSmall,
                                )
                                Text(
                                    text = stringResource(R.string.settings_dynamic_color_note),
                                    style = MaterialTheme.typography.bodySmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                )
                            }
                            Spacer(Modifier.width(12.dp))
                            Switch(
                                checked = preferences.dynamicColor,
                                onCheckedChange = null,
                                enabled = Build.VERSION.SDK_INT >= Build.VERSION_CODES.S,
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
                    Column(
                        modifier = Modifier.padding(16.dp),
                        verticalArrangement = Arrangement.spacedBy(12.dp),
                    ) {
                        Text(
                            text = stringResource(R.string.settings_language),
                            style = MaterialTheme.typography.titleSmall,
                        )
                        SingleChoiceSegmentedButtonRow(modifier = Modifier.fillMaxWidth()) {
                            LanguageMode.entries.forEachIndexed { index, mode ->
                                SegmentedButton(
                                    selected = preferences.language == mode,
                                    onClick = {
                                        viewModel.setLanguage(mode)
                                        activity?.recreate()
                                    },
                                    shape = SegmentedButtonDefaults.itemShape(index, LanguageMode.entries.size),
                                    modifier = Modifier.heightIn(min = 48.dp),
                                ) {
                                    Text(
                                        text = stringResource(
                                            when (mode) {
                                                LanguageMode.SYSTEM -> R.string.settings_language_system
                                                LanguageMode.CHINESE -> R.string.settings_language_zh
                                                LanguageMode.ENGLISH -> R.string.settings_language_en
                                            },
                                        ),
                                        style = MaterialTheme.typography.labelMedium,
                                    )
                                }
                            }
                        }
                    }
                }
            }

            if (!localMode) {
                item { SectionTitle(stringResource(R.string.settings_sync)) }

                item {
                    Card(
                        colors = CardDefaults.cardColors(
                            containerColor = MaterialTheme.colorScheme.surfaceContainerLow,
                        ),
                    ) {
                        Column(
                            modifier = Modifier.padding(16.dp),
                            verticalArrangement = Arrangement.spacedBy(12.dp),
                        ) {
                            Text(
                                text = stringResource(R.string.settings_sync_mode),
                                style = MaterialTheme.typography.titleSmall,
                            )
                            SingleChoiceSegmentedButtonRow(modifier = Modifier.fillMaxWidth()) {
                                SyncMode.entries.forEachIndexed { index, mode ->
                                    SegmentedButton(
                                        selected = preferences.sync.mode == mode,
                                        onClick = { viewModel.setSyncMode(mode) },
                                        shape = SegmentedButtonDefaults.itemShape(index, SyncMode.entries.size),
                                        modifier = Modifier.heightIn(min = 48.dp),
                                    ) {
                                        Text(
                                            text = stringResource(
                                                when (mode) {
                                                    SyncMode.AUTOMATIC -> R.string.settings_sync_mode_automatic
                                                    SyncMode.MANUAL -> R.string.settings_sync_mode_manual
                                                },
                                            ),
                                            style = MaterialTheme.typography.labelMedium,
                                        )
                                    }
                                }
                            }

                            if (preferences.sync.mode == SyncMode.MANUAL) {
                                Text(
                                    text = stringResource(R.string.settings_sync_manual_note),
                                    style = MaterialTheme.typography.bodySmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                )
                            }

                            Text(
                                text = stringResource(R.string.settings_sync_interval),
                                style = MaterialTheme.typography.titleSmall,
                            )
                            SingleChoiceSegmentedButtonRow(modifier = Modifier.fillMaxWidth()) {
                                SyncPreferences.INTERVAL_MINUTES.forEachIndexed { index, minutes ->
                                    SegmentedButton(
                                        selected = preferences.sync.intervalMinutes == minutes,
                                        onClick = { viewModel.setSyncInterval(minutes) },
                                        enabled = preferences.sync.mode == SyncMode.AUTOMATIC,
                                        shape = SegmentedButtonDefaults.itemShape(
                                            index,
                                            SyncPreferences.INTERVAL_MINUTES.size,
                                        ),
                                        modifier = Modifier.heightIn(min = 48.dp),
                                    ) {
                                        Text(
                                            text = stringResource(
                                                R.string.settings_sync_interval_minutes,
                                                minutes,
                                            ),
                                            style = MaterialTheme.typography.labelMedium,
                                        )
                                    }
                                }
                            }

                            Row(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .heightIn(min = 48.dp)
                                    .toggleable(
                                        value = preferences.sync.wifiOnly,
                                        enabled = preferences.sync.mode == SyncMode.AUTOMATIC,
                                        role = Role.Switch,
                                        onValueChange = viewModel::setSyncWifiOnly,
                                    )
                                    .testTag("settings_toggle_wifi_only"),
                                verticalAlignment = Alignment.CenterVertically,
                            ) {
                                Column(modifier = Modifier.weight(1f)) {
                                    Text(
                                        text = stringResource(R.string.settings_sync_wifi_only),
                                        style = MaterialTheme.typography.titleSmall,
                                    )
                                    Text(
                                        text = stringResource(R.string.settings_sync_wifi_only_note),
                                        style = MaterialTheme.typography.bodySmall,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    )
                                }
                                Spacer(Modifier.width(12.dp))
                                Switch(
                                    checked = preferences.sync.wifiOnly,
                                    onCheckedChange = null,
                                    enabled = preferences.sync.mode == SyncMode.AUTOMATIC,
                                )
                            }
                        }
                    }
                }
            }

            item { SectionTitle(stringResource(R.string.settings_widget)) }

            item {
                OutlinedButton(
                    onClick = {
                        val manager = AppWidgetManager.getInstance(activity ?: return@OutlinedButton)
                        if (!manager.isRequestPinAppWidgetSupported) {
                            Toast.makeText(
                                activity,
                                R.string.settings_widget_unsupported,
                                Toast.LENGTH_LONG,
                            ).show()
                        } else {
                            manager.requestPinAppWidget(
                                ComponentName(activity, TaskWidgetProvider::class.java),
                                null,
                                null,
                            )
                        }
                    },
                    modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp),
                ) {
                    Icon(Icons.Outlined.Widgets, contentDescription = null)
                    Spacer(Modifier.width(8.dp))
                    Text(stringResource(R.string.settings_widget_add))
                }
            }

            item {
                Text(
                    text = stringResource(R.string.settings_widget_note),
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
            }

            item { SectionTitle(stringResource(R.string.settings_data)) }

            item {
                OutlinedButton(
                    onClick = { confirmMode = LocalDataClearMode.KEEP_SESSION },
                    modifier = Modifier
                        .fillMaxWidth()
                        .heightIn(min = 48.dp)
                        .testTag("settings_clear_keep"),
                ) {
                    Icon(Icons.Outlined.DeleteSweep, contentDescription = null)
                    Spacer(Modifier.width(8.dp))
                    Text(
                        stringResource(
                            if (localMode) R.string.settings_clear_local else R.string.settings_clear_cache,
                        ),
                    )
                }
            }

            if (!localMode) {
                item {
                    OutlinedButton(
                        onClick = { confirmMode = LocalDataClearMode.SIGN_OUT },
                        modifier = Modifier
                            .fillMaxWidth()
                            .heightIn(min = 48.dp)
                            .testTag("settings_clear_signout"),
                    ) {
                        Icon(Icons.AutoMirrored.Outlined.Logout, contentDescription = null)
                        Spacer(Modifier.width(8.dp))
                        Text(stringResource(R.string.settings_clear_signout))
                    }
                }
            }

            item {
                Text(
                    text = stringResource(R.string.settings_clear_scope_note),
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
            }

            message?.let {
                item { MessageBanner(message = it, isError = false) }
            }

            item { SectionTitle(stringResource(R.string.settings_about)) }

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
                        AboutRow(stringResource(R.string.settings_version), viewModel.versionName)
                        AboutRow(stringResource(R.string.settings_protocol), "v2")
                        AboutRow(
                            stringResource(R.string.settings_server),
                            when {
                                localMode -> stringResource(R.string.settings_local_server_value)
                                viewModel.usesDefaultServer ->
                                    stringResource(R.string.settings_default_server_value)
                                else -> viewModel.serverUrl
                            },
                        )
                        AboutRow(stringResource(R.string.settings_pairing_host), viewModel.pairingHost)
                        syncState?.let {
                            AboutRow(stringResource(R.string.account_migration), it.migrationState ?: "-")
                        }
                    }
                }
            }

            item {
                Text(
                    text = stringResource(R.string.settings_m1_note),
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
            }

            item { Spacer(Modifier.height(16.dp)) }
        }
    }

    confirmMode?.let { mode ->
        ConfirmDialog(
            title = stringResource(
                if (localMode) {
                    R.string.settings_clear_local_confirm
                } else {
                    R.string.settings_clear_cache_confirm
                },
            ),
            message = stringResource(
                when {
                    // 本机模式没有服务端可重新拉取，不复用服务端清库文案。
                    localMode -> R.string.settings_clear_local_message
                    mode == LocalDataClearMode.KEEP_SESSION -> R.string.settings_clear_cache_message
                    else -> R.string.settings_clear_signout_message
                },
            ),
            confirmLabel = stringResource(
                when (mode) {
                    LocalDataClearMode.KEEP_SESSION -> R.string.action_clear
                    LocalDataClearMode.SIGN_OUT -> R.string.action_clear_signout
                },
            ),
            dismissLabel = stringResource(R.string.action_cancel),
            onConfirm = {
                confirmMode = null
                viewModel.clearLocalData(mode)
            },
            onDismiss = { confirmMode = null },
        )
    }
}

@Composable
private fun AboutRow(label: String, value: String) {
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
