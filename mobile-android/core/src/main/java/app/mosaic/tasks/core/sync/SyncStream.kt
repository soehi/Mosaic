package app.mosaic.tasks.core.sync

import app.mosaic.tasks.core.auth.SessionAccount
import app.mosaic.tasks.core.wire.SyncCapabilitiesDto
import app.mosaic.tasks.core.wire.WireJson
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.channels.ClosedReceiveChannelException
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import java.io.IOException
import java.util.concurrent.TimeUnit
import kotlin.math.min
import kotlin.random.Random

/**
 * 原生 Android 的实时同步订阅（契约 `sync.stream`，服务端实现见 N5）。
 *
 * 职责边界：只把服务端的变更通知翻译成「跑一次既有常规同步」的请求，
 * 不新增任何 HTTP 同步端点，也不改变 v2 协议字段；通知本身不含任务内容。
 *
 * WebSocket 客户端选型：本机 Gradle 离线缓存里有 `io.ktor:ktor-client-core/okhttp` 与
 * `io.ktor:ktor-websockets`，但没有 `ktor-client-websockets`，因此不新增该依赖；改用
 * `com.squareup.okhttp3:okhttp 5.2.1`（已在缓存中）直接建 WebSocket，并在
 * `core/build.gradle.kts` 显式 `implementation(libs.okhttp)`，不依赖 ktor 引擎的传递依赖。
 * 不手写 RFC 6455。
 */

/** `sync.stream` 契约里的固定字面量。 */
object SyncStreamContract {
    const val PATH = "/v1/sync/stream"
    const val FEATURE = "stream"
    const val PROTOCOL_VERSION = 1

    const val CLOSE_NORMAL = 1000
    const val CLOSE_IDLE_TIMEOUT = 1001
    const val CLOSE_TOKEN_INVALID = 4001
    const val CLOSE_PROTOCOL_UNSUPPORTED = 4002

    /** change 帧的防抖窗口：窗口内的多条通知合并成一次同步。 */
    const val DEBOUNCE_MILLIS = 500L

    /** 前台且流未连通时的轻量状态轮询间隔（N26）。 */
    const val POLL_STATE_MILLIS = 30_000L
}

/** 客户端发出的唯一帧，字段与契约逐字一致。 */
const val SYNC_STREAM_PONG_FRAME = "{\"type\":\"pong\"}"

/** 一条已建立的连接；实现把调用转发到底层 WebSocket。 */
interface SyncStreamSocket {
    fun send(text: String): Boolean

    fun close(code: Int, reason: String)
}

/** 连接事件；实现必须保证回调可来自任意线程且不阻塞。 */
interface SyncStreamListener {
    fun onOpen()

    fun onText(text: String)

    fun onClosed(code: Int, reason: String?)

    fun onFailure(error: Throwable)
}

/** 建连端口，隔离具体 WebSocket 库，便于在仪器测试里注入替身。 */
interface SyncStreamTransport {
    fun connect(url: String, token: String, listener: SyncStreamListener): SyncStreamSocket
}

/** 服务端 → 客户端的四种文本帧；字段名与契约逐字一致。 */
sealed interface SyncStreamFrame {
    data class Hello(
        val protocol: Int,
        val epoch: String,
        val cursor: Long,
        val features: List<String>,
        val serverVersion: String,
    ) : SyncStreamFrame

    data class Change(
        val epoch: String,
        val cursor: Long,
        val keys: List<String>,
        val originDeviceId: String,
        val at: String,
    ) : SyncStreamFrame

    data class Ping(val at: String) : SyncStreamFrame

    data class Error(val code: String) : SyncStreamFrame
}

@Serializable
private data class HelloFrameDto(
    val type: String = "",
    val protocol: Int = 0,
    val epoch: String = "",
    val cursor: Long = 0,
    val features: List<String> = emptyList(),
    val serverVersion: String = "",
)

@Serializable
private data class ChangeFrameDto(
    val type: String = "",
    val epoch: String = "",
    val cursor: Long = 0,
    val keys: List<String> = emptyList(),
    val originDeviceId: String = "",
    val at: String = "",
)

