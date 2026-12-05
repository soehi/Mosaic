package app.mosaic.tasks

import android.content.Context
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import app.mosaic.tasks.core.auth.SessionAccount
import app.mosaic.tasks.core.data.AttachmentHashing
import app.mosaic.tasks.core.data.AttachmentService
import app.mosaic.tasks.core.data.AttachmentTransport
import app.mosaic.tasks.core.data.db.AttachmentEntity
import app.mosaic.tasks.core.wire.AttachmentDto
import app.mosaic.tasks.core.wire.AttachmentManifestDto
import app.mosaic.tasks.ui.tasks.AttachmentDownloads
import java.io.File
import java.security.MessageDigest
import java.util.UUID
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withTimeout
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith

/**
 * “清除本地数据”与在途同步/下载的并发验收（M3-DATA 复核阻塞项 1、2、4）。
 *
 * 设计：清理与 [app.mosaic.tasks.core.sync.SyncRunner]、附件上传/下载共用同一把
 * [AccountCache.syncGate]；清理在锁内「删下载目录 → 清库」，引导放到锁外。
 * 因此在途同步/下载要么先跑完再被清理，要么在清理后才启动（读到空库）。
 *
 * 1. 清理时同步在途：清理须等同步在锁内写完再整体清空，最终无任务/游标/outbox。
 * 2. 清理时下载在途：清理须等下载在锁内发布后，再删目录+清库，最终无下载文件、无附件行。
 *
 * 不依赖联调服务器：会话为合成账号，回环地址不可达，引导以 AuthRequired/Offline 收场。
 */
@RunWith(AndroidJUnit4::class)
class LocalDataConcurrencyInstrumentedTest {
    private val context: Context = InstrumentationRegistry.getInstrumentation().targetContext
    private lateinit var container: AppContainer
    private val accounts = mutableListOf<SessionAccount>()

    @Before
    fun setUp() {
        container = AppContainer(context)
    }

    @After
    fun tearDown() {
        accounts.forEach { account ->
            val name = databaseName(account)
            listOf("", "-wal", "-shm").forEach { suffix ->
                runCatching { context.getDatabasePath(name + suffix).delete() }
            }
            AttachmentDownloads.accountDirectory(context, account).deleteRecursively()
        }
    }

    /** 清理时同步在途：清理要等同步在锁内写完，再整体清空，不留任务/游标/outbox。 */
    @Test
    fun clearWaitsForInFlightSyncAndLeavesNothingBehind() = runBlocking {
        val account = newAccount()
        val cache = container.cacheFor(account)

        val syncEntered = CountDownLatch(1)
        val releaseSync = CountDownLatch(1)
        // 用同一把锁与同一写库路径模拟“前台同步在途”：持锁后延迟写回一条任务再释放。
        val syncJob = launch(Dispatchers.IO) {
            cache.syncGate.withLock {
                syncEntered.countDown()
                releaseSync.await(5, TimeUnit.SECONDS)
                cache.writer.create("在途同步写回的任务", "同步途中")
            }
        }
        assertTrue("在途同步未进入临界区", syncEntered.await(5, TimeUnit.SECONDS))

        // 清理此刻启动：若未持同一把锁，它会先清空库，随后同步写回的任务就会残留。
        val clearJob = async(Dispatchers.IO) { container.clearLocalData(account) }
        // 给清理一个启动窗口：持锁的同步仍被 releaseSync 挡住，清理应停在锁外等待。
        delay(200)

        releaseSync.countDown()
        syncJob.join()
        val result = withTimeout(15_000) { clearJob.await() }

        // 清理在同步写完并释放锁之后执行，同步写回的任务必被清掉。
        assertEquals(0, cache.repository.countVisible())
        assertEquals(0, cache.outbox.count())
        assertNull(withTimeout(2_000) { cache.repository.observeSyncState().first() })
        assertTrue(result.failedPaths.isEmpty())
    }

    /** 清理时下载在途：清理要等下载在锁内发布后，再删目录+清库，最终无下载文件、无附件行。 */
    @Test
    fun clearDiscardsInFlightDownloadAndLeavesNoFile() = runBlocking {
        val account = newAccount()
        val cache = container.cacheFor(account)
        val payload = "downloaded-attachment".toByteArray()
        val attachmentId = UUID.randomUUID().toString()
        val taskKey = requireNotNull(cache.writer.create("附件任务", ""))
        cache.database.attachmentDao().upsertAll(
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

        val downloadEntered = CountDownLatch(1)
        val releaseDownload = CountDownLatch(1)
        // 与真实服务共享同一账号库、写者与 syncGate，只把传输换成可在中途卡住的夹具。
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
                downloadEntered.countDown()
                releaseDownload.await(5, TimeUnit.SECONDS)
                destination.writeBytes(payload)
            }
        }
        val service = AttachmentService(
            context = context,
            database = cache.database,
            writer = cache.writer,
            transport = transport,
            account = account,
            gate = cache.syncGate,
        )

        // 下载先进入传输并持锁卡住；清理随后启动，应被同一把锁挡在门外。
        val downloadJob = async(Dispatchers.IO) { service.download(attachmentId, "note.txt") }
        assertTrue("在途下载未进入传输", downloadEntered.await(5, TimeUnit.SECONDS))
        val clearJob = async(Dispatchers.IO) { container.clearLocalData(account) }
        delay(200)

        releaseDownload.countDown()
        withTimeout(10_000) { downloadJob.await() }
        withTimeout(15_000) { clearJob.await() }

        // 清理在下载发布并释放锁之后执行：附件行被清空，下载目录连同刚发布的文件一并删除。
        assertNull("附件投影应被清空", cache.database.attachmentDao().findById(attachmentId))
        assertNoDownloadFiles(account)
    }

    private fun assertNoDownloadFiles(account: SessionAccount) {
        val dir = AttachmentDownloads.accountDirectory(context, account)
        if (!dir.exists()) return
        val children = dir.listFiles()
        assertTrue(
            "清理后下载目录不应残留文件，实际：${children?.map { it.name }}",
            children == null || children.isEmpty(),
        )
    }

    private fun newAccount(): SessionAccount =
        SessionAccount("http://127.0.0.1:3/", UUID.randomUUID().toString()).also { accounts += it }

    private fun databaseName(account: SessionAccount): String {
        val digest = MessageDigest.getInstance("SHA-256")
            .digest("${account.serverUrl}\u0000${account.userId}".toByteArray(Charsets.UTF_8))
        return "mosaic-tasks-${digest.joinToString("") { "%02x".format(it) }}.db"
    }
}
