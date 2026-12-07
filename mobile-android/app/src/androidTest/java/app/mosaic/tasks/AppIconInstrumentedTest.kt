package app.mosaic.tasks

import android.content.ComponentName
import android.content.Context
import android.content.pm.PackageManager
import android.graphics.drawable.AdaptiveIconDrawable
import android.os.Build
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.zip.ZipFile

/**
 * 启动图标契约：Manifest 必须声明自适应图标与圆形图标，且两者都能被
 * PackageManager 解析为带 foreground/background 的 AdaptiveIconDrawable。
 *
 * Android 15 起 ApplicationInfo 不再暴露 roundIcon 字段（改名为 roundIconRes 并标记为
 * 隐藏 API，反射被 hidden-api 策略阻断），因此圆形图标声明改为直接解析 APK 内编译后的
 * AndroidManifest.xml（AXML）：读取 application 元素上的 android:roundIcon 资源引用，
 * 并校验其等于 mipmap/ic_launcher_round，等价于 applicationInfo.roundIcon 非 0。
 *
 * 只读应用资源、APK 与 PackageManager，不启动界面、不登录、不访问网络。
 */
@RunWith(AndroidJUnit4::class)
class AppIconInstrumentedTest {
    private val context: Context = InstrumentationRegistry.getInstrumentation().targetContext
    private val packageManager: PackageManager = context.packageManager

    @Test
    fun application_declares_launcher_and_round_icons() {
        val info = packageManager.getApplicationInfo(context.packageName, 0)
        assertTrue("application 未声明 android:icon", info.icon != 0)
        val icon = context.resources.getDrawable(info.icon, context.theme)
        assertNotNull("android:icon 资源无法加载", icon)

        val declaredRound = manifestAttributes().firstOrNull {
            it.element == "application" && it.resourceId == android.R.attr.roundIcon
        }
        assertNotNull("application 未声明 android:roundIcon", declaredRound)
        assertEquals("android:roundIcon 应为资源引用", AXML_TYPE_REFERENCE, declaredRound!!.dataType)
        assertTrue("android:roundIcon 资源 id 为 0", declaredRound.data != 0)

        val expectedRoundId =
            context.resources.getIdentifier("ic_launcher_round", "mipmap", context.packageName)
        assertTrue("mipmap/ic_launcher_round 资源缺失", expectedRoundId != 0)
        assertEquals(
            "android:roundIcon 必须指向 mipmap/ic_launcher_round",
            expectedRoundId,
            declaredRound.data,
        )
        val roundIcon = context.resources.getDrawable(declaredRound.data, context.theme)
        assertNotNull("android:roundIcon 资源无法加载", roundIcon)
    }

    @Test
    fun main_activity_icon_loads_with_intrinsic_size() {
        val component = ComponentName(context, MainActivity::class.java)
        val icon = packageManager.getActivityIcon(component)
        assertNotNull("MainActivity 无图标", icon)
        assertTrue("图标 intrinsicWidth 应大于 0，实际 ${icon.intrinsicWidth}", icon.intrinsicWidth > 0)
        assertTrue("图标 intrinsicHeight 应大于 0，实际 ${icon.intrinsicHeight}", icon.intrinsicHeight > 0)
    }

    @Test
    fun launcher_icon_is_adaptive_with_both_layers() {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) return
        val info = packageManager.getApplicationInfo(context.packageName, 0)
        val icon = context.resources.getDrawable(info.icon, context.theme)
        assertTrue("android:icon 应为 AdaptiveIconDrawable，实际 ${icon.javaClass.name}", icon is AdaptiveIconDrawable)
        val adaptive = icon as AdaptiveIconDrawable
        assertNotNull("自适应图标 foreground 为空", adaptive.foreground)
        assertNotNull("自适应图标 background 为空", adaptive.background)
        assertTrue("自适应图标 intrinsicWidth 应大于 0", adaptive.intrinsicWidth > 0)
        assertTrue("自适应图标 intrinsicHeight 应大于 0", adaptive.intrinsicHeight > 0)