@Serializable
private data class PingFrameDto(
    val type: String = "",
    val at: String = "",
)

@Serializable
private data class ErrorFrameDto(
    val type: String = "",
    val code: String = "",
)

/** 帧解析：未知 `type`、缺字段或非 JSON 文本一律返回 null，连接保持不动。 */
object SyncStreamFrames {
    fun parse(text: String): SyncStreamFrame? {
        val element = runCatching { WireJson.json.parseToJsonElement(text) }.getOrNull() ?: return null
        val type = runCatching { element.jsonObject["type"]?.jsonPrimitive?.content }.getOrNull() ?: return null
        return when (type) {
            "hello" -> runCatching { WireJson.json.decodeFromJsonElement<HelloFrameDto>(element) }.getOrNull()
                ?.let { SyncStreamFrame.Hello(it.protocol, it.epoch, it.cursor, it.features, it.serverVersion) }

            "change" -> runCatching { WireJson.json.decodeFromJsonElement<ChangeFrameDto>(element) }.getOrNull()
                ?.let { SyncStreamFrame.Change(it.epoch, it.cursor, it.keys, it.originDeviceId, it.at) }

            "ping" -> runCatching { WireJson.json.decodeFromJsonElement<PingFrameDto>(element) }.getOrNull()
                ?.let { SyncStreamFrame.Ping(it.at) }

            "error" -> runCatching { WireJson.json.decodeFromJsonElement<ErrorFrameDto>(element) }.getOrNull()
                ?.let { SyncStreamFrame.Error(it.code) }

            else -> null
        }
    }
}

/**
 * 断线重连退避：1、2、4、8、16、30 秒，±20% 抖动。
 * [attempt] 从 0 开始计数；[randomValue] 取 [0,1]，0.5 为不抖动。
 */
object SyncStreamBackoff {
    const val BASE_MILLIS = 1_000L
    const val MAX_MILLIS = 30_000L
    const val JITTER = 0.2

    fun delayMillis(attempt: Int, randomValue: Double): Long {
        val shift = attempt.coerceIn(0, 5)
        val base = min(BASE_MILLIS shl shift, MAX_MILLIS)
        val factor = (1.0 - JITTER) + randomValue.coerceIn(0.0, 1.0) * (2.0 * JITTER)
        return (base * factor).toLong()
    }
}

/** `https://host/prefix/` → `wss://host/prefix/v1/sync/stream`，`http` 对应 `ws`。 */
fun syncStreamUrl(serverUrl: String): String {
    val base = serverUrl.trim().trimEnd('/')
    val wsBase = when {
        base.startsWith("https://") -> "wss://" + base.removePrefix("https://")
        base.startsWith("http://") -> "ws://" + base.removePrefix("http://")
        else -> base
    }
    return wsBase + SyncStreamContract.PATH
}

/**
 * 把「触发一次常规同步」的请求合并成串行执行：
 * - 普通请求（change）先等 [debounceMillis]，窗口内的多条通知合并成一次；
 * - 立即请求（hello、断线重连成功）不等待防抖；
 * - 同步进行期间到达的请求只标记脏，同步结束后补跑一次。
 *
 * 本身只串行自己的触发；与手动/定时同步的互斥由调用方传入的 [sync]（SyncRunner 的锁）保证。
 */
