package app.mosaic.tasks

import android.content.Context
import androidx.activity.ComponentActivity
import androidx.activity.compose.BackHandler
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.Checklist
import androidx.compose.material.icons.outlined.Settings
import androidx.compose.material3.Icon
import androidx.compose.material3.NavigationBar
import androidx.compose.material3.NavigationBarItem
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.MutableState
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.SemanticsActions
import androidx.compose.ui.semantics.SemanticsProperties
import androidx.compose.ui.semantics.getOrNull
import androidx.compose.ui.test.SemanticsNodeInteraction
import androidx.compose.ui.test.SemanticsNodeInteractionCollection
import androidx.compose.ui.test.hasClickAction
import androidx.compose.ui.test.hasScrollAction
import androidx.compose.ui.test.hasTestTag
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithTag
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performScrollToNode
import androidx.compose.ui.test.performTextReplacement
import androidx.compose.ui.unit.Density
import androidx.compose.ui.unit.dp
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import app.mosaic.tasks.core.auth.SessionAccount
import app.mosaic.tasks.core.config.PairingLink
import app.mosaic.tasks.core.data.db.OutboxEntity
import app.mosaic.tasks.ui.auth.AuthFlow
import app.mosaic.tasks.ui.MosaicViewModelFactory
import app.mosaic.tasks.ui.settings.SettingsScreen
import app.mosaic.tasks.ui.tasks.DeleteTaskDialog
import app.mosaic.tasks.ui.tasks.TaskDetailScreen
import app.mosaic.tasks.ui.tasks.TasksScreen
import app.mosaic.tasks.ui.theme.MosaicTheme
import java.io.File
import java.security.MessageDigest
import java.util.UUID
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.runBlocking
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

/**
 * M4 无障碍与自适应验收：
 * 1. 1.0/1.3 字体缩放下所有可点击控件命中区域不小于 48dp；
 * 2. 不存在“无文字且无 contentDescription”的可点击节点（文本框等可编辑控件除外）；
 * 3. 1.0/1.3/2.0 三档缩放下登录/列表/详情/搜索/设置五页关键节点可见、高度大于 0、纵向不重叠；
 * 4. 五个主流程可通过真实控件导航。
 *
 * 不依赖联调服务器：使用合成账号 + 本地 Room 缓存，会话保持初始（非 Active），
 * 因此 TasksViewModel 不会发起网络刷新。所有页面渲染真实的生产 Composable。
 */
@RunWith(AndroidJUnit4::class)
class AccessibilityInstrumentedTest {
    @get:Rule
    val compose = createAndroidComposeRule<ComponentActivity>()

    private val context: Context = InstrumentationRegistry.getInstrumentation().targetContext

    private lateinit var container: AppContainer
    private val accounts = mutableListOf<SessionAccount>()

    private val navScreen = mutableStateOf("list")
    private val detailKey = mutableStateOf<String?>(null)
    private val fontScale = mutableStateOf(1f)
    private val pendingPairing = MutableStateFlow<PairingLink?>(null)

    private lateinit var seededKeys: List<String>
    private lateinit var taskCache: app.mosaic.tasks.AccountCache

    @Before
    fun setUp() {
        container = AppContainer(context)
        val account = SessionAccount("http://127.0.0.1:3/", UUID.randomUUID().toString())
        accounts += account
        taskCache = container.cacheFor(account)
        seededKeys = seedTasks(taskCache)
    }

    @After
    fun tearDown() {
        accounts.forEach { account ->
            val name = databaseName(account)
            listOf("", "-wal", "-shm").forEach { suffix ->
                runCatching { context.getDatabasePath(name + suffix).delete() }
            }
        }
    }

    // ------------------------------------------------------------------
    // 契约 1：触控目标 >= 48dp，在 1.0 与 1.3 字体缩放下
    // ------------------------------------------------------------------
    @Test
    fun touchTargetsAtLeast48dpAtNarrowAndWideFontScales() {
        renderShell()
        for (scale in listOf(1.0f, 1.3f)) {
            show("login", scale)
            assertTouchTargets("登录页 @${scale}x")
            show("list", scale)
            assertTouchTargets("列表页 @${scale}x")
            show("settings", scale)
            assertTouchTargets("设置页 @${scale}x")
            scrollToTag("settings_clear_keep")
            assertTouchTargets("设置页底部 @${scale}x")
            showDetail(scale)
            assertTouchTargets("详情页 @${scale}x")
        }
    }

