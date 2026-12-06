package app.mosaic.tasks

import app.mosaic.tasks.widget.TaskWidgetSizing
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * 小组件尺寸适配纯函数：高度决定可见行数，宽度决定提示文案与横向内边距。
 */
class TaskWidgetSizingTest {
    @Test
    fun heightOneRowBelow120Dp() {
        assertEquals(1, TaskWidgetSizing.sizingFor(180, 110).visibleRows)
        assertEquals(1, TaskWidgetSizing.visibleRowsForHeight(119))
    }

    @Test
    fun heightTwoRowsAt120To169Dp() {
        assertEquals(2, TaskWidgetSizing.sizingFor(180, 120).visibleRows)
        assertEquals(2, TaskWidgetSizing.sizingFor(180, 160).visibleRows)
        assertEquals(2, TaskWidgetSizing.visibleRowsForHeight(169))
    }

    @Test
    fun heightThreeRowsAt170DpAndAbove() {
        assertEquals(3, TaskWidgetSizing.sizingFor(180, 170).visibleRows)
        assertEquals(3, TaskWidgetSizing.sizingFor(180, 180).visibleRows)
        assertEquals(3, TaskWidgetSizing.visibleRowsForHeight(240))
    }

    @Test
    fun narrowWidthUsesShortHintAndTighterHorizontalPadding() {
        val narrow = TaskWidgetSizing.sizingFor(199, 180)
        assertTrue(narrow.shortHint)
        assertEquals(8, narrow.horizontalPaddingDp)

        val wide = TaskWidgetSizing.sizingFor(200, 180)
        assertFalse(wide.shortHint)
        assertEquals(16, wide.horizontalPaddingDp)
    }

    @Test
    fun bottomHintVisibleAtMinimumAndDefaultHeights() {
        assertTrue(TaskWidgetSizing.sizingFor(180, 110).showBottomHint)
        assertTrue(TaskWidgetSizing.sizingFor(220, 180).showBottomHint)
        assertEquals(3, TaskWidgetSizing.Default.visibleRows)
        assertFalse(TaskWidgetSizing.Default.shortHint)
    }

    @Test
    fun unknownSizeFallsBackToThreeRowsAndFullHint() {
        val fallback = TaskWidgetSizing.sizingFor(0, 0)
        assertEquals(3, fallback.visibleRows)
        assertFalse(fallback.shortHint)
    }

    @Test
    fun maxSizeUsedWhenMinMissing() {
        val fromMax = TaskWidgetSizing.sizingFor(0, 0, maxWidthDp = 180, maxHeightDp = 110)
        assertEquals(1, fromMax.visibleRows)
        assertTrue(fromMax.shortHint)
    }
}