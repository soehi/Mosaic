package app.mosaic.tasks

import android.content.Context
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.ui.test.hasScrollAction
import androidx.compose.ui.test.hasTestTag
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performScrollToNode
import androidx.room.Room
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import app.mosaic.tasks.core.auth.KeystoreTokenStore
import app.mosaic.tasks.core.auth.SessionAccount
import app.mosaic.tasks.core.auth.SessionState
import app.mosaic.tasks.core.config.ServerAddress
import app.mosaic.tasks.core.data.AttachmentHashing
import app.mosaic.tasks.core.data.AttachmentService
import app.mosaic.tasks.core.data.AttachmentTransport
import app.mosaic.tasks.core.data.TaskRepository
import app.mosaic.tasks.core.data.TaskWriter
import app.mosaic.tasks.core.data.db.AttachmentEntity
import app.mosaic.tasks.core.data.db.MosaicDatabase
import app.mosaic.tasks.core.wire.AttachmentDto
import app.mosaic.tasks.core.wire.AttachmentManifestDto
import app.mosaic.tasks.core.wire.SessionDto
import app.mosaic.tasks.core.wire.UserDto
import app.mosaic.tasks.prefs.AppPreferences
import app.mosaic.tasks.prefs.LanguageMode
import app.mosaic.tasks.prefs.ThemeMode
import app.mosaic.tasks.prefs.UiPreferences
import app.mosaic.tasks.ui.MosaicViewModelFactory
import app.mosaic.tasks.ui.settings.SettingsScreen
import app.mosaic.tasks.ui.tasks.AttachmentDownloads
import app.mosaic.tasks.ui.theme.MosaicTheme
import java.io.File
import java.security.MessageDigest
import java.util.UUID
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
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
 * “清除本地数据”验收：只清当前账号的任务/附件/同步游标/outbox 与下载目录，
 * 保留主题、取色、语言与登录，或清理后退出并清令牌；二次确认前不动任何数据。
 * 不依赖联调服务器：会话为合成令牌，回环地址不可达，引导会以离线/AuthRequired 收场。
 */
@RunWith(AndroidJUnit4::class)
class LocalDataSettingsInstrumentedTest {
    @get:Rule
    val compose = createComposeRule()

    private val context: Context = InstrumentationRegistry.getInstrumentation().targetContext
    private lateinit var container: AppContainer
    private lateinit var preferences: AppPreferences
    private lateinit var originalPreferences: UiPreferences
    private val accounts = mutableListOf<SessionAccount>()

    @Before
    fun setUp() {
        preferences = AppPreferences(context)
        originalPreferences = preferences.state.value
        preferences.setThemeMode(ThemeMode.DARK)
        preferences.setDynamicColor(false)
        preferences.setLanguage(LanguageMode.CHINESE)
        container = AppContainer(context)
    }

    @After
    fun tearDown() {
        preferences.setThemeMode(originalPreferences.themeMode)
        preferences.setDynamicColor(originalPreferences.dynamicColor)
        preferences.setLanguage(originalPreferences.language)
        accounts.forEach { account ->
            val name = databaseName(account)
            listOf("", "-wal", "-shm").forEach { suffix ->
                runCatching { context.getDatabasePath(name + suffix).delete() }
            }
            AttachmentDownloads.accountDirectory(context, account).deleteRecursively()
        }
    }

    @Test
    fun keepsSessionClearsAccountDataAndRebootstraps() = runBlocking {
        val account = newAccount()
        val cache = container.cacheFor(account)
        val taskKey = requireNotNull(cache.writer.create("离线任务", "未发送的备注"))
        assertEquals(1, cache.repository.countVisible())
        assertEquals(1, cache.outbox.count())
        val downloadDir = AttachmentDownloads.accountDirectory(context, account).apply { mkdirs() }
        File(downloadDir, "downloaded.pdf").writeBytes(ByteArray(8))
        File(downloadDir, "download-partial.part").writeBytes(ByteArray(2))

        val result = container.clearLocalData(account)

        assertEquals(0, cache.repository.countVisible())
        assertEquals(0, cache.outbox.count())
        assertTrue(withTimeout(2_000) { cache.repository.observeSyncState().first() } == null)
        assertTrue(withTimeout(2_000) { cache.repository.observeTask(taskKey).first() } == null)
        assertFalse(downloadDir.exists())
        assertEquals(2, result.deletedFiles)
        assertTrue(result.failedPaths.isEmpty())
        assertFalse(result.signedOut)
        // sync_state 已清空，引导必然发起；无匹配活动会话时以 AuthRequired 收场，绝不联网。
        assertNotNull(result.rebootstrap)
        assertEquals(originalPrefsSnapshot(), preferences.state.value)
    }

