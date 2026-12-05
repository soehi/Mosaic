package app.mosaic.tasks.ui.pairing

import android.Manifest
import android.content.Context
import android.content.pm.PackageManager
import android.graphics.Bitmap
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.camera.core.CameraSelector
import androidx.camera.core.ImageAnalysis
import androidx.camera.core.ImageProxy
import androidx.camera.core.Preview
import androidx.camera.lifecycle.ProcessCameraProvider
import androidx.camera.view.PreviewView
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.Close
import androidx.compose.material3.Button
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import androidx.core.content.ContextCompat
import androidx.lifecycle.compose.LocalLifecycleOwner
import app.mosaic.tasks.R
import com.google.zxing.BinaryBitmap
import com.google.zxing.ChecksumException
import com.google.zxing.FormatException
import com.google.zxing.NotFoundException
import com.google.zxing.PlanarYUVLuminanceSource
import com.google.zxing.common.HybridBinarizer
import com.google.zxing.qrcode.QRCodeReader
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.coroutines.resume
import kotlinx.coroutines.suspendCancellableCoroutine

/**
 * 应用内扫码：桌面配对窗口的二维码内容为
 * `https://<origin>/device/mobile/connect#<43 位 reference>`。
 *
 * 不依赖系统相机与 App Link 校验：CameraX 取预览帧，ZXing 在 Y 平面直接解码，
 * 结果交给 [PairingViewModel.onScanned] 解析并立即发起 claim。
 */
@Composable
fun QrScannerDialog(
    onDismiss: () -> Unit,
    onScanned: (String) -> Unit,
) {
    val context = LocalContext.current
    var granted by remember {
        mutableStateOf(
            ContextCompat.checkSelfPermission(context, Manifest.permission.CAMERA) ==
                PackageManager.PERMISSION_GRANTED,
        )
    }
    var cameraFailed by remember { mutableStateOf(false) }
    val permissionLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.RequestPermission(),
    ) { result -> granted = result }

    LaunchedEffect(Unit) {
        if (!granted) permissionLauncher.launch(Manifest.permission.CAMERA)
    }

    Dialog(
        onDismissRequest = onDismiss,
        properties = DialogProperties(usePlatformDefaultWidth = false),
    ) {
        Surface(modifier = Modifier.fillMaxSize(), color = Color.Black) {
            Box(modifier = Modifier.fillMaxSize()) {
                if (granted && !cameraFailed) {
                    CameraScanner(
                        onScanned = onScanned,
                        onUnavailable = { cameraFailed = true },
                    )
                }

                Column(
                    modifier = Modifier
                        .fillMaxSize()
                        .padding(horizontal = 24.dp, vertical = 16.dp),
                    horizontalAlignment = Alignment.CenterHorizontally,
                ) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Text(
                            text = stringResource(R.string.pairing_scan_title),
                            style = MaterialTheme.typography.titleLarge,
                            color = Color.White,
                            modifier = Modifier.weight(1f),
                        )
                        IconButton(onClick = onDismiss) {
                            Icon(
                                imageVector = Icons.Outlined.Close,
                                contentDescription = stringResource(R.string.action_close),
                                tint = Color.White,
                            )
                        }
                    }

                    Spacer(Modifier.height(24.dp))
                    Box(
                        modifier = Modifier
                            .size(260.dp)
                            .border(3.dp, Color.White, RoundedCornerShape(24.dp)),
                    )
                    Spacer(Modifier.height(24.dp))

                    when {
                        !granted -> {
                            Text(
                                text = stringResource(R.string.pairing_scan_permission),
                                color = Color.White,
                                textAlign = TextAlign.Center,
                                style = MaterialTheme.typography.bodyMedium,
                            )
                            Spacer(Modifier.height(16.dp))
                            Button(onClick = { permissionLauncher.launch(Manifest.permission.CAMERA) }) {
                                Text(stringResource(R.string.pairing_scan_permission_action))
                            }
                        }

                        cameraFailed -> {
                            Text(
                                text = stringResource(R.string.pairing_scan_unavailable),
                                color = Color.White,
                                textAlign = TextAlign.Center,
                                style = MaterialTheme.typography.bodyMedium,
                            )
                        }

                        else -> {
                            Text(
                                text = stringResource(R.string.pairing_scan_hint),
                                color = Color.White,
                                textAlign = TextAlign.Center,
                                style = MaterialTheme.typography.bodyMedium,
                            )
                        }
                    }
                    Spacer(Modifier.weight(1f))
                }
            }
        }
    }
}

