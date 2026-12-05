package app.mosaic.tasks.ui

import app.mosaic.tasks.R
import app.mosaic.tasks.core.auth.SessionExpiredException
import app.mosaic.tasks.core.auth.TokenStoreException
import app.mosaic.tasks.core.sync.SyncOutcome
import app.mosaic.tasks.core.wire.ApiException
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test
import java.io.IOException

class ErrorMessagesTest {
    @Test
    fun mapsInvalidCredentials() {
        assertEquals(
            R.string.error_invalid_credentials,
            ErrorMessages.ofApi(ApiException(401, "auth.invalid_credentials", "bad")).resId,
        )
    }

    @Test
    fun mapsRateLimitCodes() {
        assertEquals(
            R.string.error_rate_limited,
            ErrorMessages.ofApi(ApiException(429, "auth.rate_limited", null)).resId,
        )
        assertEquals(
            R.string.error_rate_limited,
            ErrorMessages.ofApi(ApiException(429, "device.rate_limited", null)).resId,
        )
    }

    @Test
    fun mapsRegistrationAndCodes() {
        assertEquals(
            R.string.error_registration_closed,
            ErrorMessages.ofApi(ApiException(403, "auth.registration_closed", null)).resId,
        )
        assertEquals(
            R.string.error_code_invalid,
            ErrorMessages.ofApi(ApiException(422, "auth.invalid_code", null)).resId,
        )
        assertEquals(
            R.string.error_email_delivery,
            ErrorMessages.ofApi(ApiException(503, "email.not_configured", null)).resId,
        )
    }

    @Test
    fun mapsSessionAndStorage() {
        assertEquals(
            R.string.error_session_expired,
            ErrorMessages.of(SessionExpiredException("auth.session_expired")).resId,
        )
        assertEquals(
            R.string.error_token_store,
            ErrorMessages.of(TokenStoreException("keystore")).resId,
        )
    }

    @Test
    fun mapsNetworkAndSyncOutcomes() {
        assertEquals(R.string.error_offline, ErrorMessages.of(IOException("down")).resId)
        assertEquals(R.string.error_offline, ErrorMessages.ofSync(SyncOutcome.Offline("down"))?.resId)
        assertEquals(R.string.error_session_expired, ErrorMessages.ofSync(SyncOutcome.AuthRequired)?.resId)
        assertEquals(
            R.string.error_sync_failed,
            ErrorMessages.ofSync(SyncOutcome.Failed("sync.protocol_unsupported", null))?.resId,
        )
        assertNull(
            ErrorMessages.ofSync(SyncOutcome.Success(1, 0, 1, usedSnapshot = true)),
        )
    }

    @Test
    fun serverErrorsExposeCodeInDetail() {
        val message = ErrorMessages.ofApi(ApiException(500, "server.error", "boom"))
        assertEquals(R.string.error_server, message.resId)
        assertEquals("server.error", message.detail)
    }

    @Test
    fun gatewayErrorsReadAsOffline() {
        assertEquals(
            R.string.error_offline,
            ErrorMessages.ofApi(ApiException(502, "http.502", "Bad Gateway")).resId,
        )
        assertEquals(
            R.string.error_offline,
            ErrorMessages.ofSync(SyncOutcome.Failed("http.503", null))?.resId,
        )
    }
}
