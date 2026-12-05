package app.mosaic.tasks.ui

import androidx.compose.animation.ContentTransform
import androidx.compose.animation.EnterTransition
import androidx.compose.animation.ExitTransition
import androidx.compose.animation.core.FiniteAnimationSpec
import androidx.compose.animation.core.SeekableTransitionState
import androidx.compose.animation.core.Transition
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.rememberTransition
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.material3.MaterialTheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.platform.LocalLayoutDirection
import androidx.compose.ui.unit.LayoutDirection
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

/**
 * 基于 [MaterialTheme.motionScheme] 的空间/淡入淡出规范。
 * 位移取 spatialSpec，透明度取 effectsSpec，时长与曲线均不硬编码。
 */
object MosaicMotion {
    @Composable
    fun <T> spatialSpec(): FiniteAnimationSpec<T> = MaterialTheme.motionScheme.defaultSpatialSpec()

    @Composable
    fun <T> effectsSpec(): FiniteAnimationSpec<T> = MaterialTheme.motionScheme.fastEffectsSpec()

    @Composable
    fun fadeInSpec(): EnterTransition = fadeIn(animationSpec = effectsSpec())

    @Composable
    fun fadeOutSpec(): ExitTransition = fadeOut(animationSpec = effectsSpec())

    @Composable
    fun fadeTransform(): ContentTransform = fadeInSpec() togetherWith fadeOutSpec()
}

/**
 * 可由返回手势驱动的“列表↔详情”共享轴水平转场。
 *
 * - [detailOpen] 为外部状态（`openTaskKey != null`）；手势只驱动 fraction，提交时才翻转外部状态。
 * - 生产手势路径统一走 [drivePredictiveBack]（普通返回在低版本给出空 flow，collect 正常结束即提交）。
 * - 手势取消按 Expressive 回弹把 fraction 收回，外部状态不变。
 * - RTL 下方向取反；系统动画缩放为 0 时 spec 由 Compose 缩短，seek 仍是确定性的，不会卡死。
 *
 * 渲染用单层容器 + 位移/透明度，避免 AnimatedContent 在 seek 过程中重建退出页的
 * ViewModel（`key = openTaskKey` 只在真正提交时变化）。
 */
@Composable
fun rememberAxisTransition(
    detailOpen: Boolean,
): AxisTransitionController {
    val scope = rememberCoroutineScope()
    // 初始态按当前 detailOpen 恢复：进程重建时详情页直接落在稳定态，不重放进入动画。
    val controller = remember { AxisTransitionController(detailOpen) }
    controller.scope = scope
    controller.detailOpen = detailOpen
    LaunchedEffect(detailOpen) {
        if (controller.seek.currentState != detailOpen) {
            controller.seek.animateTo(targetState = detailOpen)
            controller.seek.snapTo(detailOpen)
        }
    }
    return controller
}

class AxisTransitionController(initialOpen: Boolean) {
    internal var detailOpen: Boolean = initialOpen
    internal var scope: CoroutineScope? = null

    internal val seek = SeekableTransitionState(initialOpen)

    /** 手势推进（0..1）。仅驱动 fraction，不提交外部状态。 */
    suspend fun seekTo(fraction: Float) {
        if (!detailOpen) return
        seek.seekTo(fraction.coerceIn(0f, 1f), targetState = false)
    }

    /** 非手势触发（如工具栏返回按钮）：在组合作用域内播完转场再翻转外部状态。 */
    fun commit(onCommit: () -> Unit) {
        val scope = scope ?: return
        scope.launch {
            seek.animateTo(targetState = false)
            onCommit()
        }
    }

    /**
     * 生产预测返回路径：progress 0→中途→1 提交；用户取消（CancellationException）按回弹收回。
     * 提取为独立方法，便于 instrumentation 直接驱动 0→中途→取消/提交。
     */
    suspend fun drivePredictiveBack(progress: Flow<Float>, onCommit: () -> Unit) {
        try {
            progress.collect { fraction -> seekTo(fraction) }
            seek.animateTo(targetState = false)
            onCommit()
        } catch (cancelled: CancellationException) {
            // 取消后协程已处于取消态，需 NonCancellable 才能播完回弹。
            withContext(NonCancellable) { seek.animateTo(targetState = detailOpen) }
            throw cancelled
        }
    }
}

/** 双页面（列表/详情）共享轴水平转场容器；各层按“自身目标值”绘制，不做 isAnimating 强制。 */
@Composable
fun AxisTransitionHost(
    controller: AxisTransitionController,
    list: @Composable () -> Unit,
    detail: @Composable () -> Unit,
) {
    val transition: Transition<Boolean> = rememberTransition(controller.seek, label = "taskDetailAxis")
    val isRtl = LocalLayoutDirection.current == LayoutDirection.Rtl

    // 列表：详情打开时整体左移（RTL 右移）并淡出；关闭时回到原位、完全可见。
    val listX = transition.animateFloat(
        transitionSpec = { MaterialTheme.motionScheme.defaultSpatialSpec() },
        label = "listX",
    ) { open -> if (open) (if (isRtl) 1f else -1f) else 0f }
    val listAlpha = transition.animateFloat(
        transitionSpec = { MaterialTheme.motionScheme.fastEffectsSpec() },
        label = "listAlpha",
    ) { open -> if (open) 0f else 1f }
    // 详情：打开时在位、完全可见；关闭时滑向右侧（RTL 左侧）并淡出。
    val detailX = transition.animateFloat(
        transitionSpec = { MaterialTheme.motionScheme.defaultSpatialSpec() },
        label = "detailX",
    ) { open -> if (open) 0f else (if (isRtl) -1f else 1f) }
    val detailAlpha = transition.animateFloat(
        transitionSpec = { MaterialTheme.motionScheme.fastEffectsSpec() },
        label = "detailAlpha",
    ) { open -> if (open) 1f else 0f }

    val showDetail = controller.detailOpen || transition.currentState || transition.targetState
    Box(
        modifier = Modifier
            .fillMaxSize()
            .graphicsLayer {
                translationX = listX.value * size.width
                alpha = listAlpha.value
            },
    ) {
        list()
    }
    if (showDetail) {
        Box(
            modifier = Modifier
                .fillMaxSize()
                .graphicsLayer {
                    translationX = detailX.value * size.width
                    alpha = detailAlpha.value
                },
        ) {
            detail()
        }
    }
}
