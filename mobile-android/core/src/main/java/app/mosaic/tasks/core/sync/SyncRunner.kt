package app.mosaic.tasks.core.sync

import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock

/**
 * 串行化同步触发：初始化同步与下拉刷新不会并发跑两次快照/拉取。
 *
 * [mutex] 允许与附件上传共享同一把锁，使“PUT 新 mirror”与“推送旧 payload”
 * 互斥，避免服务端在推送旧清单时把新 mirror 判为未知附件而触发 409。
 */
class SyncRunner(
    private val coordinator: SyncCoordinator,
    private val mutex: Mutex = Mutex(),
) {
    private val _running = MutableStateFlow(false)
    private val _lastOutcome = MutableStateFlow<SyncOutcome?>(null)

    val running: StateFlow<Boolean> = _running.asStateFlow()
    val lastOutcome: StateFlow<SyncOutcome?> = _lastOutcome.asStateFlow()

    suspend fun run(): SyncOutcome = mutex.withLock {
        _running.value = true
        try {
            val outcome = coordinator.sync()
            _lastOutcome.value = outcome
            outcome
        } finally {
            _running.value = false
        }
    }
}
