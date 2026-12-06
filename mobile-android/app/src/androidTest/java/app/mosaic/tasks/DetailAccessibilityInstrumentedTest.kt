package app.mosaic.tasks

import android.content.Context
import android.app.UiAutomation
import android.graphics.Rect
import android.os.ParcelFileDescriptor
import android.util.Log
import android.view.accessibility.AccessibilityNodeInfo
import androidx.activity.ComponentActivity
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.ui.test.SemanticsNodeInteraction
import androidx.compose.ui.test.assert
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.hasClickAction
import androidx.compose.ui.test.hasScrollAction
import androidx.compose.ui.test.hasTestTag
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithTag
import androidx.compose.ui.test.onNodeWithContentDescription
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performScrollToNode
import androidx.compose.ui.semantics.SemanticsProperties
import androidx.compose.ui.semantics.getOrNull
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import app.mosaic.tasks.core.auth.SessionAccount
import app.mosaic.tasks.ui.MosaicViewModelFactory
import app.mosaic.tasks.ui.tasks.TaskDetailScreen
import app.mosaic.tasks.ui.theme.MosaicTheme
import java.io.File
import java.security.MessageDigest
import java.util.UUID
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

/**
 * 节点 ANDROID-TASK-DETAIL-ACTIONS 的 TalkBack 无障碍验收（脚本化，不用 adb 逐个点击）。
 *
 * 三个用例：
 * 1. [detailControlsExposeAccessibleNames]：详情页主操作、编辑、更多菜单、删除、附件、返回
 *    逐项断言可见、可点击，且文本或 contentDescription 非空（Compose 语义树即 TalkBack 朗读来源）。
 * 2. [mainActionActivatesBothDirections]：通过语义 performClick（等价 TalkBack 双击）完成
 *    “完成 → 未完成”的双向切换，并断言按钮文案与本地任务状态。
 * 3. [talkbackReadsDetailControls]：用 UiAutomation.executeShellCommand 临时启用真实 TalkBack，
 *    再遍历 uiAutomation 无障碍节点树，断言详情页关键控件节点带非空 text/contentDescription；
 *    结束时在 @After 复原设备无障碍设置。
 *
 * 不依赖联调服务器：使用合成账号 + 本地 Room 缓存，会话保持初始（非 Active），
 * 因此 TaskDetailViewModel 的写入只落本地、不发起网络刷新。渲染真实的生产 [TaskDetailScreen]。
 */
@RunWith(AndroidJUnit4::class)
class DetailAccessibilityInstrumentedTest {
    @get:Rule
    val compose = createAndroidComposeRule<ComponentActivity>()

    private val context: Context = InstrumentationRegistry.getInstrumentation().targetContext

    private lateinit var container: AppContainer
    private lateinit var cache: AccountCache
    private val accounts = mutableListOf<SessionAccount>()

    private var originalEnabledServices: String = ""
    private var originalAccessibilityEnabled: String = ""
    private var talkbackTouched: Boolean = false
    private var cachedUiAutomation: UiAutomation? = null

    private fun localized(id: Int, vararg args: Any): String =
        InstrumentationRegistry.getInstrumentation().targetContext.getString(id, *args)

    @Before
    fun setUp() {
        container = AppContainer(context)
        val account = SessionAccount("http://127.0.0.1:3/", UUID.randomUUID().toString())
        accounts += account
        cache = container.cacheFor(account)
        // 无障碍设置只在 talkbackReadsDetailControls 内读取/改动，避免其余用例触碰 UiAutomation。
    }

    @After
    fun tearDown() {
        // 仅当用例确实改动过无障碍设置时才复原（无论是否抛异常都执行）。
        if (talkbackTouched) {
            restoreAccessibilitySettings()
            talkbackTouched = false
        }
        accounts.forEach { account ->
            val name = databaseName(account)
            listOf("", "-wal", "-shm").forEach { suffix ->
                runCatching { context.getDatabasePath(name + suffix).delete() }
            }
        }
    }

    // ------------------------------------------------------------------
    // 用例 1：控件可读、可聚焦（可点击）、可激活，标签非空
    // ------------------------------------------------------------------

