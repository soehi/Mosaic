package app.mosaic.tasks

import androidx.test.ext.junit.runners.AndroidJUnit4
import app.mosaic.tasks.core.auth.SessionAccount
import app.mosaic.tasks.core.sync.LocalSyncState
import app.mosaic.tasks.core.sync.OkHttpSyncStreamTransport
import app.mosaic.tasks.core.sync.SYNC_STREAM_PONG_FRAME
import app.mosaic.tasks.core.sync.SyncStreamBackoff
import app.mosaic.tasks.core.sync.SyncServerState
import app.mosaic.tasks.core.sync.SyncStreamController
import app.mosaic.tasks.core.sync.SyncStreamFrame
import app.mosaic.tasks.core.sync.SyncStreamFrames
import app.mosaic.tasks.core.sync.SyncStreamListener
import app.mosaic.tasks.core.sync.SyncStreamSocket
import app.mosaic.tasks.core.sync.SyncStreamTransport
import app.mosaic.tasks.core.sync.syncStreamUrl
import app.mosaic.tasks.core.wire.SyncCapabilitiesDto
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import okhttp3.OkHttpClient
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.InetAddress
import java.net.Proxy
import java.net.ServerSocket
import java.security.MessageDigest
import java.util.Base64
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong
import java.util.concurrent.atomic.AtomicReference
import kotlin.concurrent.thread

/**
 * 契约 `sync.stream` 的原生 Android 消费端验收。
 *
 * 用注入的传输替身驱动生产用的 [SyncStreamController]（建连条件、帧判定、防抖合并、
 * 退避重连、关闭码处理），另有一个用例用真实 OkHttp WebSocket 对本机最小 RFC 6455
 * 服务端完成握手、Bearer 鉴权与 pong 应答，验证生产传输实现。
 */
@RunWith(AndroidJUnit4::class)
class SyncStreamInstrumentedTest {

    private val account = SessionAccount(serverUrl = "https://server.example/", userId = "user-1")

    // ---------- 替身 ----------

    private class FakeTransport : SyncStreamTransport {
        val connects = AtomicInteger()
        val sent = CopyOnWriteArrayList<String>()
        val closeCodes = CopyOnWriteArrayList<Int>()

        @Volatile
        var listener: SyncStreamListener? = null

        @Volatile
        var lastUrl: String? = null

        @Volatile
        var lastToken: String? = null

        override fun connect(url: String, token: String, listener: SyncStreamListener): SyncStreamSocket {
            connects.incrementAndGet()
            this.listener = listener
            lastUrl = url
            lastToken = token
            return object : SyncStreamSocket {
                override fun send(text: String): Boolean {
                    sent.add(text)
                    return true
                }

                override fun close(code: Int, reason: String) {
                    closeCodes.add(code)
                }
            }
        }
    }

    private fun streamScope(): CoroutineScope = CoroutineScope(SupervisorJob() + Dispatchers.Default)

    private fun streamCapabilities(): SyncCapabilitiesDto =
        SyncCapabilitiesDto(protocol = 2, epoch = "epoch-1", features = listOf("stream"))

    private fun localState(epoch: String? = "epoch-1", cursor: String? = "10"): LocalSyncState = LocalSyncState(
        serverUrl = account.serverUrl,
        epoch = epoch,
        cursor = cursor,
        snapshotId = "snapshot-1",
        bootstrapped = true,
        lastSyncedAtEpochMs = null,
        lastErrorCode = null,
    )

