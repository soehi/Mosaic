package app.mosaic.tasks.core.config

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class PairingDeepLinkTest {
    private val reference = "A".repeat(27) + "b_c-" + "D".repeat(12) // 43 位 base64url

    @Test
    fun parsesHttpsFragmentReference() {
        val link = "https://mosaic.example.com/device/mobile/connect#$reference"
        assertEquals(reference, PairingDeepLink.parse(link))
        val parsed = PairingDeepLink.parseLink(link)
        assertEquals("https://mosaic.example.com", parsed?.serverUrl)
    }

    @Test
    fun httpsLinkKeepsCustomPort() {
        val link = "https://mosaic.example.com:8443/device/mobile/connect#$reference"
        assertEquals("https://mosaic.example.com:8443", PairingDeepLink.parseLink(link)?.serverUrl)
    }

    @Test
    fun parsesCustomSchemeQueryReference() {
        val link = "mosaic://pair?reference=$reference"
        assertEquals(reference, PairingDeepLink.parse(link))
        assertNull(PairingDeepLink.parseLink(link)?.serverUrl)
    }

    @Test
    fun rejectsWrongPath() {
        assertNull(PairingDeepLink.parse("https://mosaic.example.com/device/mobile#$reference"))
    }

    @Test
    fun rejectsReferenceWithWrongLengthOrCharacters() {
        assertNull(PairingDeepLink.parse("https://mosaic.example.com/device/mobile/connect#tooshort"))
        assertNull(PairingDeepLink.parse("https://mosaic.example.com/device/mobile/connect#${"!".repeat(43)}"))
    }

    @Test
    fun referenceValidatorMatchesProductionShape() {
        assertTrue(PairingDeepLink.isReference(reference))
        assertEquals(43, reference.length)
    }

    @Test
    fun rejectsNonPairingSchemes() {
        assertNull(PairingDeepLink.parse("http://evil.example.com/device/mobile/connect#$reference"))
        assertNull(PairingDeepLink.parse("mosaic://other?reference=$reference"))
        assertNull(PairingDeepLink.parse(null))
    }
}