internal class SyncStreamSyncScheduler(
    private val scope: CoroutineScope,
    private val debounceMillis: Long,
    private val delayFn: suspend (Long) -> Unit,
    private val sync: suspend () -> Unit,
) {
    private val signal = Channel<Unit>(Channel.CONFLATED)
    private val lock = Any()
    private var generation = 0L
    private var pendingImmediate = false
    private var job: Job? = null

    fun start() {
        job = scope.launch { loop() }
    }

    fun stop() {
        job?.cancel()
        signal.close()
    }

    /** [immediate] 为 true 时跳过防抖（hello / 重连成功）。 */
    fun request(immediate: Boolean) {
        synchronized(lock) {
            generation++
            if (immediate) pendingImmediate = true
            signal.trySend(Unit)
        }
    }

    private fun takeImmediate(): Boolean = synchronized(lock) {
        pendingImmediate.also { pendingImmediate = false }
    }

    private suspend fun loop() {
        try {
            while (true) {
                signal.receive()
                var immediate = takeImmediate()
                if (!immediate) {
                    delayFn(debounceMillis)
                    // 防抖期间收到立即触发：本次就按立即处理，不再多跑一次。
                    immediate = takeImmediate() || immediate
                }
                val startedAt = synchronized(lock) { generation }
                try {
                    sync()
                } catch (e: CancellationException) {
                    throw e
                } catch (_: Throwable) {
                    // 同步失败由 SyncOutcome 记录；流不得因此中断。
                }
                synchronized(lock) {
                    // 同步运行期间没有新请求时，窗口内已合并进本次运行的信号可以丢弃；
                    // 有新请求时保留缓冲信号，顶部 receive 会立即补跑一次。
                    if (generation == startedAt) {
                        signal.tryReceive()
                    }
                }
                // 循环回到顶部的 receive：有补跑信号就消费，没有就阻塞等待下一次触发。
            }
        } catch (e: CancellationException) {
            throw e
        } catch (_: ClosedReceiveChannelException) {
            // stop() 正常结束
        }
    }
}

/**
 * 一个账号的长连接订阅。
 *
 * 连接条件：`capabilities.features` 含 "stream" 且令牌可用。会话是否存在由调用方保证
 * （AppContainer 在会话状态机变为非 Active 时取消 [run]）。
 *
 * 任何 stream 异常都只影响本连接：不会抛给调用方，也不会影响定时/手动同步。
 */
