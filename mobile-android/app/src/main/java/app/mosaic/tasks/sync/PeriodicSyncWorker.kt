package app.mosaic.tasks.sync

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import androidx.work.Constraints
import androidx.work.CoroutineWorker
import androidx.work.Data
import androidx.work.ExistingPeriodicWorkPolicy
import androidx.work.NetworkType
import androidx.work.PeriodicWorkRequestBuilder
import androidx.work.WorkManager
import androidx.work.WorkerParameters
import androidx.work.workDataOf
import app.mosaic.tasks.MosaicApplication
import app.mosaic.tasks.core.auth.SessionAccount
import app.mosaic.tasks.core.auth.SessionState
import app.mosaic.tasks.prefs.SyncMode
import app.mosaic.tasks.prefs.SyncPreferences
import app.mosaic.tasks.prefs.UiPreferences
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.withTimeoutOrNull
import java.util.concurrent.TimeUnit

/** 周期同步的账号与约束快照；作为 WorkManager 输入随任务持久化。 */
data class PeriodicSyncTarget(
    val account: SessionAccount,
    val intervalMinutes: Int,
    val wifiOnly: Boolean,
)

/** 本次周期窗口的判定结果；非 RUN 表示跳过窗口并等待下一次。 */
enum class SyncWindowDecision {
    RUN,
    SKIP_MANUAL,
    SKIP_SIGNED_OUT,
    SKIP_ACCOUNT_CHANGED,
    SKIP_NO_NETWORK,
    SKIP_METERED_NETWORK,
}

data class NetworkSnapshot(val connected: Boolean, val unmetered: Boolean)

data class SyncWindowResult(val decision: SyncWindowDecision, val synced: Boolean)

/**
 * 周期同步策略。调度与执行共用同一份判定，保证：
 * - 仅自动模式且会话为当前账号时运行；
 * - 离线或“仅 Wi-Fi”开启却处于计费网络时跳过本窗口，不产生用户可见错误。
 */
object PeriodicSyncPolicy {
    fun target(state: SessionState, preferences: UiPreferences): PeriodicSyncTarget? {
        if (preferences.sync.mode != SyncMode.AUTOMATIC) return null
        val active = state as? SessionState.Active ?: return null
        return PeriodicSyncTarget(
            account = active.identity.account,
            intervalMinutes = SyncPreferences.normalizeInterval(preferences.sync.intervalMinutes),
            wifiOnly = preferences.sync.wifiOnly,
        )
    }

    fun decide(
        target: PeriodicSyncTarget,
        state: SessionState,
        preferences: UiPreferences,
        network: NetworkSnapshot,
    ): SyncWindowDecision {
        if (preferences.sync.mode != SyncMode.AUTOMATIC) return SyncWindowDecision.SKIP_MANUAL
        val active = state as? SessionState.Active
            ?: return SyncWindowDecision.SKIP_SIGNED_OUT
        if (active.identity.account != target.account) {
            return SyncWindowDecision.SKIP_ACCOUNT_CHANGED
        }
        if (!network.connected) return SyncWindowDecision.SKIP_NO_NETWORK
        if (target.wifiOnly && !network.unmetered) {
            return SyncWindowDecision.SKIP_METERED_NETWORK
        }
        return SyncWindowDecision.RUN
    }
}

/**
 * 周期窗口执行入口。前台操作仍走 [app.mosaic.tasks.core.sync.SyncRunner.run]；
 * 周期任务传入的 [sync] 也是同一账号缓存上的同一个 `SyncRunner`，由它的互斥锁串行。
 */
suspend fun executeSyncWindow(
    target: PeriodicSyncTarget,
    state: SessionState,
    preferences: UiPreferences,
    network: NetworkSnapshot,
    sync: suspend (SessionAccount) -> Unit,
): SyncWindowResult {
    val decision = PeriodicSyncPolicy.decide(target, state, preferences, network)
    if (decision != SyncWindowDecision.RUN) {
        return SyncWindowResult(decision = decision, synced = false)
    }
    sync(target.account)
    return SyncWindowResult(decision = SyncWindowDecision.RUN, synced = true)
}

/**
 * WorkManager 唯一周期任务。只负责后台唤醒：读取持久化的账号/周期/Wi-Fi 偏好，
 * 等待会话恢复完成后交给当前账号的集中同步入口；任何跳过或失败都返回 success，
 * 等下一个周期重试，不写错误提示。
 */