    @Test
    fun detailControlsExposeAccessibleNames() {
        val key = seedTask("无障碍详情任务", "用于 TalkBack 验收的备注")
        showDetail(key)

        // 主操作：完成/恢复未完成，文本随状态变化。
        assertLabelledClickable(
            interaction = compose.onNodeWithTag("task_action_complete"),
            expectText = localized(R.string.task_mark_completed),
            label = "主操作 button",
        )
        // 编辑：直接入口，文本非空。
        assertLabelledClickable(
            interaction = compose.onNodeWithTag("task_action_edit"),
            expectText = localized(R.string.action_edit),
            label = "编辑 button",
        )
        // 更多菜单：图标按钮，靠 contentDescription 朗读。
        assertLabelledClickable(
            interaction = compose.onNodeWithTag("task_action_more"),
            expectContentDescription = localized(R.string.task_more_actions),
            label = "更多菜单 icon",
        )

        // 附件：滚动到可达区域后断言。
        scrollToTag("attachment_add")
        assertLabelledClickable(
            interaction = compose.onNodeWithTag("attachment_add"),
            expectText = localized(R.string.attachment_add),
            label = "添加附件 button",
        )

        // 返回：TopAppBar 导航图标，靠 contentDescription 朗读。
        val backCd = localized(R.string.action_back)
        val back = compose.onNodeWithContentDescription(backCd)
        back.assertIsDisplayed()
        back.assert(hasClickAction())
        assertTrue("返回按钮 contentDescription 不应为空", backCd.isNotBlank())

        // 删除：位于“更多”菜单内，展开后断言（放在最后，避免后续需要关闭菜单）。
        compose.onNodeWithTag("task_action_more").performClick()
        compose.waitForIdle()
        assertLabelledClickable(
            interaction = compose.onNodeWithTag("task_action_archive"),
            expectText = localized(R.string.task_archive),
            label = "归档菜单项",
        )
        assertLabelledClickable(
            interaction = compose.onNodeWithTag("task_action_delete"),
            expectText = localized(R.string.action_delete),
            label = "删除菜单项",
        )
    }

    // ------------------------------------------------------------------
    // 用例 2：主操作双向激活（语义 performClick == TalkBack 双击）
    // ------------------------------------------------------------------

    @Test
    fun mainActionActivatesBothDirections() {
        val key = seedTask("双向切换任务", "")
        showDetail(key)

        assertEquals("新任务应为未完成", false, taskCompleted(key))
        assertTrue(
            "初始主操作应显示“完成”",
            buttonText("task_action_complete") == localized(R.string.task_mark_completed),
        )

        // 第一次激活：完成。
        compose.onNodeWithTag("task_action_complete").performClick()
        compose.waitUntil(timeoutMillis = 10_000) {
            buttonText("task_action_complete") == localized(R.string.task_mark_open)
        }
        assertEquals(
            "激活后主操作应切换为“恢复未完成”",
            localized(R.string.task_mark_open),
            buttonText("task_action_complete"),
        )
        assertTrue("本地任务应被标记完成", taskCompleted(key))

        // 第二次激活：恢复未完成。
        compose.onNodeWithTag("task_action_complete").performClick()
        compose.waitUntil(timeoutMillis = 10_000) {
            buttonText("task_action_complete") == localized(R.string.task_mark_completed)
        }
        assertEquals(
            "再次激活后主操作应恢复为“完成”",
            localized(R.string.task_mark_completed),
            buttonText("task_action_complete"),
        )
        assertFalse("本地任务应恢复为未完成", taskCompleted(key))
    }

    // ------------------------------------------------------------------
    // 用例 3：真实开启 TalkBack 后读取无障碍节点树
    // ------------------------------------------------------------------