    @Test
    fun clearIsScopedToCurrentAccount() = runBlocking {
        val accountA = newAccount()
        val accountB = newAccount()
        val cacheA = container.cacheFor(accountA)
        val cacheB = container.cacheFor(accountB)
        cacheA.writer.create("A 的任务", "")
        cacheB.writer.create("B 的任务", "")
        val dirA = AttachmentDownloads.accountDirectory(context, accountA).apply { mkdirs() }
        val dirB = AttachmentDownloads.accountDirectory(context, accountB).apply { mkdirs() }
        File(dirA, "a.pdf").writeBytes(ByteArray(4))
        File(dirB, "b.pdf").writeBytes(ByteArray(4))

        container.clearLocalData(accountA)

        assertEquals(0, cacheA.repository.countVisible())
        assertEquals(1, cacheB.repository.countVisible())
        assertFalse(dirA.exists())
        assertTrue(File(dirB, "b.pdf").exists())
        assertEquals(1, cacheB.outbox.count())
    }

    @Test
    fun signsOutClearsTokensAndKeepsSettings() = runBlocking {
        val config = requireNotNull(ServerAddress.normalize("http://127.0.0.1:3"))
        val userId = UUID.randomUUID().toString()
        container.session.adopt(
            config,
            SessionDto(
                accessToken = "test-access",
                refreshToken = "test-refresh",
                expiresIn = 3_600,
                user = UserDto(id = userId, email = "local-data@example.test"),
            ),
        )
        val account = SessionAccount(config.baseUrl, userId)
        accounts += account
        assertTrue(container.session.state.value is SessionState.Active)
        val cache = container.cacheFor(account)
        cache.writer.create("待清理任务", "")
        val downloadDir = AttachmentDownloads.accountDirectory(context, account).apply { mkdirs() }
        File(downloadDir, "cached.pdf").writeBytes(ByteArray(4))

        val result = container.clearLocalDataAndSignOut(account)

        assertTrue(result.signedOut)
        assertFalse(container.session.state.value is SessionState.Active)
        assertEquals(null, KeystoreTokenStore(context).load(config.baseUrl))
        assertEquals(0, cache.repository.countVisible())
        assertEquals(0, cache.outbox.count())
        assertFalse(downloadDir.exists())
        assertEquals(originalPrefsSnapshot(), preferences.state.value)
    }

    @Test
    fun settingsConfirmBeforeClearingAndBothActionsWork() {
        val config = requireNotNull(ServerAddress.normalize("http://127.0.0.1:3"))
        val userId = UUID.randomUUID().toString()
        runBlocking {
            container.session.adopt(
                config,
                SessionDto(
                    accessToken = "ui-access",
                    refreshToken = "ui-refresh",
                    expiresIn = 3_600,
                    user = UserDto(id = userId, email = "ui@example.test"),
                ),
            )
        }
        val account = SessionAccount(config.baseUrl, userId)
        accounts += account
        val cache = container.cacheFor(account)
        runBlocking { requireNotNull(cache.writer.create("确认前不应消失", "")) }
        val downloadDir = AttachmentDownloads.accountDirectory(context, account).apply { mkdirs() }
        File(downloadDir, "ui.pdf").writeBytes(ByteArray(4))

        compose.setContent {
            val current by container.preferences.state.collectAsState()
            MosaicTheme(current) {
                SettingsScreen(MosaicViewModelFactory(container, cache))
            }
        }

        // 第一次点击只弹确认框，不清理。
        scrollTo("settings_clear_keep")
        compose.onNodeWithTag("settings_clear_keep").performClick()
        compose.onNodeWithText(stringOf(R.string.settings_clear_cache_message)).assertExists()
        assertEquals(1, runBlocking { cache.repository.countVisible() })
        compose.onNodeWithText(stringOf(R.string.action_cancel)).performClick()
        assertEquals(1, runBlocking { cache.repository.countVisible() })

        // 确认“保留登录”：清空数据、删下载文件并触发重新引导。
        scrollTo("settings_clear_keep")
        compose.onNodeWithTag("settings_clear_keep").performClick()
        compose.onNodeWithText(stringOf(R.string.action_clear)).performClick()
        compose.waitUntil(10_000) { runBlocking { cache.repository.countVisible() } == 0 }
        assertFalse(downloadDir.exists())
        assertTrue(container.session.state.value is SessionState.Active)
        assertEquals(originalPrefsSnapshot(), preferences.state.value)

        // 再确认“清除并退出”：清令牌并回到未登录状态。
        scrollTo("settings_clear_signout")
        compose.onNodeWithTag("settings_clear_signout").performClick()
        compose.onNodeWithText(stringOf(R.string.settings_clear_signout_message)).assertExists()
        compose.onNodeWithText(stringOf(R.string.action_clear_signout)).performClick()
        compose.waitUntil(10_000) { container.session.state.value !is SessionState.Active }
        assertEquals(null, KeystoreTokenStore(context).load(config.baseUrl))
        assertEquals(0, runBlocking { cache.repository.countVisible() })
        assertEquals(originalPrefsSnapshot(), preferences.state.value)
    }