class SyncStreamController(
    private val scope: CoroutineScope,
    val account: SessionAccount,
    private val serverUrl: String,
    private val deviceId: String,
    private val transport: SyncStreamTransport,
    /** [forceRefresh] 为 true 表示收到关闭码 4001，需要先刷新访问令牌。 */
    private val tokenProvider: suspend (forceRefresh: Boolean) -> String?,
    private val capabilitiesProvider: suspend () -> SyncCapabilitiesDto?,
    private val localStateProvider: suspend () -> LocalSyncState?,
    private val sync: suspend () -> Unit,
    private val debounceMillis: Long = SyncStreamContract.DEBOUNCE_MILLIS,
    private val delayFn: suspend (Long) -> Unit = { delay(it) },
    private val random: () -> Double = { Random.nextDouble() },
    /** 服务端轻量状态；契约 N26：前台且流未连通时用它判定是否补一次完整同步。 */
    private val stateProvider: suspend () -> SyncServerState? = { null },
    /** 是否处于前台。后台由 [PeriodicSyncWorker] 负责，不在后台起轮询。 */
    private val isForeground: () -> Boolean = { true },
    /** 仅自动模式轮询；仅手动模式时调用方会取消本协程。 */
    private val pollingEnabled: () -> Boolean = { true },
    private val pollIntervalMillis: Long = SyncStreamContract.POLL_STATE_MILLIS,
    private val pollDelayFn: suspend (Long) -> Unit = { delay(it) },
) {
    @Volatile
    private var everConnected = false

    /** 流是否已建立（hello 之前、断线退避等待中均为 false，此时才轮询状态）。 */
    @Volatile
    private var connected = false

    /**
     * 保持连接直到协程被取消、协议不被支持或服务端不再声明 stream。
     * 退出前关闭连接并停止同步调度。
     */
    suspend fun run() {
        val scheduler = SyncStreamSyncScheduler(scope, debounceMillis, delayFn, sync)
        try {
            scheduler.start()
            coroutineScope {
                val poll = launch { pollLoop(scheduler) }
                try {
                    connectionLoop(scheduler)
                } finally {
                    // 登出、切换账号、手动模式或连接停机：连同轮询协程一起取消。
                    poll.cancel()
                }
            }
        } catch (e: CancellationException) {
            throw e
        } catch (_: Throwable) {
            // 流只是加速通道：异常到此为止，定时与手动同步不受影响。
        } finally {
            scheduler.stop()
        }
    }

    /**
     * 前台且流未连通（连接中/退避等待）时每 30 秒读一次服务端轻量状态；
     * epoch 变化或 cursor 前进才补一次完整同步（先推 outbox 再拉取），状态未变化不触发。
     * 状态探测失败按现有退避语义静默跳过本窗口，不弹错误也不中断协程。
     */
    private suspend fun pollLoop(scheduler: SyncStreamSyncScheduler) {
        while (currentCoroutineContext().isActive) {
            pollDelayFn(pollIntervalMillis)
            if (!isForeground() || !pollingEnabled() || connected) continue
            if (pollStateAdvances()) scheduler.request(immediate = true)
        }
    }

    /** 轮询状态判定：探测失败不触发同步，等下一窗口。 */
    private suspend fun pollStateAdvances(): Boolean {
        val remote = try {
            stateProvider()
        } catch (e: CancellationException) {
            throw e
        } catch (_: Throwable) {
            null
        } ?: return false
        return stateAdvances(remote)
    }

    /**
     * 建连/重连时的状态判定：hello 与重连成功后立即比对服务端状态。
     * 状态取不到时退回“补一次完整同步”，保证断线期间漏掉的通知仍被覆盖。
     */
    private suspend fun stateIsBehind(): Boolean {
        val remote = try {
            stateProvider()
        } catch (e: CancellationException) {
            throw e
        } catch (_: Throwable) {
            null
        } ?: return true
        return stateAdvances(remote)
    }

    /** epoch 不同或服务端 cursor 大于本地游标即为落后；本地无同步状态同样视为落后。 */
    private suspend fun stateAdvances(remote: SyncServerState): Boolean {
        val local = try {
            localStateProvider()
        } catch (e: CancellationException) {
            throw e
        } catch (_: Throwable) {
            null
        } ?: return true
        if (!local.bootstrapped) return true
        if (local.epoch != remote.epoch) return true
        val localCursor = local.cursor?.toLongOrNull() ?: return true
        return remote.cursor > localCursor
    }

    private suspend fun connectionLoop(scheduler: SyncStreamSyncScheduler) {
        var attempt = 0
        // 4001 只允许“刷新 + 重连”一次；令牌仍有效却被服务端判无效时，第二次 4001 直接停止。
        var tokenRefreshRetried = false
        while (currentCoroutineContext().isActive) {
            val enabled = streamEnabled()
            if (enabled == false) return
            if (enabled == null) {
                backoff(attempt)
                attempt = nextAttempt(attempt)
                continue
            }

            val token = try {
                tokenProvider(false)
            } catch (e: CancellationException) {
                throw e
            } catch (_: Throwable) {
                // 取令牌失败按“暂时不可用”处理，交给退避重试；会话失效由调用方取消本协程。
                null
            }
            if (token.isNullOrBlank()) {
                backoff(attempt)
                attempt = nextAttempt(attempt)
                continue
            }

            val result = openAndPump(syncStreamUrl(serverUrl), token, scheduler)
            when (result) {
                is CloseResult.Unsupported -> return
                is CloseResult.Closed -> {
                    if (result.code == SyncStreamContract.CLOSE_PROTOCOL_UNSUPPORTED) return
                    if (result.code == SyncStreamContract.CLOSE_TOKEN_INVALID) {
                        // 第二次连续 4001：刷新令牌后重连仍然被拒，说明不是可刷新的过期，
                        // 停止实时订阅，只保留原有定时同步，避免 1 秒级重连死循环。
                        if (tokenRefreshRetried) return
                        tokenRefreshRetried = true
                        // 折中说明：SessionManager 没有公开“强制刷新”入口，这里借 `withApi` 内
                        // 一次 `/auth/me` 得到的 401 触发其既有强制刷新逻辑；若访问令牌仍被服务端
                        // 视为有效，则不会真正刷新，下一次 4001 会走上面的停止分支。
                        // 刷新失败（会话过期）由 AppContainer 监听会话状态后取消本协程。
                        try {
                            tokenProvider(true)
                        } catch (e: CancellationException) {
                            throw e
                        } catch (_: Throwable) {
                            // 刷新失败仍然交给退避与下一轮会话状态机处理。
                        }
                    } else {
                        // 任何非 4001 的正常关闭/空闲超时都重置计数，下次 4001 可再刷新一次。
                        tokenRefreshRetried = false
                    }
                }

                is CloseResult.Failed -> Unit
            }
            // 连接成功过就重新从 1 秒起算；从未连上则继续指数增长。
            if (result.opened) attempt = 0
            backoff(attempt)
            attempt = nextAttempt(attempt)
        }
    }

    /** null 表示能力探测失败（离线等），按可重试处理；false 表示服务端未声明 stream。 */
    private suspend fun streamEnabled(): Boolean? {
        val capabilities = try {
            capabilitiesProvider()
        } catch (e: CancellationException) {
            throw e
        } catch (_: Throwable) {
            return null
        } ?: return null
        return capabilities.features.contains(SyncStreamContract.FEATURE)
    }

    private suspend fun backoff(attempt: Int) {
        delayFn(SyncStreamBackoff.delayMillis(attempt, random()))
    }

    private fun nextAttempt(attempt: Int): Int = (attempt + 1).coerceAtMost(5)

    private sealed interface CloseResult {
        val opened: Boolean

        data class Closed(val code: Int, val reason: String?, override val opened: Boolean) : CloseResult

        data class Failed(val error: Throwable, override val opened: Boolean) : CloseResult

        data object Unsupported : CloseResult {
            override val opened: Boolean = true
        }
    }

    private sealed interface StreamEvent {
        data object Opened : StreamEvent
        data class Text(val text: String) : StreamEvent
        data class Closed(val code: Int, val reason: String?) : StreamEvent
        data class Failed(val error: Throwable) : StreamEvent
    }

    private suspend fun openAndPump(
        url: String,
        token: String,
        scheduler: SyncStreamSyncScheduler,
    ): CloseResult {
        val events = Channel<StreamEvent>(Channel.UNLIMITED)
        var socket: SyncStreamSocket? = null
        var opened = false
        var closedByClient = false
        try {
            val listener = object : SyncStreamListener {
                override fun onOpen() {
                    events.trySend(StreamEvent.Opened)
                }

                override fun onText(text: String) {
                    events.trySend(StreamEvent.Text(text))
                }

                override fun onClosed(code: Int, reason: String?) {
                    events.trySend(StreamEvent.Closed(code, reason))
                }

                override fun onFailure(error: Throwable) {
                    events.trySend(StreamEvent.Failed(error))
                }
            }
            val active = try {
                transport.connect(url, token, listener)
            } catch (e: CancellationException) {
                throw e
            } catch (e: Throwable) {
                return CloseResult.Failed(e, opened = false)
            }
            socket = active
            while (true) {
                val event = events.receiveCatching().getOrNull()
                    ?: return CloseResult.Failed(IOException("stream closed"), opened)
                when (event) {
                    StreamEvent.Opened -> {
                        opened = true
                        connected = true
                        val reconnect = everConnected
                        everConnected = true
                        // 断线重连成功：立即按服务端状态判定补一次完整同步，覆盖断线期间漏掉的通知。
                        if (reconnect && stateIsBehind()) scheduler.request(immediate = true)
                    }

                    is StreamEvent.Text -> {
                        val unsupported = handleFrame(event.text, active, scheduler)
                        if (unsupported) {
                            closedByClient = true
                            active.close(SyncStreamContract.CLOSE_PROTOCOL_UNSUPPORTED, "protocol unsupported")
                            return CloseResult.Unsupported
                        }
                    }

                    is StreamEvent.Closed -> {
                        connected = false
                        return CloseResult.Closed(event.code, event.reason, opened)
                    }

                    is StreamEvent.Failed -> {
                        connected = false
                        return CloseResult.Failed(event.error, opened)
                    }
                }
            }
        } finally {
            connected = false
            events.close()
            // 协议不支持时已经用 4002 关闭过，不再补发正常关闭帧。
            if (!closedByClient) {
                runCatching { socket?.close(SyncStreamContract.CLOSE_NORMAL, "client closing") }
            }
        }
    }

    /** 返回 true 表示对端协议不受支持，应停止连接。 */
    private suspend fun handleFrame(
        text: String,
        socket: SyncStreamSocket,
        scheduler: SyncStreamSyncScheduler,
    ): Boolean = when (val frame = SyncStreamFrames.parse(text)) {
        is SyncStreamFrame.Hello -> {
            if (frame.protocol != SyncStreamContract.PROTOCOL_VERSION ||
                !frame.features.contains(SyncStreamContract.FEATURE)
            ) {
                true
            } else {
                // 连接建立：立即按服务端状态判定补一次完整同步；状态未变化不触发。
                if (stateIsBehind()) scheduler.request(immediate = true)
                false
            }
        }

        is SyncStreamFrame.Change -> {
            if (changeTriggersSync(frame)) scheduler.request(immediate = false)
            false
        }

        is SyncStreamFrame.Ping -> {
            socket.send(SYNC_STREAM_PONG_FRAME)
            false
        }

        is SyncStreamFrame.Error -> false
        null -> false
    }

    /**
     * 契约判定：originDeviceId 不是本机设备，且（epoch 与本地不同 或 cursor 大于本地游标）。
     * 本地没有同步状态时按 epoch 不同处理。
     */
    private suspend fun changeTriggersSync(change: SyncStreamFrame.Change): Boolean {
        if (change.originDeviceId == deviceId) return false
        val local = try {
            localStateProvider()
        } catch (e: CancellationException) {
            throw e
        } catch (_: Throwable) {
            null
        } ?: return true
        if (local.epoch != change.epoch) return true
        val localCursor = local.cursor?.toLongOrNull() ?: return true
        return change.cursor > localCursor
    }
}

