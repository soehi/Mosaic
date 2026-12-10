package app.mosaic.tasks.ui

import android.content.Intent
import android.net.Uri
import android.os.Build
import androidx.activity.compose.PredictiveBackHandler
import androidx.compose.animation.AnimatedContent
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
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.NavigationBar
import androidx.compose.material3.NavigationBarItem
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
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
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import androidx.lifecycle.ViewModelStore
import androidx.lifecycle.ViewModelStoreOwner
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.LocalViewModelStoreOwner
import app.mosaic.tasks.AccountCache
import app.mosaic.tasks.AppContainer
import app.mosaic.tasks.BuildConfig
import app.mosaic.tasks.R
import app.mosaic.tasks.core.auth.SessionAccount
import app.mosaic.tasks.core.auth.SessionState
import app.mosaic.tasks.core.auth.isLocal
import app.mosaic.tasks.core.config.PairingLink
import app.mosaic.tasks.core.network.UpdatePrompt
import app.mosaic.tasks.ui.account.AccountScreen
import app.mosaic.tasks.ui.auth.AuthFlow
import app.mosaic.tasks.ui.settings.SettingsScreen
import app.mosaic.tasks.ui.tasks.TaskDetailScreen
import app.mosaic.tasks.ui.tasks.TasksScreen
import app.mosaic.tasks.ui.theme.MosaicTheme
import kotlinx.coroutines.CancellationException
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

    // 更新检查在首帧之后的后台协程里执行；网络/解析失败静默返回 null，不影响启动。
    var updatePrompt by remember { mutableStateOf<UpdatePrompt?>(null) }
    LaunchedEffect(Unit) {
        updatePrompt = container.checkForUpdate()
    }

    MosaicTheme(preferences) {
        Surface(
            modifier = Modifier.fillMaxSize(),
            color = MaterialTheme.colorScheme.background,
        ) {
            // Splash/登录/主界面之间统一淡入淡出，避免硬切。
            val rootFade = MosaicMotion.fadeTransform()
            AnimatedContent(
                targetState = sessionState,
                contentKey = { state ->
                    // 账号切换视为不同内容，确保 MainShell/转场状态整体重建。
                    when (state) {
                        is SessionState.Active -> "Active:${state.identity.account.serverUrl}|${state.identity.account.userId}"
                        is SessionState.Local -> "Local:${state.identity.account.serverUrl}|${state.identity.account.userId}"
                        else -> state.javaClass.simpleName
                    }
                },
                transitionSpec = { rootFade },
                label = "rootFade",
            ) { state ->
                when (state) {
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
                        // 本机账户走同一套主界面/CRUD，但账户页与同步入口在 MainShell 内隐藏。
                        MainContent(container, state.identity.account)
                    }

                    is SessionState.Local -> key(state.identity.account) {
                        MainContent(container, state.identity.account)
                    }
                }
            }
        }

        // 每个进程最多一次；关闭（按钮、返回键或点外部）后只清空本次状态，不写持久化标记。
        updatePrompt?.let { prompt ->
            UpdateAvailableDialog(
                prompt = prompt,
                onDismiss = { updatePrompt = null },
            )
        }
    }
}

/**
 * 「发现新版本 vX」对话框：只提供下载页与稍后再说，不自动下载、不强制、不安装 APK。
 * 「前往下载」用 ACTION_VIEW 打开 `{server}/device/mobile.apk`，交给系统浏览器/下载器。
 */
