package app.mosaic.tasks.core.util

import java.time.Instant
import java.time.OffsetDateTime
import java.time.ZoneId
import java.time.ZoneOffset
import java.time.format.DateTimeFormatter
import java.time.format.FormatStyle
import java.util.Locale

/** 服务端统一使用 ISO-8601（`TimeFormat.Iso`）。这里只做解析与本地展示。 */
object IsoTime {
    fun parseMillis(raw: String?): Long? {
        if (raw.isNullOrBlank()) return null
        return runCatching { Instant.parse(raw).toEpochMilli() }
            .recoverCatching { OffsetDateTime.parse(raw).toInstant().toEpochMilli() }
            .getOrNull()
    }

    fun formatForDisplay(raw: String?, locale: Locale = Locale.getDefault()): String {
        val millis = parseMillis(raw) ?: return raw.orEmpty()
        val formatter = DateTimeFormatter.ofLocalizedDateTime(FormatStyle.MEDIUM, FormatStyle.SHORT)
            .withLocale(locale)
            .withZone(ZoneId.systemDefault())
        return formatter.format(Instant.ofEpochMilli(millis))
    }

    fun formatMillisForDisplay(epochMillis: Long?, locale: Locale = Locale.getDefault()): String {
        if (epochMillis == null) return ""
        val formatter = DateTimeFormatter.ofLocalizedDateTime(FormatStyle.MEDIUM, FormatStyle.SHORT)
            .withLocale(locale)
            .withZone(ZoneId.systemDefault())
        return formatter.format(Instant.ofEpochMilli(epochMillis))
    }

    /** 服务端 v2 任务 payload 的固定格式：`yyyy-MM-dd'T'HH:mm:ss'Z'`（UTC，秒精度）。 */
    fun formatUtcSeconds(epochMillis: Long): String =
        DateTimeFormatter.ofPattern("yyyy-MM-dd'T'HH:mm:ss'Z'", Locale.US)
            .withZone(ZoneOffset.UTC)
            .format(Instant.ofEpochMilli(epochMillis))
}
