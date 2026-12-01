package app.mosaic.tasks.core.config

import java.net.URI

/**
 * 服务器地址规范化，规则与 `mobile/src/Mosaic.Mobile.Core/Configuration/ServerAddress.cs` 一致：
 * - 必须是绝对地址，且不含 userInfo / query / fragment；
 * - 只接受 HTTPS；纯 HTTP 仅允许回环开发地址；
 * - 不做任何证书忽略，也不做自动补全 scheme；
 * - 保留部署路径前缀，`baseUrl` 末尾补 `/`，`origin` 去掉末尾 `/` 作为身份键。
 */
data class ServerConfiguration(
    val baseUrl: String,
    val origin: String,
    val loopbackHttp: Boolean,
)

object ServerAddress {
    fun normalize(raw: String?): ServerConfiguration? {
        val text = raw?.trim().orEmpty()
        if (text.isEmpty()) return null
        if (text.any { it.code < 0x20 || it == ' ' }) return null

        val uri = runCatching { URI(text) }.getOrNull() ?: return null
        if (!uri.isAbsolute) return null
        if (!uri.userInfo.isNullOrEmpty() || !uri.query.isNullOrEmpty() || !uri.fragment.isNullOrEmpty()) return null

        val scheme = uri.scheme?.lowercase() ?: return null
        val host = uri.host?.takeIf { it.isNotBlank() } ?: return null
        val loopback = isLoopback(host)
        if (scheme != "https" && !(scheme == "http" && loopback)) return null

        val defaultPort = if (scheme == "https") 443 else 80
        val port = if (uri.port == -1) defaultPort else uri.port
        if (port !in 1..65535) return null

        val path = (uri.rawPath ?: "").trimEnd('/')
        if (path.contains("..")) return null
        val authority = if (port == defaultPort) hostForUrl(host) else "${hostForUrl(host)}:$port"
        val baseUrl = "$scheme://$authority$path/"
        val origin = baseUrl.trimEnd('/')
        return ServerConfiguration(baseUrl = baseUrl, origin = origin, loopbackHttp = scheme == "http")
    }

    fun isLoopback(host: String): Boolean {
        val normalized = host.lowercase().removePrefix("[").removeSuffix("]")
        return normalized == "localhost" ||
            normalized == "::1" ||
            normalized.startsWith("127.") ||
            normalized == "0:0:0:0:0:0:0:1"
    }

    private fun hostForUrl(host: String): String =
        if (host.contains(':') && !host.startsWith("[")) "[$host]" else host
}
