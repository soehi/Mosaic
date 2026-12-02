package app.mosaic.tasks.ui

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.Checklist
import androidx.compose.material.icons.outlined.GridView
import androidx.compose.material.icons.outlined.Person
import androidx.compose.material.icons.outlined.Settings
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.NavigationBar
import androidx.compose.material3.NavigationBarItem
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.key
import androidx.compose.runtime.remember
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import androidx.lifecycle.ViewModelStore
import androidx.lifecycle.ViewModelStoreOwner
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.LocalViewModelStoreOwner
import app.mosaic.tasks.AccountCache
import app.mosaic.tasks.AppContainer
import app.mosaic.tasks.R
import app.mosaic.tasks.core.auth.SessionState
import app.mosaic.tasks.core.config.PairingLink
import app.mosaic.tasks.ui.account.AccountScreen
import app.mosaic.tasks.ui.auth.AuthFlow
import app.mosaic.tasks.ui.settings.SettingsScreen
import app.mosaic.tasks.ui.tasks.TaskDetailScreen
import app.mosaic.tasks.ui.tasks.TasksScreen
import app.mosaic.tasks.ui.theme.MosaicTheme
import kotlinx.coroutines.flow.MutableStateFlow

private enum class MainTab { TASKS, ACCOUNT, SETTINGS }

@Composable
fun MosaicApp(
    container: AppContainer,
    pendingPairing: MutableStateFlow<PairingLink?>,
) {
    val preferences by container.preferences.state.collectAsStateWithLifecycle()
    val sessionState by container.session.state.collectAsStateWithLifecycle()

    LaunchedEffect(sessionState) {
        container.refreshTaskWidget()
    }

    MosaicTheme(preferences) {
        Surface(
            modifier = Modifier.fillMaxSize(),
            color = MaterialTheme.colorScheme.background,
        ) {
            when (val state = sessionState) {
                SessionState.Initializing -> SplashScreen()
                SessionState.SignedOut -> AuthFlow(
                    container = container,
                    pendingPairing = pendingPairing,
                    expired = false,
                )

                is SessionState.Expired -> AuthFlow(
                    container = container,
                    pendingPairing = pendingPairing,
                    expired = true,
                )

                is SessionState.Active -> key(state.identity.account) {
                    val cache = remember { container.cacheFor(state.identity.account) }
                    val owner = remember {
                        object : ViewModelStoreOwner {
                            override val viewModelStore = ViewModelStore()
                        }
                    }
                    DisposableEffect(owner) {
                        onDispose { owner.viewModelStore.clear() }
                    }
                    CompositionLocalProvider(LocalViewModelStoreOwner provides owner) {
                        MainShell(container, cache)
                    }
                }
            }
        }
    }
}

@Composable
private fun SplashScreen() {
    Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
        Column(
            horizontalAlignment = Alignment.CenterHorizontally,
            verticalArrangement = Arrangement.Center,
        ) {
            Icon(
                imageVector = Icons.Outlined.GridView,
                contentDescription = null,
                modifier = Modifier.size(56.dp),
                tint = MaterialTheme.colorScheme.primary,
            )
            Spacer(Modifier.height(16.dp))
            Text(text = stringResource(R.string.app_name), style = MaterialTheme.typography.headlineMedium)
            Spacer(Modifier.height(24.dp))
            CircularProgressIndicator(modifier = Modifier.size(28.dp), strokeWidth = 3.dp)
        }
    }
}

@Composable
private fun MainShell(container: AppContainer, cache: AccountCache) {
    val factory = remember(container, cache) { MosaicViewModelFactory(container, cache) }
    var tab by rememberSaveable { mutableStateOf(MainTab.TASKS) }
    var openTaskKey by rememberSaveable { mutableStateOf<String?>(null) }

    val taskKey = openTaskKey
    if (taskKey != null) {
        val detailFactory = remember(container, cache, taskKey) {
            MosaicViewModelFactory(container, cache, taskKey)
        }
        TaskDetailScreen(
            factory = detailFactory,
            taskKey = taskKey,
            onBack = { openTaskKey = null },
        )
        return
    }

    Scaffold(
        bottomBar = {
            NavigationBar {
                NavigationBarItem(
                    selected = tab == MainTab.TASKS,
                    onClick = { tab = MainTab.TASKS },
                    icon = { Icon(Icons.Outlined.Checklist, contentDescription = null) },
                    label = { Text(stringResource(R.string.tab_tasks)) },
                )
                NavigationBarItem(
                    selected = tab == MainTab.ACCOUNT,
                    onClick = { tab = MainTab.ACCOUNT },
                    icon = { Icon(Icons.Outlined.Person, contentDescription = null) },
                    label = { Text(stringResource(R.string.tab_account)) },
                )
                NavigationBarItem(
                    selected = tab == MainTab.SETTINGS,
                    onClick = { tab = MainTab.SETTINGS },
                    icon = { Icon(Icons.Outlined.Settings, contentDescription = null) },
                    label = { Text(stringResource(R.string.tab_settings)) },
                )
            }
        },
    ) { innerPadding ->
        Box(Modifier.fillMaxSize().padding(innerPadding)) {
            when (tab) {
                MainTab.TASKS -> TasksScreen(
                    factory = factory,
                    onOpenTask = { openTaskKey = it },
                )

                MainTab.ACCOUNT -> AccountScreen(factory)
                MainTab.SETTINGS -> SettingsScreen(factory)
            }
        }
    }
}