    private fun controller(
        scope: CoroutineScope,
        transport: SyncStreamTransport,
        capabilities: SyncCapabilitiesDto? = streamCapabilities(),
        token: suspend (Boolean) -> String? = { "access-token" },
        local: LocalSyncState? = localState(),
        deviceId: String = "device-local",
        debounceMillis: Long = 50L,
        delayFn: suspend (Long) -> Unit = { delay(it) },
        random: () -> Double = { 0.5 },
        state: suspend () -> SyncServerState? = { null },
        isForeground: () -> Boolean = { true },
        pollingEnabled: () -> Boolean = { true },
        pollIntervalMillis: Long = 30_000L,
        pollDelayFn: suspend (Long) -> Unit = { delay(it) },
        onSync: suspend () -> Unit = {},
    ): SyncStreamController = SyncStreamController(
        scope = scope,
        account = account,
        serverUrl = account.serverUrl,
        deviceId = deviceId,
        transport = transport,
        tokenProvider = token,
        capabilitiesProvider = { capabilities },
        localStateProvider = { local },
        sync = { onSync() },
        debounceMillis = debounceMillis,
        delayFn = delayFn,
        random = random,
        stateProvider = state,
        isForeground = isForeground,
        pollingEnabled = pollingEnabled,
        pollIntervalMillis = pollIntervalMillis,
        pollDelayFn = pollDelayFn,
    )

    private fun awaitUntil(timeoutMillis: Long = 5_000, condition: () -> Boolean) {
        val deadline = System.currentTimeMillis() + timeoutMillis
        while (System.currentTimeMillis() < deadline) {
            if (condition()) return
            Thread.sleep(10)
        }
        throw AssertionError("条件在 ${timeoutMillis}ms 内未满足")
    }

    private fun hello(epoch: String = "epoch-1", cursor: Long = 10): String =
        """{"type":"hello","protocol":1,"epoch":"$epoch","cursor":$cursor,"features":["stream"],"serverVersion":"test"}"""

    private fun change(epoch: String = "epoch-1", cursor: Long = 11, origin: String = "device-other"): String =
        """{"type":"change","epoch":"$epoch","cursor":$cursor,"keys":["task-1"],"originDeviceId":"$origin","at":"2026-12-05T00:00:00Z"}"""

    // ---------- 帧与常量 ----------

    @Test
    fun framesMatchContractFields() {
        val parsedHello = SyncStreamFrames.parse(hello())
        assertTrue(parsedHello is SyncStreamFrame.Hello)
        parsedHello as SyncStreamFrame.Hello
        assertEquals(1, parsedHello.protocol)
        assertEquals("epoch-1", parsedHello.epoch)
        assertEquals(10L, parsedHello.cursor)
        assertEquals(listOf("stream"), parsedHello.features)
        assertEquals("test", parsedHello.serverVersion)

        val parsedChange = SyncStreamFrames.parse(change(cursor = 42))
        assertTrue(parsedChange is SyncStreamFrame.Change)
        parsedChange as SyncStreamFrame.Change
        assertEquals("epoch-1", parsedChange.epoch)
        assertEquals(42L, parsedChange.cursor)
        assertEquals(listOf("task-1"), parsedChange.keys)
        assertEquals("device-other", parsedChange.originDeviceId)
        assertEquals("2026-12-05T00:00:00Z", parsedChange.at)

        assertTrue(SyncStreamFrames.parse("""{"type":"ping","at":"2026-12-05T00:00:00Z"}""") is SyncStreamFrame.Ping)
        val error = SyncStreamFrames.parse("""{"type":"error","code":"sync.stream_unknown_message"}""")
        assertTrue(error is SyncStreamFrame.Error)
        assertEquals("sync.stream_unknown_message", (error as SyncStreamFrame.Error).code)

        // 未知帧与坏文本都不应让连接崩掉。
        assertNull(SyncStreamFrames.parse("""{"type":"future"}"""))
        assertNull(SyncStreamFrames.parse("not-json"))
        assertEquals("""{"type":"pong"}""", SYNC_STREAM_PONG_FRAME)
        assertEquals("wss://server.example/v1/sync/stream", syncStreamUrl("https://server.example/"))
        assertEquals("ws://127.0.0.1:5080/v1/sync/stream", syncStreamUrl("http://127.0.0.1:5080/"))
    }