class PeriodicSyncWorker(
    appContext: Context,
    workerParams: WorkerParameters,
) : CoroutineWorker(appContext, workerParams) {

    override suspend fun doWork(): Result {
        val application = applicationContext as? MosaicApplication ?: return Result.success()
        val container = application.container
        val target = targetFrom(inputData) ?: return Result.success()
        // 进程可能正是被 WorkManager 拉起的：等 restore 把 Initializing 推进到已知状态。
        val state = withTimeoutOrNull(SESSION_START_TIMEOUT_MS) {
            container.session.state.first { it !is SessionState.Initializing }
        } ?: return Result.success()
        val preferences = container.preferences.state.value

        return try {
            executeSyncWindow(
                target = target,
                state = state,
                preferences = preferences,
                network = networkSnapshot(applicationContext),
                sync = { account -> container.cacheFor(account).syncRunner.run() },
            )
            Result.success()
        } catch (e: CancellationException) {
            throw e
        } catch (_: Throwable) {
            // 周期任务：本窗口失败不弹错，留待下一个周期。
            Result.success()
        }
    }

    companion object {
        const val UNIQUE_WORK_NAME = "mosaic.periodic-sync.v1"
        const val TAG = "mosaic-periodic-sync"

        private const val KEY_SERVER_URL = "serverUrl"
        private const val KEY_USER_ID = "userId"
        private const val KEY_INTERVAL_MINUTES = "intervalMinutes"
        private const val KEY_WIFI_ONLY = "wifiOnly"
        private const val SESSION_START_TIMEOUT_MS = 15_000L

        /**
         * 以唯一名称写入周期任务；[ExistingPeriodicWorkPolicy.UPDATE] 会取消旧实例并
         * 替换输入，账号切换后旧账号的任务不会继续发送请求。
         */
        fun schedule(context: Context, target: PeriodicSyncTarget) {
            val interval = SyncPreferences.normalizeInterval(target.intervalMinutes)
            val request = PeriodicWorkRequestBuilder<PeriodicSyncWorker>(
                interval.toLong(),
                TimeUnit.MINUTES,
            )
                .setConstraints(
                    Constraints.Builder()
                        .setRequiredNetworkType(NetworkType.CONNECTED)
                        .build(),
                )
                .setInputData(
                    workDataOf(
                        KEY_SERVER_URL to target.account.serverUrl,
                        KEY_USER_ID to target.account.userId,
                        KEY_INTERVAL_MINUTES to interval,
                        KEY_WIFI_ONLY to target.wifiOnly,
                    ),
                )
                .addTag(TAG)
                .addTag(accountTag(target.account))
                .build()
            WorkManager.getInstance(context).enqueueUniquePeriodicWork(
                UNIQUE_WORK_NAME,
                ExistingPeriodicWorkPolicy.UPDATE,
                request,
            )
        }

        fun cancel(context: Context) {
            WorkManager.getInstance(context).cancelUniqueWork(UNIQUE_WORK_NAME)
        }

        /** 标签只用于可观测的排障与验收；账号本身已作为输入数据持久化。 */
        fun accountTag(account: SessionAccount): String =
            "$TAG:${account.serverUrl}|${account.userId}"

        fun targetFrom(data: Data): PeriodicSyncTarget? {
            val serverUrl = data.getString(KEY_SERVER_URL)?.takeIf { it.isNotBlank() }
                ?: return null
            val userId = data.getString(KEY_USER_ID)?.takeIf { it.isNotBlank() }
                ?: return null
            return PeriodicSyncTarget(
                account = SessionAccount(serverUrl = serverUrl, userId = userId),
                intervalMinutes = SyncPreferences.normalizeInterval(
                    data.getInt(KEY_INTERVAL_MINUTES, SyncPreferences.DEFAULT_INTERVAL_MINUTES),
                ),
                wifiOnly = data.getBoolean(KEY_WIFI_ONLY, true),
            )
        }
    }
}

/** 读取当前活动网络；仅 Wi-Fi 以“不计费网络”判定，与 WorkManager 的 UNMETERED 语义一致。 */
fun networkSnapshot(context: Context): NetworkSnapshot {
    val manager = context.getSystemService(ConnectivityManager::class.java)
        ?: return NetworkSnapshot(connected = false, unmetered = false)
    val network = manager.activeNetwork
        ?: return NetworkSnapshot(connected = false, unmetered = false)
    val capabilities = manager.getNetworkCapabilities(network)
        ?: return NetworkSnapshot(connected = false, unmetered = false)
    return NetworkSnapshot(
        connected = capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET),
        unmetered = capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_METERED),
    )
}