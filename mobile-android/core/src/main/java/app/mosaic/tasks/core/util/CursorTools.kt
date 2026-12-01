package app.mosaic.tasks.core.util

/** v2 游标是十进制字符串（服务端 `long` 序列号）；本地只做单调推进比较。 */
object CursorTools {
    fun max(first: String?, second: String?): String? {
        val a = first?.toLongOrNull()
        val b = second?.toLongOrNull()
        return when {
            a == null && b == null -> first ?: second
            a == null -> second
            b == null -> first
            b > a -> second
            else -> first
        }
    }

    fun isNumeric(value: String?): Boolean = value != null && value.toLongOrNull() != null
}
