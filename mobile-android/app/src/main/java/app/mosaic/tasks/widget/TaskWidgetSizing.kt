package app.mosaic.tasks.widget

/**
 * 桌面小组件按宿主分配尺寸自适应的纯函数，不依赖 Android 框架。
 *
 * 输入取自 [android.appwidget.AppWidgetManager] 选项里的 dp 值：
 * `OPTION_APPWIDGET_MIN/MAX_WIDTH` 与 `OPTION_APPWIDGET_MIN/MAX_HEIGHT`。
 * 输出可见任务行数、底部提示文案档位、是否显示提示行，以及根布局内边距档位，
 * 让 1 格到 3 格高度都能完整显示，不裁切内容。
 */
object TaskWidgetSizing {
    /** 小组件最多渲染的任务行数。 */
    const val MAX_ROWS = 3

    /** 高度低于该值时只显示 1 行。 */
    const val ONE_ROW_HEIGHT_LIMIT_DP = 120

    /** 高度低于该值时显示 2 行，否则显示 3 行。 */
    const val TWO_ROW_HEIGHT_LIMIT_DP = 170

    /** 宽度低于该值时使用短提示，否则使用完整提示。 */
    const val SHORT_HINT_WIDTH_LIMIT_DP = 200

    /** 低于该高度时不渲染底部提示行；当前最小合法高度 110dp 仍会显示。 */
    const val BOTTOM_HINT_HEIGHT_LIMIT_DP = 100

    /** 尺寸未知时的兜底宽度，按宽屏完整提示处理。 */
    const val DEFAULT_WIDTH_DP = 220

    /** 尺寸未知时的兜底高度，按 3 行处理。 */
    const val DEFAULT_HEIGHT_DP = 180

    /**
     * 一次渲染所需的尺寸决策。
     *
     * @property visibleRows 可见任务行数，取值 1..[MAX_ROWS]。
     * @property showBottomHint 是否渲染底部提示行。
     * @property shortHint 是否使用短提示「点按打开」。
     * @property horizontalPaddingDp 根布局左右内边距（dp）。
     * @property verticalPaddingDp 根布局上下内边距（dp）。
     */
    data class Sizing(
        val visibleRows: Int,
        val showBottomHint: Boolean,
        val shortHint: Boolean,
        val horizontalPaddingDp: Int,
        val verticalPaddingDp: Int,
    )

    /** 尺寸未知或直接渲染（预览、单元测试）时使用的默认档位：3 行、完整提示。 */
    val Default: Sizing = sizingFor(DEFAULT_WIDTH_DP, DEFAULT_HEIGHT_DP)

    /**
     * 按最小/最大尺寸计算渲染档位。
     *
     * 取 MIN 值作为当前可用尺寸（最保守），MIN 缺失时回退 MAX，两者都缺失时
     * 使用 [DEFAULT_WIDTH_DP]/[DEFAULT_HEIGHT_DP]，保证新添加组件也有确定的布局。
     */
    fun sizingFor(
        minWidthDp: Int,
        minHeightDp: Int,
        maxWidthDp: Int = 0,
        maxHeightDp: Int = 0,
    ): Sizing {
        val widthDp = firstPositive(minWidthDp, maxWidthDp, DEFAULT_WIDTH_DP)
        val heightDp = firstPositive(minHeightDp, maxHeightDp, DEFAULT_HEIGHT_DP)
        val rows = visibleRowsForHeight(heightDp)
        return Sizing(
            visibleRows = rows,
            showBottomHint = heightDp >= BOTTOM_HINT_HEIGHT_LIMIT_DP,
            shortHint = widthDp < SHORT_HINT_WIDTH_LIMIT_DP,
            horizontalPaddingDp = if (widthDp < SHORT_HINT_WIDTH_LIMIT_DP) 8 else 16,
            verticalPaddingDp = verticalPaddingForRows(rows),
        )
    }

    /** 高度档位：<120dp 1 行，<170dp 2 行，否则 3 行。 */
    fun visibleRowsForHeight(heightDp: Int): Int = when {
        heightDp < ONE_ROW_HEIGHT_LIMIT_DP -> 1
        heightDp < TWO_ROW_HEIGHT_LIMIT_DP -> 2
        else -> MAX_ROWS
    }

    /** 行数越少内边距越紧，给任务行和底部提示留出空间。 */
    fun verticalPaddingForRows(rows: Int): Int = when {
        rows <= 1 -> 8
        else -> 10
    }

    private fun firstPositive(vararg values: Int): Int =
        values.firstOrNull { it > 0 } ?: 0
}