    // ------------------------------------------------------------------
    // 契约 2：无文字按钮必须有 contentDescription；可点击节点不得既无文字又无描述；
    //         按钮/图标按钮为 Button 角色，开关为 Switch 角色，列表行为可点击节点。
    // ------------------------------------------------------------------
    @Test
    fun clickableControlsExposeTextOrContentDescription() {
        renderShell()
        show("login", 1.0f)
        assertLabelledClickables("登录页")
        assertRole("auth_submit", Role.Button, "登录页")
        show("list", 1.0f)
        assertLabelledClickables("列表页")
        assertClickableNode("task_row", "列表页")
        showDetail(1.0f)
        assertLabelledClickables("详情页")
        assertRole("task_action_complete", Role.Button, "详情页")
        assertRole("task_action_edit", Role.Button, "详情页")
        assertRole("task_action_more", Role.Button, "详情页")
        show("settings", 1.0f)
        assertLabelledClickables("设置页")
        assertRole("settings_toggle_dynamic_color", Role.Switch, "设置页")
        scrollToTag("settings_toggle_wifi_only")
        assertRole("settings_toggle_wifi_only", Role.Switch, "设置页")
        scrollToTag("settings_clear_signout")
        assertLabelledClickables("设置页底部")
        assertNoBuiltInServerDomain("设置页")
    }

    // ------------------------------------------------------------------
    // 契约 1/2：对话框按钮命中区 >= 48dp、文字/描述非空、角色为 Button
    // ------------------------------------------------------------------
    @Test
    fun dialogButtonsMeetTouchAndLabelContract() {
        // 真实渲染 M3 删除确认对话框（AlertDialog + TextButton）。
        compose.setContent {
            val preferences by container.preferences.state.collectAsState()
            MosaicTheme(preferences) {
                DeleteTaskDialog(onDismiss = {}, onConfirm = {})
            }
        }
        compose.waitForIdle()
        assertButtonContractByTag("task_delete_confirm", "删除确认对话框")
        assertButtonContractByText(context.getString(R.string.action_cancel), "删除确认对话框")
    }

    // ------------------------------------------------------------------
    // 契约 1/2：冲突横幅按钮命中区 >= 48dp、文字/描述非空、角色为 Button
    // ------------------------------------------------------------------
    @Test
    fun conflictBannerButtonsMeetTouchAndLabelContract() {
        // 在列表页前插入一条 status=conflict 的 outbox 记录，
        // TasksViewModel.observeConflict 会据此展开 ConflictBanner 的两个 TextButton。
        runBlocking {
            taskCache.database.outboxDao().insert(
                OutboxEntity(
                    operationId = UUID.randomUUID().toString(),
                    taskKey = seededKeys.first(),
                    payloadJson = null,
                    deleted = false,
                    baseServerRevision = 0,
                    clientRevision = 1,
                    status = OutboxEntity.CONFLICT,
                    conflictJson = null,
                ),
            )
        }
        renderShell()
        show("list", 1.0f)
        compose.waitUntil(5_000) {
            compose.onAllNodesWithText(context.getString(R.string.tasks_conflict_use_server))
                .fetchSemanticsNodes().isNotEmpty()
        }
        assertButtonContractByText(context.getString(R.string.tasks_conflict_use_server), "冲突横幅")
        assertButtonContractByText(context.getString(R.string.tasks_conflict_keep_local), "冲突横幅")
    }

    // ------------------------------------------------------------------
    // 契约 3：1.0/1.3/2.0 三档字体缩放下五页无截断、无重叠
    // ------------------------------------------------------------------
    @Test
    fun fivePagesNoClippingAtThreeFontScales() {
        renderShell()
        for (scale in listOf(1.0f, 1.3f, 2.0f)) {
            show("login", scale)
            selectOtherServer()
            assertVisible("auth_server", "auth_email", "auth_password", "auth_submit")
            assertVerticalOrder("auth_server", "auth_email", "auth_password", "auth_submit")

            show("list", scale)
            assertVisible("tasks_search", "task_row")
            assertVerticalOrder("tasks_search", "task_row")

            showDetail(scale)
            assertVisible("task_action_complete", "task_action_edit")

            show("search", scale)
            compose.onNodeWithTag("tasks_search").performTextReplacement("报告")
            compose.waitForIdle()
            assertVisible("tasks_search", "task_row")

            show("settings", scale)
            assertVisible("settings_toggle_dynamic_color")
            scrollToTag("settings_clear_signout")
            assertVisible("settings_clear_keep", "settings_clear_signout")
            assertVerticalOrder("settings_clear_keep", "settings_clear_signout")
        }
    }

