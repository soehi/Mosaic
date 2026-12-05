package app.mosaic.tasks.core.data

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class AttachmentHashingTest {
    @Test
    fun sha256_knownVector() {
        // RFC 4634 标准向量："abc"。
        assertEquals(
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            AttachmentHashing.sha256Hex("abc".toByteArray()),
        )
    }

    @Test
    fun sha256_emptyInput_isLowercase64Hex() {
        val hex = AttachmentHashing.sha256Hex(ByteArray(0))
        assertEquals(
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
            hex,
        )
        assertEquals(64, hex.length)
        assertTrue(hex.all { it.isDigit() || it in 'a'..'f' })
    }

    @Test
    fun sha256_streamMatchesByteArray() {
        val data = ByteArray(64 * 1024 + 7) { (it % 251).toByte() }
        val fromStream = AttachmentHashing.sha256Hex(data.inputStream())
        assertEquals(AttachmentHashing.sha256Hex(data), fromStream)
    }

    @Test
    fun newAttachmentId_is32LowercaseHex() {
        val id = AttachmentHashing.newAttachmentId()
        assertEquals(32, id.length)
        assertFalse(id.contains('-'))
        assertTrue(id.all { it.isDigit() || it in 'a'..'f' })
    }

    @Test
    fun sanitizeFileName_stripsPathSeparators() {
        assertEquals("evil.txt", AttachmentFiles.sanitizeFileName("../../evil.txt"))
        assertEquals("passwd", AttachmentFiles.sanitizeFileName("C:\\Windows\\..\\passwd"))
        assertEquals("evil.txt", AttachmentFiles.sanitizeFileName("..\\evil.txt"))
    }

    @Test
    fun sanitizeFileName_replacesIllegalAndBlank() {
        // 取最后一个路径分隔符之后的 basename，非法字符再替换为下划线。
        assertEquals("c.txt", AttachmentFiles.sanitizeFileName("a/b\\c.txt"))
        assertEquals("a_b__.txt", AttachmentFiles.sanitizeFileName("a<b>|.txt"))
        assertEquals("attachment", AttachmentFiles.sanitizeFileName(null))
        assertEquals("attachment", AttachmentFiles.sanitizeFileName("   "))
        assertEquals("attachment", AttachmentFiles.sanitizeFileName("///"))
    }

    @Test
    fun sanitizeFileName_capsLength() {
        val long = "x".repeat(400) + ".txt"
        val safe = AttachmentFiles.sanitizeFileName(long)
        assertTrue(safe.length <= 200)
        assertTrue(safe.isNotBlank())
    }

    @Test
    fun cacheFileName_prefixesId() {
        val name = AttachmentFiles.cacheFileName("abc123", "file.txt")
        assertEquals("abc123-file.txt", name)
    }
}
