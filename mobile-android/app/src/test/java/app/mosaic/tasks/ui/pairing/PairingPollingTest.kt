package app.mosaic.tasks.ui.pairing

import app.mosaic.tasks.core.wire.ApiException
import app.mosaic.tasks.core.wire.PairingPollDto
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.test.advanceUntilIdle
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

@OptIn(ExperimentalCoroutinesApi::class)
class PairingPollingTest {
    @Test
    fun followsSlowDownAndRateLimitUntilApproval() = runTest {
        val calls = mutableListOf<Long>()
        val approved = awaitPairing(expiresInSeconds = 30, intervalSeconds = 2) {
            calls += testScheduler.currentTime
            when (calls.size) {
                1 -> PairingPollDto(status = "slow_down", interval = 3)
                2 -> throw ApiException(429, "device.rate_limited", null)
                else -> PairingPollDto(status = "approved")
            }
        }
        assertEquals(listOf(2_000L, 5_000L, 11_000L), calls)
        assertEquals("approved", approved?.status)
    }

    @Test
    fun expiresWhileRequestIsInFlight() = runTest {
        var calls = 0
        val result = awaitPairing(expiresInSeconds = 4, intervalSeconds = 2) {
            calls++
            delay(5_000)
            PairingPollDto(status = "approved")
        }
        assertNull(result)
        assertEquals(1, calls)
        assertEquals(4_000L, testScheduler.currentTime)
    }

    @Test
    fun externalCancellationStopsPolling() = runTest {
        var calls = 0
        val job = launch {
            awaitPairing(expiresInSeconds = 30, intervalSeconds = 2) {
                calls++
                PairingPollDto(status = "pending")
            }
        }
        runCurrent()
        job.cancelAndJoin()
        advanceUntilIdle()
        assertEquals(0, calls)
    }
}
