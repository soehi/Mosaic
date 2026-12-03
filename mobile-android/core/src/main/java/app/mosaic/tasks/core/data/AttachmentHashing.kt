package app.mosaic.tasks.core.data

import java.io.InputStream
import java.security.MessageDigest
import java.util.UUID

/**
 * 附件相关的纯函数：SHA-256、安全文件名、附件标识。
 *
 * 不依赖 Android，[AttachmentService] 复用同一实现，因此 JVM 单测可直接覆盖。
 */
object AttachmentHashing {
    private val HEX = "0123456789abcdef".toCharArray()

    /** 计算字节数组的 SHA-256，返回 64 位小写 hex（与服务端校验口径一致）。 */
    fun sha256Hex(bytes: ByteArray): String =
        toHex(MessageDigest.getInstance("SHA-256").digest(bytes))

    /** 流式计算 SHA-256，避免为大文件额外拷贝整块内存后再哈希。 */
    fun sha256Hex(input: InputStream): String {
        val digest = MessageDigest.getInstance("SHA-256")
        val buffer = ByteArray(DEFAULT_BUFFER_SIZE)
        while (true) {
            val read = input.read(buffer)
            if (read <= 0) break
            digest.update(buffer, 0, read)
        }
        return toHex(digest.digest())
    }

    /** 附件标识必须为 GUID；上传 URL 统一用 32 位 N 格式（无连字符）。 */
    fun newAttachmentId(): String = UUID.randomUUID().toString().replace("-", "")

    internal fun toHex(bytes: ByteArray): String {
        val out = CharArray(bytes.size * 2)
        for (i in bytes.indices) {
            val value = bytes[i].toInt() and 0xFF
            out[i * 2] = HEX[value ushr 4]
            out[i * 2 + 1] = HEX[value and 0x0F]
        }
        return String(out)
    }
}

/**
 * 安全文件名与缓存路径命名。服务端拒绝包含 `/`、`\` 或非法文件名字符的名称，
 * 超长也会被拒，这里统一收敛，保证上传参数永远合法。
 */
object AttachmentFiles {
    private const val MAX_FILE_NAME = 200
    private val ILLEGAL = charArrayOf('<', '>', ':', '"', '/', '\\', '|', '?', '*')

    /** 去掉路径分隔符与控制字符，裁剪首尾空白/点，空名回退为 `attachment`。 */
    fun sanitizeFileName(raw: String?): String {
        val trimmed = (raw ?: "").trim()
        val base = trimmed.substringAfterLast('/').substringAfterLast('\\')
        val builder = StringBuilder(base.length)
        for (ch in base) {
            if (ch.isISOControl() || ILLEGAL.contains(ch)) builder.append('_') else builder.append(ch)
        }
        val cleaned = builder.toString().trim('.', ' ').ifBlank { "attachment" }
        return if (cleaned.length > MAX_FILE_NAME) cleaned.take(MAX_FILE_NAME) else cleaned
    }

    /** 缓存文件名：`<附件id>-<安全名>`，id 唯一保证同任务同名文件不互相覆盖。 */
    fun cacheFileName(attachmentId: String, sanitized: String): String =
        "$attachmentId-$sanitized"
}