    // ---------- change 触发同步 ----------

    @Test
    fun changeTriggersDebouncedSyncAndMergesWindow() = runBlocking {
        val scope = streamScope()
        val transport = FakeTransport()
        val syncs = AtomicInteger()
        val controller = controller(scope, transport, onSync = { syncs.incrementAndGet() })
        val job = scope.launch { controller.run() }

        awaitUntil { transport.listener != null }
        assertEquals("wss://server.example/v1/sync/stream", transport.lastUrl)
        assertEquals("access-token", transport.lastToken)

        transport.listener!!.onOpen()
        transport.listener!!.onText(hello())
        awaitUntil { syncs.get() == 1 }

        // 防抖窗口内三条通知只触发一次同步。
        transport.listener!!.onText(change(cursor = 11))
        transport.listener!!.onText(change(cursor = 12))
        transport.listener!!.onText(change(cursor = 13))
        awaitUntil { syncs.get() == 2 }
        Thread.sleep(300)
        assertEquals("窗口内通知应合并成一次", 2, syncs.get())

        // 窗口外的新通知再触发一次。
        transport.listener!!.onText(change(cursor = 14))
        awaitUntil { syncs.get() == 3 }
        job.cancelAndJoin()
    }

    @Test
    fun changeDuringRunningSyncIsMarkedDirtyAndRerunOnce() = runBlocking {
        val scope = streamScope()
        val transport = FakeTransport()
        val syncs = AtomicInteger()
        val gates = CopyOnWriteArrayList<CompletableDeferred<Unit>>()
        val controller = controller(
            scope,
            transport,
            debounceMillis = 20L,
            onSync = {
                val gate = CompletableDeferred<Unit>()
                gates.add(gate)
                syncs.incrementAndGet()
                // 模拟一次耗时同步，期间到达的通知只能标记脏。
                gate.await()
            },
        )
        val job = scope.launch { controller.run() }

        awaitUntil { transport.listener != null }
        transport.listener!!.onOpen()
        transport.listener!!.onText(hello())
        awaitUntil { syncs.get() == 1 }
        // 放行 hello 触发的首次同步，下一次 change 才能进入「同步进行中」场景。
        gates[0].complete(Unit)

        transport.listener!!.onText(change(cursor = 11))
        awaitUntil { syncs.get() == 2 }
        // 同步进行中再来两条：只能标记脏，结束后补跑一次。
        transport.listener!!.onText(change(cursor = 12))
        transport.listener!!.onText(change(cursor = 13))
        Thread.sleep(150)
        assertEquals("同步进行中不应并发再起同步", 2, syncs.get())

        gates[1].complete(Unit)
        awaitUntil { syncs.get() == 3 }
        Thread.sleep(200)
        assertEquals("结束后只补跑一次", 3, syncs.get())
        gates[2].complete(Unit)
        job.cancelAndJoin()
    }

    @Test
    fun ownOriginAndStaleCursorDoNotTrigger() = runBlocking {
        val scope = streamScope()
        val transport = FakeTransport()
        val syncs = AtomicInteger()
        val controller = controller(scope, transport, onSync = { syncs.incrementAndGet() })
        val job = scope.launch { controller.run() }

        awaitUntil { transport.listener != null }
        transport.listener!!.onOpen()
        transport.listener!!.onText(hello())
        awaitUntil { syncs.get() == 1 }

        // 本机来源：即使游标更新也不触发。
        transport.listener!!.onText(change(cursor = 11, origin = "device-local"))
        // 游标不大于本地游标（10）：不触发。
        transport.listener!!.onText(change(cursor = 10))
        transport.listener!!.onText(change(cursor = 9))
        Thread.sleep(300)
        assertEquals(1, syncs.get())

        // epoch 与本地不同：触发。
        transport.listener!!.onText(change(epoch = "epoch-2", cursor = 1))
        awaitUntil { syncs.get() == 2 }
        job.cancelAndJoin()
    }

