package app.mosaic.tasks.ui.auth

import app.mosaic.tasks.core.config.ServerAddress
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** 「默认服务器 / 其他服务器」纯函数覆盖：首启判定、默认地址解析与无效地址拒绝。 */
class ServerChoiceTest {
    private val defaultUrl = "https://mosaic.bansonic.top/"

    @Test
    fun `empty or missing last server selects default`() {
        assertEquals(ServerChoice.DEFAULT, ServerChoices.initial("", defaultUrl))
        assertEquals(ServerChoice.DEFAULT, ServerChoices.initial(null, defaultUrl))
        assertEquals(ServerChoice.DEFAULT, ServerChoices.initial("   ", defaultUrl))
    }

    @Test
    fun `default server variants select default`() {
        assertEquals(ServerChoice.DEFAULT, ServerChoices.initial(defaultUrl, defaultUrl))
        assertEquals(
            ServerChoice.DEFAULT,
            ServerChoices.initial("https://mosaic.bansonic.top", defaultUrl),
        )
        assertEquals(
            ServerChoice.DEFAULT,
            ServerChoices.initial("https://mosaic.bansonic.top:443/", defaultUrl),
        )
    }

    @Test
    fun `unparseable last server falls back to default`() {
        assertEquals(ServerChoice.DEFAULT, ServerChoices.initial("not a url", defaultUrl))
        assertEquals(ServerChoice.DEFAULT, ServerChoices.initial("ftp://x", defaultUrl))
    }

    @Test
    fun `other server selects other`() {
        assertEquals(
            ServerChoice.OTHER,
            ServerChoices.initial("http://127.0.0.1:5080/", defaultUrl),
        )
        assertEquals(
            ServerChoice.OTHER,
            ServerChoices.initial("https://staging.example.com/", defaultUrl),
        )
    }

    @Test
    fun `default choice resolves built in server`() {
        val config = ServerChoices.resolveAddress(ServerChoice.DEFAULT, "", defaultUrl)
        assertEquals(defaultUrl, config?.baseUrl)
        assertEquals("https://mosaic.bansonic.top", config?.origin)
        // 即使输入框残留无效值，默认项也不使用它。
        val stale = ServerChoices.resolveAddress(ServerChoice.DEFAULT, "garbage", defaultUrl)
        assertEquals(defaultUrl, stale?.baseUrl)
    }

    @Test
    fun `other choice requires valid address`() {
        assertNull(ServerChoices.resolveAddress(ServerChoice.OTHER, "", defaultUrl))
        assertNull(ServerChoices.resolveAddress(ServerChoice.OTHER, "   ", defaultUrl))
        assertNull(ServerChoices.resolveAddress(ServerChoice.OTHER, "ftp://x", defaultUrl))
        assertNull(
            ServerChoices.resolveAddress(ServerChoice.OTHER, "http://example.com", defaultUrl),
        )
        assertEquals(
            "http://127.0.0.1:5080/",
            ServerChoices.resolveAddress(
                ServerChoice.OTHER,
                "http://127.0.0.1:5080",
                defaultUrl,
            )?.baseUrl,
        )
    }

    @Test
    fun `is default server compares normalized urls`() {
        assertTrue(ServerChoices.isDefaultServer(defaultUrl, defaultUrl))
        assertTrue(
            ServerChoices.isDefaultServer("https://mosaic.bansonic.top", defaultUrl),
        )
        assertFalse(
            ServerChoices.isDefaultServer("https://staging.example.com/", defaultUrl),
        )
        assertFalse(ServerChoices.isDefaultServer("", defaultUrl))
        assertFalse(ServerChoices.isDefaultServer(null, defaultUrl))
        // 与 normalize 行为一致：末尾斜杠/默认端口不会造成不等。
        assertEquals(
            ServerAddress.normalize("https://mosaic.bansonic.top:443/")?.baseUrl,
            ServerAddress.normalize(defaultUrl)?.baseUrl,
        )
    }
}