    // ------------------------------------------------------------------
    // 契约 3/4：五个主流程可通过真实控件导航
    // ------------------------------------------------------------------
    @Test
    fun fiveFlowsAreNavigableThroughRealControls() {
        renderShell()
        show("list", 1.0f)
        assertAnyRow()

        // 列表 -> 详情
        compose.onAllNodesWithTag("task_row")[0].performClick()
        compose.waitForIdle()
        compose.onNodeWithTag("task_action_complete").assertExists()

        // 详情 -> 列表（返回）
        compose.runOnUiThread { compose.activityRule.scenario.onActivity { it.onBackPressedDispatcher.onBackPressed() } }
        compose.waitForIdle()
        assertAnyRow()

        // 列表 -> 设置（底部导航）
        compose.onNodeWithTag("nav_settings").performClick()
        compose.waitForIdle()
        compose.onNodeWithTag("settings_toggle_dynamic_color").assertExists()

        // 设置 -> 列表（底部导航）
        compose.onNodeWithTag("nav_tasks").performClick()
        compose.waitForIdle()
        compose.onNodeWithTag("tasks_search").assertExists()

        // 列表内搜索
        compose.onNodeWithTag("tasks_search").performTextReplacement("报告")
        compose.waitForIdle()
        assertAnyRow()

        // 登录入口页
        show("login", 1.0f)
        compose.onNodeWithTag("auth_submit").assertExists()
    }

    // ------------------------------------------------------------------
    // 渲染与断言工具
    // ------------------------------------------------------------------
    private fun renderShell() {
        compose.setContent {
            val scale = fontScale.value
            val base = LocalDensity.current
            CompositionLocalProvider(LocalDensity provides Density(base.density, scale)) {
                TestShell(
                    container = container,
                    cache = taskCache,
                    screen = navScreen,
                    detailKey = detailKey,
                    pendingPairing = pendingPairing,
                )
            }
        }
        compose.waitForIdle()
    }

    /** 界面任何位置都不得直接显示内置正式服务器域名。 */
    private fun assertNoBuiltInServerDomain(stage: String) {
        val host = android.net.Uri.parse(BuildConfig.DEFAULT_SERVER_URL).host.orEmpty()
        if (host.isEmpty()) return
        assertEquals(
            "$stage 不得显示内置服务器域名",
            0,
            compose.onAllNodesWithText(host, substring = true).fetchSemanticsNodes().size,
        )
    }

    /**
     * 登录页默认使用内置正式服务器，`auth_server` 输入框只在「其他服务器」下存在。
     * 需要校验地址字段的用例先切到「其他服务器」；切换是幂等的，多次 show 后可重复调用。
     */
    private fun selectOtherServer() {
        if (compose.onAllNodesWithTag("auth_server").fetchSemanticsNodes().isNotEmpty()) return
        compose.onNodeWithTag("auth_server_other").performClick()
        compose.waitUntil(timeoutMillis = 5_000) {
            compose.onAllNodesWithTag("auth_server").fetchSemanticsNodes().isNotEmpty()
        }
    }

    private fun show(screen: String, scale: Float) {
        compose.runOnUiThread {
            fontScale.value = scale
            navScreen.value = screen
        }
        compose.waitForIdle()
    }

    private fun showDetail(scale: Float) {
        compose.runOnUiThread {
            fontScale.value = scale
            detailKey.value = seededKeys.first()
            navScreen.value = "detail"
        }
        compose.waitForIdle()
    }

    private fun pxPerDp(): Float = context.resources.displayMetrics.density

    private fun clickableNodes(): List<androidx.compose.ui.semantics.SemanticsNode> =
        compose.onAllNodes(hasClickAction(), useUnmergedTree = false).fetchSemanticsNodes()

    private fun assertTouchTargets(label: String) {
        val minPx = 48f * pxPerDp()
        val offenders = clickableNodes().mapNotNull { node ->
            val size = node.size
            if (size.width + 0.5f < minPx || size.height + 0.5f < minPx) {
                "id=${node.id} tag=${node.config.getOrNull(SemanticsProperties.TestTag)} " +
                    "text=${node.config.getOrNull(SemanticsProperties.Text)?.joinToString("/") { it.text }} " +
                    "cd=${node.config.getOrNull(SemanticsProperties.ContentDescription)?.joinToString("/")} " +
                    "size=${"%.1f".format(size.width / pxPerDp())}x${"%.1f".format(size.height / pxPerDp())}dp"
            } else {
                null
            }
        }
        assertTrue("[$label] 存在小于 48dp 的点击目标: $offenders", offenders.isEmpty())
    }