@Composable
private fun CameraScanner(
    onScanned: (String) -> Unit,
    onUnavailable: () -> Unit,
) {
    val context = LocalContext.current
    val lifecycleOwner = LocalLifecycleOwner.current
    val previewView = remember {
        PreviewView(context).apply { scaleType = PreviewView.ScaleType.FILL_CENTER }
    }
    val executor = remember { Executors.newSingleThreadExecutor() }
    DisposableEffect(Unit) {
        onDispose { executor.shutdown() }
    }

    LaunchedEffect(Unit) {
        val provider = awaitCameraProvider(context)
        if (provider == null) {
            onUnavailable()
            return@LaunchedEffect
        }
        val mainExecutor = ContextCompat.getMainExecutor(context)
        val analysis = ImageAnalysis.Builder()
            .setBackpressureStrategy(ImageAnalysis.STRATEGY_KEEP_ONLY_LATEST)
            .build()
        analysis.setAnalyzer(executor, QrFrameAnalyzer { value -> mainExecutor.execute { onScanned(value) } })
        val preview = Preview.Builder().build().apply {
            setSurfaceProvider(previewView.surfaceProvider)
        }
        try {
            provider.unbindAll()
            provider.bindToLifecycle(
                lifecycleOwner,
                CameraSelector.DEFAULT_BACK_CAMERA,
                preview,
                analysis,
            )
        } catch (e: Exception) {
            onUnavailable()
        }
    }

    AndroidView(factory = { previewView }, modifier = Modifier.fillMaxSize())
}

private suspend fun awaitCameraProvider(context: Context): ProcessCameraProvider? {
    val future = ProcessCameraProvider.getInstance(context)
    return suspendCancellableCoroutine { continuation ->
        future.addListener(
            {
                val provider = runCatching { future.get() }.getOrNull()
                if (continuation.isActive) continuation.resume(provider)
            },
            ContextCompat.getMainExecutor(context),
        )
        continuation.invokeOnCancellation { future.cancel(false) }
    }
}

/** 从 CameraX 的 Y 平面取亮度并按旋转角摆正，再交给 ZXing 解码。 */
internal class QrFrameAnalyzer(private val onQr: (String) -> Unit) : ImageAnalysis.Analyzer {
    private val handled = AtomicBoolean(false)

    override fun analyze(image: ImageProxy) {
        try {
            if (handled.get()) return
            val plane = image.planes.firstOrNull() ?: return
            val width = image.width
            val height = image.height
            if (width <= 0 || height <= 0) return
            val rowStride = plane.rowStride
            val buffer = plane.buffer
            buffer.rewind()
            val luminance = ByteArray(width * height)
            val row = ByteArray(rowStride)
            for (y in 0 until height) {
                val toRead = minOf(rowStride, buffer.remaining())
                if (toRead < width) return
                buffer.get(row, 0, toRead)
                System.arraycopy(row, 0, luminance, y * width, width)
            }
            val frame = rotate(luminance, width, height, image.imageInfo.rotationDegrees) ?: return
            val text = QrCodeDecoder.decodeLuminance(frame.data, frame.width, frame.height) ?: return
            if (handled.compareAndSet(false, true)) onQr(text)
        } finally {
            image.close()
        }
    }
}

internal object QrCodeDecoder {
    /** 二维码在图像中通常只占一部分，ZXing 会自行定位三个定位图案。 */
    fun decodeLuminance(data: ByteArray, width: Int, height: Int): String? {
        if (width <= 0 || height <= 0 || data.size < width * height) return null
        val source = PlanarYUVLuminanceSource(data, width, height, 0, 0, width, height, false)
        val bitmap = BinaryBitmap(HybridBinarizer(source))
        return try {
            QRCodeReader().decode(bitmap).text
        } catch (e: NotFoundException) {
            null
        } catch (e: ChecksumException) {
            null
        } catch (e: FormatException) {
            null
        }
    }

    /** 供仪器测试把生成的二维码位图走同一条解码路径。 */
    fun decodeBitmap(bitmap: Bitmap): String? {
        val width = bitmap.width
        val height = bitmap.height
        if (width <= 0 || height <= 0) return null
        val pixels = IntArray(width * height)
        bitmap.getPixels(pixels, 0, width, 0, 0, width, height)
        val luminance = ByteArray(width * height)
        for (index in pixels.indices) {
            val pixel = pixels[index]
            val r = (pixel shr 16) and 0xFF
            val g = (pixel shr 8) and 0xFF
            val b = pixel and 0xFF
            luminance[index] = ((r * 299 + g * 587 + b * 114) / 1000).toByte()
        }
        return decodeLuminance(luminance, width, height)
    }
}

private data class LuminanceFrame(val data: ByteArray, val width: Int, val height: Int)

private fun rotate(data: ByteArray, width: Int, height: Int, degrees: Int): LuminanceFrame? =
    when (((degrees % 360) + 360) % 360) {
        0 -> LuminanceFrame(data, width, height)
        90 -> {
            val out = ByteArray(data.size)
            var index = 0
            for (x in 0 until width) {
                for (y in height - 1 downTo 0) {
                    out[index++] = data[y * width + x]
                }
            }
            LuminanceFrame(out, height, width)
        }

        180 -> {
            val out = ByteArray(data.size)
            for (index in data.indices) {
                out[index] = data[data.size - 1 - index]
            }
            LuminanceFrame(out, width, height)
        }

        270 -> {
            val out = ByteArray(data.size)
            var index = 0
            for (x in width - 1 downTo 0) {
                for (y in 0 until height) {
                    out[index++] = data[y * width + x]
                }
            }
            LuminanceFrame(out, height, width)
        }

        else -> null
    }
