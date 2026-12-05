package app.mosaic.tasks

import android.content.Context
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import androidx.work.NetworkType
import androidx.work.WorkInfo
import androidx.work.WorkManager
import app.mosaic.tasks.core.auth.SessionAccount
import app.mosaic.tasks.core.auth.SessionIdentity
import app.mosaic.tasks.core.auth.SessionState
import app.mosaic.tasks.prefs.AppPreferences
import app.mosaic.tasks.prefs.SyncMode
import app.mosaic.tasks.prefs.SyncPreferences
import app.mosaic.tasks.prefs.UiPreferences
import app.mosaic.tasks.sync.NetworkSnapshot
import app.mosaic.tasks.sync.PeriodicSyncPolicy
import app.mosaic.tasks.sync.PeriodicSyncTarget
import app.mosaic.tasks.sync.PeriodicSyncWorker
import app.mosaic.tasks.sync.SyncWindowDecision
import app.mosaic.tasks.sync.executeSyncWindow
import kotlinx.coroutines.runBlocking
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith
import java.util.concurrent.TimeUnit

/**
 * 周期同步验收：偏好默认值与持久化、唯一周期任务调度/替换/取消、
 * 以及约束不满足时跳过窗口不触发同步。
 *
 * 无网模拟器上 WorkManager 的真实后台唤醒不在此处强行触发；
 * 调度与取消通过 WorkManager 查询夹具覆盖，真实补交列为设备缺项。
 */
@RunWith(AndroidJUnit4::class)
class PeriodicSyncInstrumentedTest {

    private val context: Context
        get() = InstrumentationRegistry.getInstrumentation().targetContext

    private val accountA = SessionAccount("https://sync.example.com", "user-a")
    private val accountB = SessionAccount("https://sync.example.com", "user-b")

    @Before
    fun resetScheduledWork() {
        PeriodicSyncWorker.cancel(context)
        awaitNoEnqueuedWork()
        resetSyncPreferences()
    }

    @After
    fun tearDown() {
        PeriodicSyncWorker.cancel(context)
        awaitNoEnqueuedWork()
        resetSyncPreferences()
    }

    @Test
    fun defaultsAreAutomaticFifteenMinutesAndWifiOnlyAndSurviveReload() {
        resetSyncPreferences()
        val first = AppPreferences(context)
        assertEquals(SyncMode.AUTOMATIC, first.state.value.sync.mode)
        assertEquals(15, first.state.value.sync.intervalMinutes)
        assertTrue(first.state.value.sync.wifiOnly)

        first.setSyncMode(SyncMode.MANUAL)
        first.setSyncInterval(60)
        first.setSyncWifiOnly(false)

        val reloaded = AppPreferences(context)
        assertEquals(SyncMode.MANUAL, reloaded.state.value.sync.mode)
        assertEquals(60, reloaded.state.value.sync.intervalMinutes)
        assertFalse(reloaded.state.value.sync.wifiOnly)

        assertEquals(15, SyncPreferences.normalizeInterval(45))
        assertEquals(30, SyncPreferences.normalizeInterval(30))
        assertEquals(listOf(15, 30, 60), SyncPreferences.INTERVAL_MINUTES)
    }

    @Test
    fun automaticModeOnlySchedulesForActiveAccountAndOtherModesCancel() {
        val automatic = UiPreferences(sync = SyncPreferences(SyncMode.AUTOMATIC, 15, true))
        val manual = UiPreferences(sync = SyncPreferences(SyncMode.MANUAL, 15, true))

        val activeA = activeState(accountA)
        assertEquals(
            PeriodicSyncTarget(accountA, 15, true),
            PeriodicSyncPolicy.target(activeA, automatic),
        )
        assertNull(PeriodicSyncPolicy.target(activeA, manual))
        assertNull(PeriodicSyncPolicy.target(SessionState.SignedOut, automatic))
        assertNull(PeriodicSyncPolicy.target(SessionState.Expired("auth.expired"), automatic))
        assertNull(PeriodicSyncPolicy.target(SessionState.Initializing, automatic))
    }

    @Test
    fun uniquePeriodicWorkFollowsAccountIntervalAndCancellation() {
        PeriodicSyncWorker.schedule(context, PeriodicSyncTarget(accountA, 30, wifiOnly = true))
        val first = awaitEnqueuedWork(accountA)
        assertEquals(NetworkType.CONNECTED, first.constraints.requiredNetworkType)
        assertEquals(
            TimeUnit.MINUTES.toMillis(30),
            first.periodicityInfo?.repeatIntervalMillis,
        )

        // 同一唯一名称换账号：旧输入被替换，不会保留两个活跃周期任务。
        PeriodicSyncWorker.schedule(context, PeriodicSyncTarget(accountB, 60, wifiOnly = false))
        val second = awaitEnqueuedWork(accountB)
        assertEquals(
            TimeUnit.MINUTES.toMillis(60),
            second.periodicityInfo?.repeatIntervalMillis,
        )
        val activeForA = enqueuedWorkInfos().filter {
            it.tags.contains(PeriodicSyncWorker.accountTag(accountA))
        }
        assertTrue("old account work must not stay active", activeForA.isEmpty())
        awaitNoEnqueuedWorkForAccount(accountA)

        PeriodicSyncWorker.cancel(context)
        awaitNoEnqueuedWork()
    }