    @Test
    fun pingIsAnsweredAndErrorFrameKeepsConnection() = runBlocking {
        val scope = streamScope()
        val transport = FakeTransport()
        val controller = controller(scope, transport)
        val job = scope.launch { controller.run() }

        awaitUntil { transport.listener != null }
        transport.listener!!.onOpen()
        transport.listener!!.onText("""{"type":"ping","at":"2026-12-05T00:00:00Z"}""")
        awaitUntil { transport.sent.contains(SYNC_STREAM_PONG_FRAME) }

        transport.listener!!.onText("""{"type":"error","code":"sync.stream_unknown_message"}""")
        transport.listener!!.onText("""{"type":"future"}""")
        transport.listener!!.onText("not-json")
        Thread.sleep(200)
        assertEquals("error/未知帧不关闭连接", 1, transport.connects.get())
        assertTrue(transport.closeCodes.isEmpty())
        job.cancelAndJoin()
    }

    @Test
    fun helloWithUnsupportedProtocolStopsAndClosesWith4002() = runBlocking {
        val scope = streamScope()
        val transport = FakeTransport()
        val controller = controller(scope, transport)
        val job = scope.launch { controller.run() }

        awaitUntil { transport.listener != null }
        transport.listener!!.onOpen()
        transport.listener!!.onText(
            """{"type":"hello","protocol":2,"epoch":"epoch-1","cursor":10,"features":["stream"],"serverVersion":"test"}""",
        )
        job.join()
        assertEquals(1, transport.connects.get())
        assertEquals(listOf(4002), transport.closeCodes.toList())
    }

    // ---------- 建连条件 ----------

    @Test
    fun doesNotConnectWithoutStreamFeature() = runBlocking {
        val scope = streamScope()
        val transport = FakeTransport()
        val controller = controller(
            scope,
            transport,
            capabilities = SyncCapabilitiesDto(protocol = 2, epoch = "epoch-1", features = listOf("snapshot")),
        )
        val job = scope.launch { controller.run() }
        job.join()
        assertEquals("服务端未声明 stream 时不连接", 0, transport.connects.get())
    }

    @Test
    fun doesNotConnectWithoutToken() = runBlocking {
        val scope = streamScope()
        val transport = FakeTransport()
        val delays = CopyOnWriteArrayList<Long>()
        val jobRef = AtomicReference<Job?>()
        val controller = controller(
            scope,
            transport,
            token = { null },
            delayFn = { value ->
                delays.add(value)
                if (delays.size >= 2) jobRef.get()?.cancel() else delay(1)
            },
        )
        val job = scope.launch { controller.run() }
        jobRef.set(job)
        job.join()
        assertEquals(0, transport.connects.get())
        assertEquals(2, delays.size)
    }

    // ---------- 重连退避与关闭码 ----------

    @Test
    fun backoffSequenceIsOneTwoFourUpToThirtySeconds() {
        assertEquals(listOf(1_000L, 2_000L, 4_000L, 8_000L, 16_000L, 30_000L, 30_000L), (0..6).map { attempt ->
            SyncStreamBackoff.delayMillis(attempt, 0.5)
        })
        // ±20% 抖动边界。
        assertEquals(800L, SyncStreamBackoff.delayMillis(0, 0.0))
        assertEquals(1_200L, SyncStreamBackoff.delayMillis(0, 1.0))
        assertEquals(24_000L, SyncStreamBackoff.delayMillis(5, 0.0))
        assertEquals(36_000L, SyncStreamBackoff.delayMillis(5, 1.0))
    }