    @Test
    fun talkbackReadsDetailControls() {
        val title = "TalkBack 朗读任务"
        val key = seedTask(title, "节点树断言备注")
        showDetail(key)
        // 开启前完成一切导航与滚动（避免 TalkBack 拦截 Compose 交互）。
        scrollToTag("attachment_add")
        compose.waitForIdle()

        val expected = linkedMapOf(
            "主操作" to localized(R.string.task_mark_completed),
            "编辑" to localized(R.string.action_edit),
            "更多菜单" to localized(R.string.task_more_actions),
            "附件" to localized(R.string.attachment_add),
            "返回" to localized(R.string.action_back),
        )
        val clickableLabels = expected.filterKeys { it != "任务标题" }
        val snapDir = File(context.getExternalFilesDir(null), "").apply { mkdirs() }
        val nodeFile = File(snapDir, "talkback-nodes.txt")
        val logFile = File(snapDir, "talkback-logcat.txt")

        // 记录原始无障碍设置并标记本次用例会改动，供 finally 与 @After 复原。
        originalEnabledServices = shell("settings get secure enabled_accessibility_services").trim()
        originalAccessibilityEnabled = shell("settings get secure accessibility_enabled").trim()
        talkbackTouched = true

        try {
            // 临时启用真实 TalkBack 服务（脚本化，替代手动点按）。
            shell(
                "settings put secure enabled_accessibility_services " +
                    "com.google.android.marvin.talkback/com.google.android.marvin.talkback.TalkBackService",
            )
            shell("settings put secure accessibility_enabled 1")

            // 等待无障碍服务连接并把详情页节点树暴露出来（最多 ~12s）。
            var snapshot = AccessibilitySnapshot(emptyList())
            val deadline = System.currentTimeMillis() + 12_000
            while (System.currentTimeMillis() < deadline) {
                snapshot = collectAccessibilitySnapshot()
                if (snapshot.hasLabel(localized(R.string.task_more_actions))) break
                Thread.sleep(400)
            }

            // 证据一：无障碍节点树摘要。
            nodeFile.writeText(
                buildString {
                    appendLine("=== TalkBack 无障碍节点树（uiAutomation） ===")
                    appendLine("generatedAtMillis=${System.currentTimeMillis()}")
                    appendLine("device=PKG110 sdk=${android.os.Build.VERSION.SDK_INT}")
                    appendLine("nodes=${snapshot.nodes.size}")
                    appendLine()
                    appendLine(snapshot.render())
                },
            )
            // 同时写入 logcat，保证即使应用被卸载也能通过 adb logcat 取回证据。
            Log.i("MosaicTalkback", "=== TalkBack 无障碍节点树（uiAutomation） ===")
            Log.i("MosaicTalkback", "nodes=${snapshot.nodes.size}")
            snapshot.render().lineSequence().forEach { Log.i("MosaicTalkback", it) }

            // 附带 TalkBack/TTS 日志片段（尽力而为，不阻塞判定）。
            val logcat = runCatching {
                shell("logcat -d -t 600 -s TalkBackService TTS AccessibilityService")
            }.getOrDefault("")
            logFile.writeText(logcat)

            // 应用退出/测试结束时会被卸载清数据，故把证据经 shell(base64) 写入 /sdcard/Download 持久留存。
            writeEvidenceToDownloads("mosaic-talkback-nodes.txt", nodeFile.readText())
            writeEvidenceToDownloads("mosaic-talkback-logcat.txt", logcat)

            // 断言：每个关键控件在无障碍节点树中都存在，且带非空 text/contentDescription。
            for ((role, label) in expected) {
                val node = snapshot.findByLabel(label)
                assertNotNull("TalkBack 节点树缺少「$role」的节点（标签「$label」）", node)
                val nonEmpty = !node!!.text.isNullOrBlank() || !node.contentDescription.isNullOrBlank()
                assertTrue("「$role」节点 text/contentDescription 不应为空", nonEmpty)
            }
            // 断言：可激活控件在无障碍树中存在自身或祖先可点击的节点。
            for ((role, label) in clickableLabels) {
                val node = snapshot.findActivatableByLabel(label)
                assertNotNull("「$role」节点在无障碍树中应可点击（含可点击祖先）", node)
            }
            // 断言：任务标题文本进入节点树（详情内容可被朗读）。
            assertNotNull("TalkBack 节点树缺少任务标题节点", snapshot.findByLabel(title))
        } finally {
            // 用例内即复原一次，缩短 TalkBack 开启时长；@After 再兜底复原。
            restoreAccessibilitySettings()
            talkbackTouched = false
        }
    }