@Composable
private fun UpdateAvailableDialog(
    prompt: UpdatePrompt,
    onDismiss: () -> Unit,
) {
    val context = LocalContext.current
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(stringResource(R.string.update_available_title, prompt.versionName)) },
        text = { Text(stringResource(R.string.update_available_message, BuildConfig.VERSION_NAME)) },
        confirmButton = {
            TextButton(
                onClick = {
                    runCatching {
                        context.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(prompt.downloadUrl)))
                    }
                    onDismiss()
                },
            ) {
                Text(stringResource(R.string.update_download))
            }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) {
                Text(stringResource(R.string.update_later))
            }
        },
    )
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
private fun MainContent(container: AppContainer, account: SessionAccount) {
    val cache = remember(account) { container.cacheFor(account) }
    val owner = remember(account) {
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

@Composable
private fun MainShell(container: AppContainer, cache: AccountCache) {
    val factory = remember(container, cache) { MosaicViewModelFactory(container, cache) }
    val localMode = cache.account.isLocal
    var tab by rememberSaveable { mutableStateOf(MainTab.TASKS) }
    var openTaskKey by rememberSaveable { mutableStateOf<String?>(null) }
    // 本机模式没有账户页：即使恢复出的 tab 是 ACCOUNT，也落到任务页，保证账户页不可达。
    val visibleTab = if (localMode && tab == MainTab.ACCOUNT) MainTab.TASKS else tab

    Scaffold(
        bottomBar = {
            // 详情页隐藏底部导航栏。
            if (openTaskKey == null) {
                NavigationBar {
                    NavigationBarItem(
                        selected = visibleTab == MainTab.TASKS,
                        onClick = { tab = MainTab.TASKS },
                        icon = { Icon(Icons.Outlined.Checklist, contentDescription = null) },
                        label = { Text(stringResource(R.string.tab_tasks)) },
                    )
                    if (!localMode) {
                        NavigationBarItem(
                            selected = visibleTab == MainTab.ACCOUNT,
                            onClick = { tab = MainTab.ACCOUNT },
                            icon = { Icon(Icons.Outlined.Person, contentDescription = null) },
                            label = { Text(stringResource(R.string.tab_account)) },
                        )
                    }
                    NavigationBarItem(
                        selected = visibleTab == MainTab.SETTINGS,
                        onClick = { tab = MainTab.SETTINGS },
                        icon = { Icon(Icons.Outlined.Settings, contentDescription = null) },
                        label = { Text(stringResource(R.string.tab_settings)) },
                    )
                }
            }
        },
    ) { innerPadding ->
        Box(Modifier.fillMaxSize().padding(innerPadding)) {
            val axis = rememberAxisTransition(detailOpen = openTaskKey != null)
            val tabFade = MosaicMotion.fadeTransform()
            val closeDetail = { openTaskKey = null }

            // 列表↔详情共享轴水平转场，支持预测返回手势直接驱动 fraction。
            AxisTransitionHost(
                controller = axis,
                list = {
                    // 底部标签内容切换用淡入淡出。
                    AnimatedContent(
                        targetState = visibleTab,
                        transitionSpec = { tabFade },
                        label = "tabFade",
                    ) { currentTab ->
                        when (currentTab) {
                            MainTab.TASKS -> TasksScreen(
                                factory = factory,
                                onOpenTask = { openTaskKey = it },
                            )

                            MainTab.ACCOUNT -> AccountScreen(factory)
                            MainTab.SETTINGS -> SettingsScreen(factory)
                        }
                    }
                },
                detail = {
                    // key 只在真正提交后变化：转场/手势期间退出页 ViewModel 不被重建。
                    openTaskKey?.let { taskKey ->
                        val detailFactory = remember(container, cache, taskKey) {
                            MosaicViewModelFactory(container, cache, taskKey)
                        }
                        // 单一 PredictiveBackHandler：普通返回（低版本）给出空 flow，
                        // collect 正常结束即提交；高版本按 progress 驱动共享轴。
                        // 不在详情内再叠加 BackHandler，避免后注册者盖掉本处理器。
                        PredictiveBackHandler(enabled = true) { progress ->
                            axis.drivePredictiveBack(
                                progress = kotlinx.coroutines.flow.flow {
                                    progress.collect { event -> emit(event.progress) }
                                },
                                onCommit = closeDetail,
                            )
                        }
                        TaskDetailScreen(
                            factory = detailFactory,
                            taskKey = taskKey,
                            onBack = { axis.commit(closeDetail) },
                        )
                    }
                },
            )
        }
    }
}
