package app.mosaic.tasks

import android.content.Context
import androidx.activity.ComponentActivity
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.MotionScheme
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import app.mosaic.tasks.core.auth.SessionAccount
import app.mosaic.tasks.core.auth.SessionState
import app.mosaic.tasks.core.config.ServerAddress
import app.mosaic.tasks.core.data.db.OutboxEntity
import app.mosaic.tasks.core.wire.SessionDto
import app.mosaic.tasks.core.wire.UserDto
import app.mosaic.tasks.ui.tasks.SyncStatusBar
import app.mosaic.tasks.ui.tasks.TaskDetailViewModel
import java.security.MessageDigest
import java.util.UUID
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

/**
 * 同步失败的可见性验收：
 * - 状态栏在 outbox 有 failed/conflict 时优先报失败，而不是用「待同步」盖住；
 * - 只有 pending 时才显示待同步计数与进入 outbox 的入口；
 * - 详情页保存后按真实同步结果提示：离线提示已存本机，冲突给出原因。
 *
 * 不依赖联调服务器：会话为合成令牌，回环地址不可达，同步以 Offline 收场。
 */
@RunWith(AndroidJUnit4::class)
class SyncFeedbackInstrumentedTest {
    @get:Rule
    val compose = createAndroidComposeRule<ComponentActivity>()

    private val context: Context = InstrumentationRegistry.getInstrumentation().targetContext
    private lateinit var container: AppContainer
    private val accounts = mutableListOf<SessionAccount>()
    private val userId = UUID.randomUUID().toString()

    @Before
    fun setUp() {
        container = AppContainer(context)
        runBlocking {
            container.session.adopt(
                requireNotNull(ServerAddress.normalize("http://127.0.0.1:3")),
                SessionDto(
                    accessToken = "sync-feedback-access",
                    refreshToken = "sync-feedback-refresh",
                    expiresIn = 3_600,
                    user = UserDto(id = userId, email = "sync-feedback@example.test"),
                ),
            )
        }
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

    @Test
    fun statusBarShowsFailedAndConflictBeforePending() {
        val opens = intArrayOf(0)
        setStatusBar(failedCount = 2, pendingCount = 1, opens = opens)

        compose.onNodeWithText(
            context.getString(R.string.tasks_sync_attention, 2),
        ).assertIsDisplayed()
        compose.onNodeWithText(
            context.getString(R.string.tasks_offline_pending, 1),
        ).assertDoesNotExist()
        compose.onNodeWithTag("outbox_open").performClick()
        compose.runOnIdle { assertEquals(1, opens[0]) }
    }

    @Test
    fun statusBarShowsPendingOnlyWhenNothingFailed() {
        val opens = intArrayOf(0)
        setStatusBar(failedCount = 0, pendingCount = 3, opens = opens)

        compose.onNodeWithText(
            context.getString(R.string.tasks_offline_pending, 3),
        ).assertIsDisplayed()
        compose.onNodeWithTag("outbox_open").performClick()
        compose.runOnIdle { assertEquals(1, opens[0]) }
    }

    @Test
    fun saveKeepsLocalCopyAndSaysSoWhenOffline() = runBlocking {
        val cache = activeCache()
        val taskKey = requireNotNull(cache.writer.create("离线保存", "未同步的备注"))
        val model = TaskDetailViewModel(container, cache, taskKey)

        model.edit("离线保存（改）", "未同步的备注")

        val message = withTimeout(30_000) { model.message.first { it != null } }
        assertEquals(R.string.sync_saved_local, message!!.resId)
        assertTrue(cache.outbox.count() > 0)
    }

    @Test
    fun saveSaysConflictAndKeepsLocalCopyWhenOutboxHasConflict() = runBlocking {
        val cache = activeCache()
        val taskKey = requireNotNull(cache.writer.create("冲突任务", ""))
        cache.outbox.insert(
            OutboxEntity(
                operationId = "sync-feedback-conflict",
                taskKey = taskKey,
                payloadJson = "{}",
                deleted = false,
                baseServerRevision = 1,
                clientRevision = 1,
                status = OutboxEntity.CONFLICT,
                createdAtEpochMs = System.currentTimeMillis(),
            ),
        )
        val model = TaskDetailViewModel(container, cache, taskKey)

        model.edit("冲突任务（改）", "")

        val message = withTimeout(30_000) { model.message.first { it != null } }
        assertEquals(R.string.sync_conflict_kept_local, message!!.resId)
        assertTrue(cache.outbox.count() > 0)
    }

    private fun setStatusBar(failedCount: Int, pendingCount: Int, opens: IntArray) {
        compose.setContent {
            MaterialTheme(motionScheme = MotionScheme.expressive()) {
                SyncStatusBar(
                    syncState = null,
                    syncing = false,
                    failedCount = failedCount,
                    pendingCount = pendingCount,
                    onOpenOutbox = { opens[0] += 1 },
                    error = null,
                    degraded = false,
                )
            }
        }
    }

    private suspend fun activeCache(): AccountCache {
        assertTrue(container.session.state.value is SessionState.Active)
        val config = requireNotNull(ServerAddress.normalize("http://127.0.0.1:3"))
        val account = SessionAccount(config.baseUrl, userId)
        accounts += account
        return container.cacheFor(account)
    }

    private fun databaseName(account: SessionAccount): String {
        val digest = java.security.MessageDigest.getInstance("SHA-256")
            .digest("${account.serverUrl}\u0000${account.userId}".toByteArray(Charsets.UTF_8))
        return "mosaic-tasks-${digest.joinToString("") { "%02x".format(it) }}.db"
    }
}