        val roundIcon = context.resources.getDrawable(declaredRoundIconRes(), context.theme)
        assertTrue("android:roundIcon 应为 AdaptiveIconDrawable", roundIcon is AdaptiveIconDrawable)
        val adaptiveRound = roundIcon as AdaptiveIconDrawable
        assertNotNull("圆形图标 foreground 为空", adaptiveRound.foreground)
        assertNotNull("圆形图标 background 为空", adaptiveRound.background)
    }

    private fun declaredRoundIconRes(): Int = manifestAttributes()
        .firstOrNull { it.element == "application" && it.resourceId == android.R.attr.roundIcon }
        ?.data ?: 0

    /** 解析 APK 内编译后的 AndroidManifest.xml（AXML），返回所有元素的属性。 */
    private fun manifestAttributes(): List<ManifestAttribute> {
        val bytes = ZipFile(context.packageCodePath).use { zip ->
            val entry = requireNotNull(zip.getEntry("AndroidManifest.xml")) {
                "APK 内缺少 AndroidManifest.xml"
            }
            zip.getInputStream(entry).use { it.readBytes() }
        }
        val buffer = ByteBuffer.wrap(bytes).order(ByteOrder.LITTLE_ENDIAN)
        val totalSize = buffer.getInt(4)
        var strings = emptyList<String>()
        var resourceIds = IntArray(0)
        val attributes = mutableListOf<ManifestAttribute>()
        var offset = buffer.getShort(2).toInt() and 0xFFFF
        while (offset + 8 <= totalSize && offset + 8 <= bytes.size) {
            val type = buffer.getShort(offset).toInt() and 0xFFFF
            val headerSize = buffer.getShort(offset + 2).toInt() and 0xFFFF
            val chunkSize = buffer.getInt(offset + 4)
            if (chunkSize <= 0 || offset + chunkSize > bytes.size) break
            when (type) {
                CHUNK_STRING_POOL -> strings = readStringPool(buffer, offset, headerSize)
                CHUNK_RESOURCE_MAP -> resourceIds = IntArray((chunkSize - headerSize) / 4) {
                    buffer.getInt(offset + headerSize + it * 4)
                }
                CHUNK_START_ELEMENT -> readStartElement(
                    buffer, offset, headerSize, strings, resourceIds, attributes,
                )
            }
            offset += chunkSize
        }
        return attributes
    }

    private fun readStringPool(
        buffer: ByteBuffer,
        chunkStart: Int,
        headerSize: Int,
    ): List<String> {
        val stringCount = buffer.getInt(chunkStart + 8)
        val flags = buffer.getInt(chunkStart + 16)
        val stringsStart = buffer.getInt(chunkStart + 20)
        val offsetsStart = chunkStart + headerSize
        val utf8 = flags and FLAG_UTF8 != 0
        return List(stringCount) { index ->
            val stringStart = chunkStart + stringsStart + buffer.getInt(offsetsStart + index * 4)
            if (utf8) readUtf8(buffer, stringStart) else readUtf16(buffer, stringStart)
        }
    }

    private fun readUtf8(buffer: ByteBuffer, start: Int): String {
        val first = buffer.get(start).toInt() and 0xFF
        val (length, dataStart) = if (first and 0x80 != 0) {
            val second = buffer.get(start + 1).toInt() and 0xFF
            (((first and 0x7F) shl 8) or second) to start + 2
        } else {
            first to start + 1
        }
        val data = ByteArray(length) { buffer.get(dataStart + it) }
        return String(data, Charsets.UTF_8)
    }

    private fun readUtf16(buffer: ByteBuffer, start: Int): String {
        var length = buffer.getShort(start).toInt() and 0xFFFF
        var dataStart = start + 2
        if (length and 0x8000 != 0) {
            length = ((length and 0x7FFF) shl 16) or
                (buffer.getShort(dataStart).toInt() and 0xFFFF)
            dataStart += 2
        }
        val chars = CharArray(length) { buffer.getChar(dataStart + it * 2) }
        return String(chars)
    }

    private fun readStartElement(
        buffer: ByteBuffer,
        chunkStart: Int,
        headerSize: Int,
        strings: List<String>,
        resourceIds: IntArray,
        out: MutableList<ManifestAttribute>,
    ) {
        val elementStart = chunkStart + headerSize
        val elementName = strings.getOrNull(buffer.getInt(elementStart + 4)).orEmpty()
        val attributeStart = buffer.getShort(elementStart + 8).toInt() and 0xFFFF
        val attributeSize = buffer.getShort(elementStart + 10).toInt() and 0xFFFF
        val attributeCount = buffer.getShort(elementStart + 12).toInt() and 0xFFFF
        repeat(attributeCount) { index ->
            val attributeStartOffset = elementStart + attributeStart + index * attributeSize
            val nameIndex = buffer.getInt(attributeStartOffset + 4)
            out += ManifestAttribute(
                element = elementName,
                name = strings.getOrNull(nameIndex).orEmpty(),
                resourceId = resourceIds.getOrNull(nameIndex) ?: 0,
                dataType = buffer.get(attributeStartOffset + 15).toInt() and 0xFF,
                data = buffer.getInt(attributeStartOffset + 16),
            )
        }
    }

    private data class ManifestAttribute(
        val element: String,
        val name: String,
        val resourceId: Int,
        val dataType: Int,
        val data: Int,
    )

    private companion object {
        const val CHUNK_STRING_POOL = 0x0001
        const val CHUNK_RESOURCE_MAP = 0x0180
        const val CHUNK_START_ELEMENT = 0x0102
        const val FLAG_UTF8 = 0x0100
        const val AXML_TYPE_REFERENCE = 0x01
    }
}