    @Test
    fun downloadCacheDirectoryMatchesTheClearedDirectory() = runBlocking {
        // 目录算法必须与 AttachmentService 一致，否则清理会漏掉真实下载文件。
        val database = Room.inMemoryDatabaseBuilder(context, MosaicDatabase::class.java)
            .allowMainThreadQueries()
            .build()
        try {
            val account = newAccount()
            val payload = "downloaded-attachment".toByteArray()
            val attachmentId = UUID.randomUUID().toString()
            val writer = TaskWriter(database, deviceId = "test-device", clock = { 1_700_000_000_000L })
            val taskKey = requireNotNull(writer.create("附件任务", ""))
            database.attachmentDao().upsertAll(
                listOf(
                    AttachmentEntity(
                        id = attachmentId,
                        taskKey = taskKey,
                        fileName = "note.txt",
                        sizeBytes = payload.size.toLong(),
                        sha256 = AttachmentHashing.sha256Hex(payload),
                        addedAtUtc = "2026-01-01T00:00:00Z",
                        serverRevision = 1,
                        deleted = false,
                    ),
                ),
            )
            val transport = object : AttachmentTransport {
                override suspend fun manifest() = AttachmentManifestDto()
                override suspend fun upload(
                    id: String,
                    taskId: String,
                    fileName: String,
                    sha256: String,
                    file: File,
                ): AttachmentDto = error("unused")

                override suspend fun download(id: String, destination: File) {
                    destination.writeBytes(payload)
                }
            }
            val service = AttachmentService(
                context = context,
                database = database,
                writer = writer,
                transport = transport,
                account = account,
                clock = { 1_700_000_000_000L },
            )

            val downloaded = service.download(attachmentId, "note.txt")
            assertEquals(
                AttachmentDownloads.accountDirectory(context, account),
                downloaded.parentFile,
            )
            // 附件投影与同步状态在同一事务里清空。
            TaskRepository(database).clearLocalData()
            assertEquals(null, database.attachmentDao().findById(attachmentId))
            val outcome = AttachmentDownloads.clear(context, account)
            assertEquals(1, outcome.deletedFiles)
            assertTrue(outcome.complete)
            assertFalse(downloaded.exists())
        } finally {
            database.close()
        }
    }

    @Test
    fun reportsFilesThatCannotBeDeleted() {
        val account = newAccount()
        val dir = AttachmentDownloads.accountDirectory(context, account).apply { mkdirs() }
        val locked = File(dir, "locked.pdf").apply { writeBytes(ByteArray(4)) }
        assertTrue(dir.setWritable(false, false))
        try {
            val outcome = AttachmentDownloads.clear(context, account)
            assertFalse(outcome.complete)
            assertTrue(outcome.failedPaths.any { it.endsWith("locked.pdf") })
        } finally {
            dir.setWritable(true, true)
            locked.delete()
            dir.delete()
        }
    }

    private fun scrollTo(tag: String) {
        compose.onNode(hasScrollAction()).performScrollToNode(hasTestTag(tag))
    }

    private fun stringOf(id: Int): String = context.getString(id)

    private fun originalPrefsSnapshot() = UiPreferences(
        themeMode = ThemeMode.DARK,
        dynamicColor = false,
        language = LanguageMode.CHINESE,
    )

    private fun newAccount(): SessionAccount =
        SessionAccount("http://127.0.0.1:3/", UUID.randomUUID().toString()).also { accounts += it }

    private fun databaseName(account: SessionAccount): String {
        val digest = MessageDigest.getInstance("SHA-256")
            .digest("${account.serverUrl}\u0000${account.userId}".toByteArray(Charsets.UTF_8))
        return "mosaic-tasks-${digest.joinToString("") { "%02x".format(it) }}.db"
    }
}