    // ------------------------------------------------------------------
    // 辅助
    // ------------------------------------------------------------------

    private fun showDetail(taskKey: String) {
        compose.setContent {
            val preferences by container.preferences.state.collectAsState()
            MosaicTheme(preferences) {
                TaskDetailScreen(
                    factory = MosaicViewModelFactory(container, cache, taskKey),
                    taskKey = taskKey,
                    onBack = { },
                )
            }
        }
        compose.waitForIdle()
        compose.waitUntil(timeoutMillis = 10_000) {
            compose.onAllNodesWithTag("task_action_complete").fetchSemanticsNodes().isNotEmpty()
        }
    }

    private fun scrollToTag(tag: String) {
        runCatching {
            compose.onAllNodes(hasScrollAction())[0].performScrollToNode(hasTestTag(tag))
            compose.waitForIdle()
        }
    }

    /** 断言控件可见、可点击（可激活），且 text 或 contentDescription 非空。 */
    private fun assertLabelledClickable(
        interaction: SemanticsNodeInteraction,
        label: String,
        expectText: String? = null,
        expectContentDescription: String? = null,
    ) {
        interaction.assertIsDisplayed()
        interaction.assert(hasClickAction())

        val node = interaction.fetchSemanticsNode()
        val text = node.config.getOrNull(SemanticsProperties.Text)
            ?.joinToString("/") { it.text }
            .orEmpty()
        val cd = node.config.getOrNull(SemanticsProperties.ContentDescription)
            ?.joinToString("/")
            .orEmpty()

        assertTrue("$label：text 与 contentDescription 均为空，TalkBack 无法朗读", text.isNotBlank() || cd.isNotBlank())
        if (expectText != null) {
            assertTrue("$label：文本应为「$expectText」，实际「$text」", text.contains(expectText))
        }
        if (expectContentDescription != null) {
            assertTrue(
                "$label：contentDescription 应为「$expectContentDescription」，实际「$cd」",
                cd.contains(expectContentDescription),
            )
        }
    }

    private fun buttonText(tag: String): String {
        val node = compose.onAllNodesWithTag(tag).fetchSemanticsNodes().firstOrNull()
            ?: return ""
        return node.config.getOrNull(SemanticsProperties.Text)?.joinToString("/") { it.text }.orEmpty()
    }

    private fun taskCompleted(key: String): Boolean = runBlocking {
        cache.repository.observeTask(key).first()?.isCompleted ?: error("任务 $key 不存在")
    }

    private fun seedTask(title: String, notes: String): String = runBlocking {
        requireNotNull(cache.writer.create(title, notes))
    }

    private fun databaseName(account: SessionAccount): String {
        val digest = MessageDigest.getInstance("SHA-256")
            .digest("${account.serverUrl}\u0000${account.userId}".toByteArray(Charsets.UTF_8))
        return "mosaic-tasks-${digest.joinToString("") { "%02x".format(it) }}.db"
    }

    /**
     * 获取（并缓存）UiAutomation。使用 FLAG_DONT_SUPPRESS_ACCESSIBILITY_SERVICES，
     * 使我们的 UiAutomation 连接不会反过来抑制 TalkBack。启动瞬间若上一进程残留
     * 的 UiAutomation 尚未被系统回收（“already registered”），带退避重试等待其释放。
     */
    private fun automation(): UiAutomation {
        cachedUiAutomation?.let { return it }
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        var lastError: Throwable? = null
        repeat(40) {
            try {
                val automation = instrumentation.getUiAutomation(
                    UiAutomation.FLAG_DONT_SUPPRESS_ACCESSIBILITY_SERVICES,
                )
                cachedUiAutomation = automation
                return automation
            } catch (error: Throwable) {
                lastError = error
                Thread.sleep(300)
            }
        }
        throw IllegalStateException("无法连接 UiAutomation", lastError)
    }

    /** 执行 shell 命令并返回标准输出（UiAutomation 以 shell uid 运行）。 */
    private fun shell(cmd: String): String {
        val fd: ParcelFileDescriptor = automation().executeShellCommand(cmd)
        return ParcelFileDescriptor.AutoCloseInputStream(fd).use {
            it.readBytes().toString(Charsets.UTF_8)
        }
    }