    @Test
    fun reconnectUsesExponentialBackoffAfterFailures() = runBlocking {
        val scope = streamScope()
        val connects = AtomicInteger()
        val transport = object : SyncStreamTransport {
            override fun connect(url: String, token: String, listener: SyncStreamListener): SyncStreamSocket {
                connects.incrementAndGet()
                // 从未握手成功：不能重置退避。
                listener.onFailure(IOException("connect failed"))
                return object : SyncStreamSocket {
                    override fun send(text: String): Boolean = true
                    override fun close(code: Int, reason: String) = Unit
                }
            }
        }
        val delays = CopyOnWriteArrayList<Long>()
        val jobRef = AtomicReference<Job?>()
        val controller = controller(
            scope,
            transport,
            delayFn = { value ->
                delays.add(value)
                if (delays.size >= 6) jobRef.get()?.cancel() else delay(1)
            },
        )
        val job = scope.launch { controller.run() }
        jobRef.set(job)
        job.join()
        assertEquals(6, delays.size)
        assertEquals(6, connects.get())
        assertEquals(listOf(1_000L, 2_000L, 4_000L, 8_000L, 16_000L, 30_000L), delays.toList())
    }

    @Test
    fun reconnectSuccessTriggersImmediateFullSync() = runBlocking {
        val scope = streamScope()
        val transport = FakeTransport()
        val syncs = AtomicInteger()
        val controller = controller(scope, transport, delayFn = { }, onSync = { syncs.incrementAndGet() })
        val job = scope.launch { controller.run() }

        awaitUntil { transport.listener != null }
        transport.listener!!.onOpen()
        transport.listener!!.onText(hello())
        awaitUntil { syncs.get() == 1 }

        // 空闲超时断开后重连：连接成功即完整同步一次，不等 hello。
        transport.listener!!.onClosed(1001, "idle")
        awaitUntil { transport.connects.get() == 2 }
        transport.listener!!.onOpen()
        awaitUntil { syncs.get() == 2 }
        job.cancelAndJoin()
    }

    @Test
    fun tokenInvalidCloseRefreshesTokenThenReconnects() = runBlocking {
        val scope = streamScope()
        val transport = FakeTransport()
        val forces = CopyOnWriteArrayList<Boolean>()
        val controller = controller(
            scope,
            transport,
            token = { force ->
                forces.add(force)
                "token-${forces.size}"
            },
            delayFn = { },
        )
        val job = scope.launch { controller.run() }

        awaitUntil { transport.listener != null }
        transport.listener!!.onOpen()
        transport.listener!!.onClosed(4001, "token invalid")
        awaitUntil { transport.connects.get() == 2 }
        assertEquals(listOf(false, true, false), forces.toList())
        assertEquals("token-3", transport.lastToken)
        job.cancelAndJoin()
    }

    @Test
    fun repeatedTokenInvalidStopsAfterSingleRefreshRetry() = runBlocking {
        val scope = streamScope()
        val transport = FakeTransport()
        val forces = CopyOnWriteArrayList<Boolean>()
        val controller = controller(
            scope,
            transport,
            token = { force ->
                forces.add(force)
                "token-${forces.size}"
            },
            delayFn = { },
        )
        val job = scope.launch { controller.run() }

        awaitUntil { transport.listener != null }
        transport.listener!!.onOpen()
        transport.listener!!.onClosed(4001, "token invalid")
        awaitUntil { transport.connects.get() == 2 }
        // 刷新后重连仍被 4001 拒绝：停止，不再进入第三次连接。
        transport.listener!!.onOpen()
        transport.listener!!.onClosed(4001, "token invalid")
        job.join()
        assertEquals("4001 只允许刷新并重连一次", 2, transport.connects.get())
        assertEquals(listOf(false, true, false), forces.toList())
    }

    @Test
    fun protocolUnsupportedCloseStopsConnecting() = runBlocking {
        val scope = streamScope()
        val transport = FakeTransport()
        val delays = CopyOnWriteArrayList<Long>()
        val controller = controller(scope, transport, delayFn = { delays.add(it) })
        val job = scope.launch { controller.run() }

        awaitUntil { transport.listener != null }
        transport.listener!!.onOpen()
        transport.listener!!.onClosed(4002, "protocol unsupported")
        job.join()
        assertEquals(1, transport.connects.get())
        assertTrue("4002 后不再退避重连", delays.isEmpty())
    }

