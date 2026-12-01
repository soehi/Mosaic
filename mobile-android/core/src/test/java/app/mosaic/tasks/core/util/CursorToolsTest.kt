package app.mosaic.tasks.core.util

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class CursorToolsTest {
    @Test
    fun advancesToLargerCursor() {
        assertEquals("10", CursorTools.max("9", "10"))
        assertEquals("9", CursorTools.max("9", "3"))
        assertEquals("5", CursorTools.max(null, "5"))
        assertEquals("5", CursorTools.max("5", null))
        assertEquals(null, CursorTools.max(null, null))
    }

    @Test
    fun nonNumericCursorPrefersNumericAndFallsBackToNonNull() {
        assertEquals("7", CursorTools.max("abc", "7"))
        assertEquals("7", CursorTools.max(null, "7"))
        assertEquals("abc", CursorTools.max("abc", null))
    }

    @Test
    fun numericCursorValidation() {
        assertTrue(CursorTools.isNumeric("42"))
        assertFalse(CursorTools.isNumeric("4a"))
        assertFalse(CursorTools.isNumeric(null))
    }
}