    /** 把证据经 shell(base64) 写入 /sdcard/Download，避免测试结束卸载应用后丢失。 */
    private fun writeEvidenceToDownloads(name: String, content: String) {
        val b64 = android.util.Base64.encodeToString(
            content.toByteArray(Charsets.UTF_8),
            android.util.Base64.NO_WRAP,
        )
        runCatching { shell("echo $b64 | base64 -d > /sdcard/Download/$name") }
    }

    private fun restoreAccessibilitySettings() {
        if (originalEnabledServices.isBlank() || originalEnabledServices == "null") {
            runCatching { shell("settings delete secure enabled_accessibility_services") }
        } else {
            runCatching { shell("settings put secure enabled_accessibility_services '$originalEnabledServices'") }
        }
        if (originalAccessibilityEnabled.isBlank() || originalAccessibilityEnabled == "null") {
            runCatching { shell("settings delete secure accessibility_enabled") }
        } else {
            runCatching { shell("settings put secure accessibility_enabled $originalAccessibilityEnabled") }
        }
    }

    // ------------------------------------------------------------------
    // 无障碍节点树抓取
    // ------------------------------------------------------------------

    private data class A11yNode(
        val text: String,
        val contentDescription: String,
        val className: String,
        val clickable: Boolean,
        val activatable: Boolean,
        val depth: Int,
        val bounds: String,
    )

    private data class AccessibilitySnapshot(val nodes: List<A11yNode>) {
        fun labels(): List<String> =
            nodes.flatMap { listOf(it.text, it.contentDescription) }.filter { it.isNotBlank() }

        fun hasLabel(label: String): Boolean = findByLabel(label) != null

        private fun matches(n: A11yNode, label: String): Boolean =
            n.text.trim() == label.trim() ||
                n.contentDescription.trim() == label.trim() ||
                n.text.contains(label) ||
                n.contentDescription.contains(label)

        fun findByLabel(label: String): A11yNode? = nodes.firstOrNull { matches(it, label) }

        fun findActivatableByLabel(label: String): A11yNode? =
            nodes.firstOrNull { it.activatable && matches(it, label) }

        fun render(): String = buildString {
            nodes.forEach { n ->
                append("  ".repeat(n.depth))
                append("[${n.className}]")
                if (n.text.isNotBlank()) append(" text=\"${n.text}\"")
                if (n.contentDescription.isNotBlank()) append(" cd=\"${n.contentDescription}\"")
                append(" clickable=${n.clickable} activatable=${n.activatable} bounds=${n.bounds}")
                appendLine()
            }
        }
    }

    private fun collectAccessibilitySnapshot(): AccessibilitySnapshot {
        val auto = automation()
        val roots = mutableListOf<AccessibilityNodeInfo>()
        runCatching { auto.rootInActiveWindow?.let { roots += it } }
        runCatching {
            auto.windows?.forEach { window -> window.root?.let { roots += it } }
        }
        val out = mutableListOf<A11yNode>()
        roots.forEach { walk(it, 0, out, ancestorClickable = false) }
        return AccessibilitySnapshot(out)
    }

    private fun walk(
        node: AccessibilityNodeInfo?,
        depth: Int,
        out: MutableList<A11yNode>,
        ancestorClickable: Boolean,
    ) {
        if (node == null || depth > 40) return
        val rect = Rect()
        runCatching { node.getBoundsInScreen(rect) }
        val selfClickable = node.isClickable
        val activatable = selfClickable || ancestorClickable
        out += A11yNode(
            text = node.text?.toString().orEmpty(),
            contentDescription = node.contentDescription?.toString().orEmpty(),
            className = node.className?.toString().orEmpty(),
            clickable = selfClickable,
            activatable = activatable,
            depth = depth,
            bounds = rect.toShortString(),
        )
        for (i in 0 until node.childCount) {
            walk(runCatching { node.getChild(i) }.getOrNull(), depth + 1, out, activatable)
        }
    }
}