/**
 * 基于 OkHttp 的 WebSocket 实现。
 *
 * 握手请求带 `Authorization: Bearer <访问令牌>`；长连接不设读超时（服务端每 25 秒 ping）。
 */
class OkHttpSyncStreamTransport(
    private val client: OkHttpClient = defaultClient(),
) : SyncStreamTransport {

    override fun connect(url: String, token: String, listener: SyncStreamListener): SyncStreamSocket {
        val request = Request.Builder()
            .url(url)
            .header("Authorization", "Bearer $token")
            .build()
        var notified = false
        val webSocket = client.newWebSocket(
            request,
            object : WebSocketListener() {
                override fun onOpen(webSocket: WebSocket, response: Response) {
                    listener.onOpen()
                }

                override fun onMessage(webSocket: WebSocket, text: String) {
                    listener.onText(text)
                }

                override fun onClosing(webSocket: WebSocket, code: Int, reason: String) {
                    // 服务端发起关闭：回发关闭帧完成握手，随后由 onClosed 上报关闭码。
                    webSocket.close(code, reason)
                }

                override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                    if (!notified) {
                        notified = true
                        listener.onClosed(code, reason)
                    }
                }

                override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                    if (!notified) {
                        notified = true
                        listener.onFailure(t)
                    }
                }
            },
        )
        return object : SyncStreamSocket {
            override fun send(text: String): Boolean = webSocket.send(text)

            override fun close(code: Int, reason: String) {
                webSocket.close(code, reason)
            }
        }
    }

    companion object {
        fun defaultClient(): OkHttpClient = OkHttpClient.Builder()
            .connectTimeout(15, TimeUnit.SECONDS)
            .readTimeout(0, TimeUnit.MILLISECONDS)
            .writeTimeout(15, TimeUnit.SECONDS)
            .retryOnConnectionFailure(true)
            .build()
    }
}
