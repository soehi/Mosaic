package app.mosaic.tasks.core.config

import java.net.URI
import java.net.URLDecoder

/**
 * 扫码配对深链解析。
 *
 * 支持两种形式：
 * - `https://<host>/device/mobile/connect#<43 位 reference>`（与桌面二维码一致，reference 在 fragment）
 * - `mosaic://pair?reference=<43 位 reference>`（无域名部署或调试）
 *
 * reference 是 base64url 字符集、长度固定 43；确认码由 `/claim` 返回，不在链接里。
 */
data class PairingLink(
    val reference: String,
    /** HTTPS 深链能推出服务器 origin；自定义 scheme 没有服务器信息。 */
    val serverUrl: String?,
)

object PairingDeepLink {
    const val PATH = "/device/mobile/connect"
    private val referencePattern = Regex("^[A-Za-z0-9_-]{43}$")

    fun parse(raw: String?): String? = parseLink(raw)?.reference

    fun parseLink(raw: String?): PairingLink? {
        if (raw.isNullOrBlank()) return null
        val uri = runCatching { URI(raw.trim()) }.getOrNull() ?: return null
        val scheme = uri.scheme?.lowercase() ?: return null

        return when (scheme) {
            // 配对只在 HTTPS 上提供（服务端 /device/mobile/connect 也强制 HTTPS）。
            "https" -> {
                val path = uri.rawPath?.trimEnd('/') ?: return null
                if (path != PATH) return null
                val reference = extractReference(uri.rawFragment, uri.rawQuery) ?: return null
                val host = uri.host?.takeIf { it.isNotBlank() } ?: return null
                val origin = "https://${hostForUrl(host)}" +
                    if (uri.port != -1 && uri.port != 443) ":${uri.port}" else ""
                PairingLink(reference = reference, serverUrl = origin)
            }

            "mosaic" -> {
                if (uri.host != "pair") return null
                val reference = extractReference(uri.rawFragment, uri.rawQuery) ?: return null
                PairingLink(reference = reference, serverUrl = null)
            }

            else -> null
        }
    }

    private fun hostForUrl(host: String): String =
        if (host.contains(':') && !host.startsWith("[")) "[$host]" else host

    fun isReference(value: String?): Boolean = value != null && referencePattern.matches(value)

    private fun extractReference(fragment: String?, query: String?): String? {
        val raw = fragment?.takeIf { it.isNotBlank() } ?: queryParameter(query, "reference") ?: return null
        val decoded = runCatching { URLDecoder.decode(raw, "UTF-8") }.getOrNull() ?: return null
        return decoded.takeIf(referencePattern::matches)
    }

    private fun queryParameter(query: String?, name: String): String? {
        if (query.isNullOrBlank()) return null
        return query.split('&')
            .mapNotNull { part ->
                val index = part.indexOf('=')
                if (index <= 0) null else part.substring(0, index) to part.substring(index + 1)
            }
            .firstOrNull { it.first == name }
            ?.second
    }
}