    @Test
    fun streamFailureDoesNotEscapeController() = runBlocking {
        val scope = streamScope()
        val transport = object : SyncStreamTransport {
            override fun connect(url: String, token: String, listener: SyncStreamListener): SyncStreamSocket =
                throw IllegalStateException("boom")
        }
        val delays = CopyOnWriteArrayList<Long>()
        val jobRef = AtomicReference<Job?>()
        val controller = controller(
            scope,
            transport,
            delayFn = { value ->
                delays.add(value)
                if (delays.size >= 2) jobRef.get()?.cancel() else delay(1)
            },
        )
        val job = scope.launch { controller.run() }
        jobRef.set(job)
        job.join()
        assertEquals("建连异常只触发退避重试", 2, delays.size)
    }

    // ---------- N26：前台断流补同步 ----------

    private fun serverState(epoch: String = "epoch-1", cursor: Long = 10): SyncServerState =
        SyncServerState(protocol = 2, epoch = epoch, cursor = cursor, lastChangeAtUtc = null)

    @Test
    fun stateAdvanceWhileStreamDownTriggersSingleFullSync() = runBlocking {
        val scope = streamScope()
        val transport = FakeTransport()
        val syncs = AtomicInteger()
        val stateCalls = AtomicInteger()
        val remoteCursor = AtomicLong(11)
        val controller = controller(
            scope,
            transport,
            state = {
                stateCalls.incrementAndGet()
                serverState(cursor = remoteCursor.get())
            },
            pollIntervalMillis = 20L,
            pollDelayFn = { delay(it) },
            onSync = {
                syncs.incrementAndGet()
                // syncRunner.run() 会先推 outbox 再拉取；这里模拟完成后本地游标追平。
                remoteCursor.set(10)
            },
        )
        val job = scope.launch { controller.run() }

        // 流没有 hello（连接中/退避），前台轮询看到 cursor 11 > 本地 10：触发一次。
        awaitUntil { syncs.get() == 1 }
        val callsAtSync = stateCalls.get()
        // 再跑过多个轮询窗口：状态已追平，不应重复触发。
        awaitUntil { stateCalls.get() >= callsAtSync + 3 }
        assertEquals("状态前进只触发一次完整同步", 1, syncs.get())
        job.cancelAndJoin()
    }

    @Test
    fun stateUnchangedWhileStreamDownDoesNotTrigger() = runBlocking {
        val scope = streamScope()
        val transport = FakeTransport()
        val syncs = AtomicInteger()
        val stateCalls = AtomicInteger()
        val controller = controller(
            scope,
            transport,
            state = {
                stateCalls.incrementAndGet()
                serverState(cursor = 10)
            },
            pollIntervalMillis = 20L,
            pollDelayFn = { delay(it) },
            onSync = { syncs.incrementAndGet() },
        )
        val job = scope.launch { controller.run() }

        awaitUntil { stateCalls.get() >= 3 }
        assertEquals("epoch/cursor 未变化时轮询不触发同步", 0, syncs.get())
        job.cancelAndJoin()
    }

    @Test
    fun cancellingControllerStopsStatePolling() = runBlocking {
        val scope = streamScope()
        val transport = FakeTransport()
        val stateCalls = AtomicInteger()
        val controller = controller(
            scope,
            transport,
            state = {
                stateCalls.incrementAndGet()
                serverState(cursor = 10)
            },
            pollIntervalMillis = 20L,
            pollDelayFn = { delay(it) },
        )
        val job = scope.launch { controller.run() }

        awaitUntil { stateCalls.get() >= 2 }
        // 退出登录/切换账号/手动模式都会取消控制器协程。
        job.cancelAndJoin()
        val stoppedAt = stateCalls.get()
        Thread.sleep(120)
        assertEquals("取消协程后停止轮询", stoppedAt, stateCalls.get())
    }