    @Test
    fun windowSkipsUnmetConstraintsWithoutInvokingSync() = runBlocking {
        val preferences = UiPreferences(sync = SyncPreferences(SyncMode.AUTOMATIC, 15, true))
        val target = PeriodicSyncTarget(accountA, 15, wifiOnly = true)
        val activeA = activeState(accountA)
        var calls = 0

        val metered = executeSyncWindow(
            target,
            activeA,
            preferences,
            NetworkSnapshot(connected = true, unmetered = false),
        ) { calls++ }
        assertEquals(SyncWindowDecision.SKIP_METERED_NETWORK, metered.decision)
        assertFalse(metered.synced)

        val offline = executeSyncWindow(
            target,
            activeA,
            preferences,
            NetworkSnapshot(connected = false, unmetered = false),
        ) { calls++ }
        assertEquals(SyncWindowDecision.SKIP_NO_NETWORK, offline.decision)
        assertFalse(offline.synced)

        val switched = executeSyncWindow(
            target,
            activeState(accountB),
            preferences,
            NetworkSnapshot(connected = true, unmetered = true),
        ) { calls++ }
        assertEquals(SyncWindowDecision.SKIP_ACCOUNT_CHANGED, switched.decision)
        assertFalse(switched.synced)

        val manual = executeSyncWindow(
            target,
            activeA,
            UiPreferences(sync = SyncPreferences(SyncMode.MANUAL, 15, true)),
            NetworkSnapshot(connected = true, unmetered = true),
        ) { calls++ }
        assertEquals(SyncWindowDecision.SKIP_MANUAL, manual.decision)
        assertFalse(manual.synced)

        assertEquals("skipped windows must not send requests", 0, calls)

        val ran = executeSyncWindow(
            target,
            activeA,
            preferences,
            NetworkSnapshot(connected = true, unmetered = true),
        ) { account ->
            assertEquals(accountA, account)
            calls++
        }
        assertEquals(SyncWindowDecision.RUN, ran.decision)
        assertTrue(ran.synced)
        assertEquals(1, calls)
    }

    private fun activeState(account: SessionAccount): SessionState.Active =
        SessionState.Active(
            identity = SessionIdentity(
                serverUrl = account.serverUrl,
                origin = account.serverUrl,
                userId = account.userId,
                email = "${account.userId}@example.com",
                deviceLabel = "periodic-sync-test",
            ),
            degraded = false,
        )

    private fun resetSyncPreferences() {
        context.getSharedPreferences("mosaic.ui.v1", Context.MODE_PRIVATE)
            .edit()
            .remove("syncMode")
            .remove("syncIntervalMinutes")
            .remove("syncWifiOnly")
            .commit()
    }

    private fun enqueuedWorkInfos(): List<WorkInfo> =
        uniqueWorkInfos().filter { it.state == WorkInfo.State.ENQUEUED }

    private fun uniqueWorkInfos(): List<WorkInfo> =
        WorkManager.getInstance(context)
            .getWorkInfosForUniqueWork(PeriodicSyncWorker.UNIQUE_WORK_NAME)
            .get(15, TimeUnit.SECONDS)

    private fun awaitEnqueuedWork(account: SessionAccount): WorkInfo {
        repeat(50) {
            enqueuedWorkInfos()
                .firstOrNull { it.tags.contains(PeriodicSyncWorker.accountTag(account)) }
                ?.let { return it }
            Thread.sleep(100)
        }
        throw AssertionError("periodic work was not enqueued for $account")
    }

    private fun awaitNoEnqueuedWorkForAccount(account: SessionAccount) {
        repeat(50) {
            val stillActive = enqueuedWorkInfos().any {
                it.tags.contains(PeriodicSyncWorker.accountTag(account))
            }
            if (!stillActive) return
            Thread.sleep(100)
        }
        throw AssertionError("periodic work for $account was still enqueued")
    }

    private fun awaitNoEnqueuedWork() {
        repeat(50) {
            if (enqueuedWorkInfos().isEmpty()) return
            Thread.sleep(100)
        }
        throw AssertionError("periodic work was still enqueued after cancellation")
    }
}