    private fun assertLabelledClickables(label: String) {
        val offenders = clickableNodes().mapNotNull { node ->
            // 可编辑文本框自带上报文本，不算“无文字按钮”。
            if (node.config.contains(SemanticsActions.SetText)) return@mapNotNull null
            val cd = node.config.getOrNull(SemanticsProperties.ContentDescription)
            val text = node.config.getOrNull(SemanticsProperties.Text)
            if (cd.isNullOrEmpty() && text.isNullOrEmpty()) {
                "id=${node.id} tag=${node.config.getOrNull(SemanticsProperties.TestTag)} " +
                    "role=${node.config.getOrNull(SemanticsProperties.Role)}"
            } else {
                null
            }
        }
        assertTrue("[$label] 存在既无文字也无 contentDescription 的点击节点: $offenders", offenders.isEmpty())
    }

    /** 断言指定 tag 节点暴露的语义角色，失败信息带 tag 与节点 id。 */
    private fun assertRole(tag: String, expected: Role, label: String) {
        val node = compose.onAllNodesWithTag(tag).fetchSemanticsNodes().firstOrNull()
            ?: error("[$label] 缺少节点 $tag，无法校验角色")
        val actual = node.config.getOrNull(SemanticsProperties.Role)
        assertTrue(
            "[$label] 节点 $tag 期望角色 $expected，实际 $actual（id=${node.id}）",
            actual == expected,
        )
    }

    /** 断言列表行等节点暴露点击动作（不强制具体角色）。 */
    private fun assertClickableNode(tag: String, label: String) {
        val node = compose.onAllNodesWithTag(tag).fetchSemanticsNodes().firstOrNull()
            ?: error("[$label] 缺少可点击节点 $tag")
        assertTrue(
            "[$label] 节点 $tag 未暴露点击动作（id=${node.id}）",
            node.config.getOrNull(SemanticsActions.OnClick) != null,
        )
    }

    private fun assertButtonContractByTag(tag: String, label: String) {
        val node = compose.onAllNodesWithTag(tag).fetchSemanticsNodes().firstOrNull()
            ?: error("[$label] 缺少按钮节点 $tag")
        assertButtonContract(node, label, "tag=$tag")
    }

    private fun assertButtonContractByText(text: String, label: String) {
        val node = compose.onAllNodesWithText(text).fetchSemanticsNodes().firstOrNull()
            ?: error("[$label] 缺少文本为「$text」的按钮节点")
        assertButtonContract(node, label, "text=\"$text\"")
    }

    /** 按钮命中区（touchBoundsInRoot，含 48dp 最小触摸目标扩展）≥48dp、文字或 contentDescription 非空、角色为 Button。 */
    private fun assertButtonContract(
        node: androidx.compose.ui.semantics.SemanticsNode,
        label: String,
        identifier: String,
    ) {
        val minPx = 48f * pxPerDp()
        val text = node.config.getOrNull(SemanticsProperties.Text)?.joinToString("/") { it.text }
        val cd = node.config.getOrNull(SemanticsProperties.ContentDescription)?.joinToString("/")
        val role = node.config.getOrNull(SemanticsProperties.Role)
        // M3 按钮的 40dp 是可视容器，实际触摸命中区由 minimumInteractiveComponentSize 扩展；
        // 命中区用 touchBoundsInRoot 度量，布局尺寸仅用于诊断输出。
        val touch = node.touchBoundsInRoot
        val layoutLabel = "${"%.1f".format(node.size.width / pxPerDp())}x" +
            "${"%.1f".format(node.size.height / pxPerDp())}dp"
        val touchLabel = "${"%.1f".format(touch.width / pxPerDp())}x" +
            "${"%.1f".format(touch.height / pxPerDp())}dp"
        assertTrue(
            "[$label] 按钮 $identifier 文字与 contentDescription 均为空（id=${node.id}）",
            !text.isNullOrBlank() || !cd.isNullOrBlank(),
        )
        assertTrue(
            "[$label] 按钮 $identifier 命中区不足 48dp：触摸 $touchLabel（布局 $layoutLabel，id=${node.id}）",
            touch.width + 0.5f >= minPx && touch.height + 0.5f >= minPx,
        )
        assertEquals(
            "[$label] 按钮 $identifier 角色应为 $Role.Button，实际 $role（id=${node.id}）",
            Role.Button,
            role,
        )
    }

    private fun nodeOrNull(tag: String): androidx.compose.ui.semantics.SemanticsNode? =
        compose.onAllNodesWithTag(tag).fetchSemanticsNodes().minByOrNull { it.positionInRoot.y }