    @Test
    fun helloSkipsSyncWhenServerStateMatchesLocal() = runBlocking {
        val scope = streamScope()
        val transport = FakeTransport()
        val syncs = AtomicInteger()
        val controller = controller(
            scope,
            transport,
            state = { serverState(cursor = 10) },
            onSync = { syncs.incrementAndGet() },
        )
        val job = scope.launch { controller.run() }

        awaitUntil { transport.listener != null }
        transport.listener!!.onOpen()
        transport.listener!!.onText(hello())
        // 状态未变化：连接建立不补同步。
        Thread.sleep(200)
        assertEquals(0, syncs.get())
        job.cancelAndJoin()
    }

    @Test
    fun helloTriggersSyncWhenServerStateAdvanced() = runBlocking {
        val scope = streamScope()
        val transport = FakeTransport()
        val syncs = AtomicInteger()
        val controller = controller(
            scope,
            transport,
            state = { serverState(cursor = 11) },
            onSync = { syncs.incrementAndGet() },
        )
        val job = scope.launch { controller.run() }

        awaitUntil { transport.listener != null }
        transport.listener!!.onOpen()
        transport.listener!!.onText(hello())
        awaitUntil { syncs.get() == 1 }
        job.cancelAndJoin()
    }

    // ---------- 真实 OkHttp 传输 ----------

