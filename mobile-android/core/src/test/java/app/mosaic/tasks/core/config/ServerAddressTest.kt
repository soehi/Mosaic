package app.mosaic.tasks.core.config

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class ServerAddressTest {
    @Test
    fun normalizesHttpsAndAddsTrailingSlash() {
        val config = ServerAddress.normalize("https://mosaic.example.com")
        assertNotNull(config)
        assertEquals("https://mosaic.example.com/", config!!.baseUrl)
        assertEquals("https://mosaic.example.com", config.origin)
        assertFalse(config.loopbackHttp)
    }

    @Test
    fun keepsDeploymentPathPrefix() {
        val config = ServerAddress.normalize("https://example.com/mosaic/")
        assertNotNull(config)
        assertEquals("https://example.com/mosaic/", config!!.baseUrl)
        assertEquals("https://example.com/mosaic", config.origin)
    }

    @Test
    fun dropsDefaultPortButKeepsCustomPort() {
        assertEquals(
            "https://example.com/",
            ServerAddress.normalize("https://example.com:443")!!.baseUrl,
        )
        assertEquals(
            "https://example.com:8443/",
            ServerAddress.normalize("https://example.com:8443")!!.baseUrl,
        )
    }

    @Test
    fun rejectsPlainHttpForRemoteHosts() {
        assertNull(ServerAddress.normalize("http://mosaic.example.com"))
    }

    @Test
    fun acceptsHttpOnlyForLoopback() {
        assertTrue(ServerAddress.normalize("http://localhost:5080")!!.loopbackHttp)
        assertTrue(ServerAddress.normalize("http://127.0.0.1:5080")!!.loopbackHttp)
        assertTrue(ServerAddress.normalize("http://[::1]:5080")!!.loopbackHttp)
        assertNull(ServerAddress.normalize("http://192.168.1.10:5080"))
    }

    @Test
    fun rejectsCredentialsQueryAndFragment() {
        assertNull(ServerAddress.normalize("https://user:pass@example.com"))
        assertNull(ServerAddress.normalize("https://example.com/?a=1"))
        assertNull(ServerAddress.normalize("https://example.com/#frag"))
    }

    @Test
    fun rejectsRelativeAddressAndBlank() {
        assertNull(ServerAddress.normalize("example.com"))
        assertNull(ServerAddress.normalize("   "))
        assertNull(ServerAddress.normalize(null))
    }

    @Test
    fun rejectsEmbeddedControlCharactersButTrimsSurroundingWhitespace() {
        assertNull(ServerAddress.normalize("https://exa\u0000mple.com"))
        assertEquals(
            "https://example.com/",
            ServerAddress.normalize("  https://example.com\n")!!.baseUrl,
        )
    }
}