    private fun assertAnyRow() {
        val rows = compose.onAllNodesWithTag("task_row").fetchSemanticsNodes()
        assertTrue("未找到任何任务行", rows.isNotEmpty())
    }

    private fun assertVisible(vararg tags: String) {
        tags.forEach { tag ->
            val nodes = compose.onAllNodesWithTag(tag).fetchSemanticsNodes()
            assertTrue("[font-scale] 缺少关键节点 $tag", nodes.isNotEmpty())
            nodes.forEach { n ->
                assertTrue("[font-scale] 节点 $tag 高度为 0: ${n.size}", n.size.height > 1)
                assertTrue("[font-scale] 节点 $tag 宽度为 0: ${n.size}", n.size.width > 1)
            }
        }
    }

    private fun assertVerticalOrder(vararg tags: String) {
        val ordered = tags.map { tag ->
            val node = nodeOrNull(tag) ?: error("缺少节点 $tag，无法校验纵向顺序")
            val top = node.positionInRoot.y
            Triple(tag, top, top + node.size.height)
        }
        ordered.zipWithNext { (t1, _, bottom1), (t2, top2, _) ->
            assertTrue("[$t1] 底部 ${bottom1} 与 [$t2] 顶部 ${top2} 纵向重叠", bottom1 <= top2 + 1f)
        }
    }

    private fun scrollToTag(tag: String) {
        runCatching {
            compose.onAllNodes(hasScrollAction())[0].performScrollToNode(hasTestTag(tag))
            compose.waitForIdle()
        }
    }

    private fun seedTasks(cache: app.mosaic.tasks.AccountCache): List<String> = runBlocking {
        val titles = listOf(
            "完成季度报告并同步到服务器",
            "回复客户邮件",
            "整理设计评审纪要",
        )
        titles.mapIndexed { index, title ->
            requireNotNull(cache.writer.create(title, "示例备注 ${index + 1}：用于验证长文本在 2.0 倍字体缩放下换行不截断。"))
        }
    }

    private fun databaseName(account: SessionAccount): String {
        val digest = MessageDigest.getInstance("SHA-256")
            .digest("${account.serverUrl}\u0000${account.userId}".toByteArray(Charsets.UTF_8))
        return "mosaic-tasks-${digest.joinToString("") { "%02x".format(it) }}.db"
    }
}

@Composable
private fun TestShell(
    container: AppContainer,
    cache: app.mosaic.tasks.AccountCache,
    screen: MutableState<String>,
    detailKey: MutableState<String?>,
    pendingPairing: MutableStateFlow<PairingLink?>,
) {
    val preferences by container.preferences.state.collectAsState()
    MosaicTheme(preferences) {
        Scaffold(
            bottomBar = {
                if (screen.value == "list" || screen.value == "search" || screen.value == "settings") {
                    NavigationBar {
                        NavigationBarItem(
                            selected = screen.value == "list" || screen.value == "search",
                            onClick = { screen.value = "list" },
                            icon = { Icon(Icons.Outlined.Checklist, contentDescription = null) },
                            label = { Text(stringResource(R.string.tab_tasks)) },
                            modifier = Modifier.testTag("nav_tasks"),
                        )
                        NavigationBarItem(
                            selected = screen.value == "settings",
                            onClick = { screen.value = "settings" },
                            icon = { Icon(Icons.Outlined.Settings, contentDescription = null) },
                            label = { Text(stringResource(R.string.tab_settings)) },
                            modifier = Modifier.testTag("nav_settings"),
                        )
                    }
                }
            },
        ) { padding ->
            Box(Modifier.fillMaxSize().padding(padding)) {
                when (screen.value) {
                    "login" -> AuthFlow(
                        container = container,
                        pendingPairing = pendingPairing,
                        expired = false,
                    )

                    "list", "search" -> TasksScreen(
                        factory = MosaicViewModelFactory(container, cache),
                        onOpenTask = { key ->
                            detailKey.value = key
                            screen.value = "detail"
                        },
                    )

                    "detail" -> {
                        val key = detailKey.value
                        if (key != null) {
                            BackHandler { screen.value = "list" }
                            TaskDetailScreen(
                                factory = MosaicViewModelFactory(container, cache, key),
                                taskKey = key,
                                onBack = { screen.value = "list" },
                            )
                        }
                    }

                    "settings" -> SettingsScreen(factory = MosaicViewModelFactory(container, cache))
                }
            }
        }
    }
}