    @Test
    fun okHttpTransportHandshakeCarriesBearerAndAnswersPing() = runBlocking {
        val scope = streamScope()
        // 绑定 IPv4 回环：客户端固定连 127.0.0.1，避免与 ::1 监听不匹配。
        val server = ServerSocket(0, 1, InetAddress.getByName("127.0.0.1")).apply { soTimeout = 10_000 }
        val requestHeaders = AtomicReference<String>()
        val clientFrames = CopyOnWriteArrayList<String>()
        val serverFailure = AtomicReference<Throwable?>()
        val serverThread = thread {
            try {
                server.accept().use { socket ->
                    socket.soTimeout = 10_000
                    val input = socket.getInputStream()
                    val output = socket.getOutputStream()
                    val headers = readHeaders(input)
                    requestHeaders.set(headers)
                    val key = headers.lineSequence()
                        .first { it.startsWith("Sec-WebSocket-Key:", ignoreCase = true) }
                        .substringAfter(":")
                        .trim()
                    val accept = Base64.getEncoder().encodeToString(
                        MessageDigest.getInstance("SHA-1")
                            .digest((key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").toByteArray(Charsets.US_ASCII)),
                    )
                    output.write(
                        (
                            "HTTP/1.1 101 Switching Protocols\r\n" +
                                "Upgrade: websocket\r\n" +
                                "Connection: Upgrade\r\n" +
                                "Sec-WebSocket-Accept: $accept\r\n\r\n"
                            ).toByteArray(Charsets.US_ASCII),
                    )
                    output.flush()
                    writeTextFrame(output, hello())
                    writeTextFrame(output, """{"type":"ping","at":"2026-12-05T00:00:00Z"}""")
                    // 生产控制器收到 ping 必须回 pong；这里由服务端读到它作为验收。
                    val pong = readFrame(input)
                    clientFrames.add(pong.content)
                    // 服务端主动正常关闭，让 OkHttp 走 onClosing/onClosed 而不是异常断开。
                    writeCloseFrame(output, 1000)
                    runCatching { readFrame(input) }
                }
            } catch (t: Throwable) {
                serverFailure.set(t)
            } finally {
                runCatching { server.close() }
            }
        }

        val syncs = AtomicInteger()
        val transport = OkHttpSyncStreamTransport(OkHttpClient.Builder().proxy(Proxy.NO_PROXY).build())
        val controller = SyncStreamController(
            scope = scope,
            account = account,
            serverUrl = "http://127.0.0.1:${server.localPort}/",
            deviceId = "device-local",
            transport = transport,
            tokenProvider = { "access-token-123" },
            capabilitiesProvider = { streamCapabilities() },
            localStateProvider = { localState() },
            sync = { syncs.incrementAndGet() },
            // 服务端关闭后重连要慢一点，避免测试收尾前打爆已关闭端口。
            delayFn = { delay(100) },
        )
        val job = scope.launch { controller.run() }

        serverThread.join(20_000)
        serverFailure.get()?.let {
            job.cancelAndJoin()
            throw AssertionError("服务端线程不应失败: $it", it)
        }
        val headers = requestHeaders.get()
        assertNotNull("客户端应完成 WebSocket 握手", headers)
        assertTrue("握手需带 Bearer 访问令牌: $headers", headers!!.contains("Authorization: Bearer access-token-123"))
        assertTrue("升级请求应带 Upgrade: websocket", headers.contains("Upgrade: websocket", ignoreCase = true))
        assertEquals("生产控制器应对 ping 回 pong", listOf(SYNC_STREAM_PONG_FRAME), clientFrames.toList())
        assertTrue("收到 hello 应立即完整同步一次", syncs.get() >= 1)
        job.cancelAndJoin()
    }

    // ---------- 最小 RFC 6455 服务端（仅本用例使用） ----------

    private fun readHeaders(input: InputStream): String {
        val builder = StringBuilder()
        while (!builder.endsWith("\r\n\r\n")) {
            val next = input.read()
            if (next < 0) throw IOException("握手请求被截断")
            builder.append(next.toChar())
        }
        return builder.toString()
    }

    private fun writeTextFrame(output: OutputStream, text: String) {
        writeFrame(output, opcode = 0x1, payload = text.toByteArray(Charsets.UTF_8))
    }

    private fun writeCloseFrame(output: OutputStream, code: Int) {
        writeFrame(
            output,
            opcode = 0x8,
            payload = byteArrayOf((code shr 8).toByte(), code.toByte()),
        )
    }

    private fun writeFrame(output: OutputStream, opcode: Int, payload: ByteArray) {
        output.write(0x80 or opcode)
        when {
            payload.size < 126 -> output.write(payload.size)
            payload.size <= 0xFFFF -> {
                output.write(126)
                output.write((payload.size shr 8) and 0xFF)
                output.write(payload.size and 0xFF)
            }

            else -> throw IOException("测试帧过长")
        }
        output.write(payload)
        output.flush()
    }

    private data class ClientFrame(val opcode: Int, val content: String)

    private fun readFrame(input: InputStream): ClientFrame {
        val first = input.read()
        val second = input.read()
        if (first < 0 || second < 0) throw IOException("客户端帧被截断")
        val opcode = first and 0x0F
        val masked = (second and 0x80) != 0
        var length = (second and 0x7F).toLong()
        if (length == 126L) {
            length = ((input.read() and 0xFF) shl 8 or (input.read() and 0xFF)).toLong()
        } else if (length == 127L) {
            var value = 0L
            repeat(8) { value = (value shl 8) or (input.read() and 0xFF).toLong() }
            length = value
        }
        val mask = ByteArray(4)
        if (masked) readFully(input, mask)
        val payload = ByteArray(length.toInt())
        readFully(input, payload)
        if (masked) {
            for (index in payload.indices) {
                payload[index] = (payload[index].toInt() xor mask[index % 4].toInt()).toByte()
            }
        }
        return ClientFrame(opcode, String(payload, Charsets.UTF_8))
    }

    private fun readFully(input: InputStream, target: ByteArray) {
        var offset = 0
        while (offset < target.size) {
            val read = input.read(target, offset, target.size - offset)
            if (read < 0) throw IOException("读取被截断")
            offset += read
        }
    }
}
