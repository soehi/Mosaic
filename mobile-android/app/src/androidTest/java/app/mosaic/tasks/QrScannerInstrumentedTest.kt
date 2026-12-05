package app.mosaic.tasks

import android.graphics.Bitmap
import android.graphics.Color
import androidx.test.ext.junit.runners.AndroidJUnit4
import app.mosaic.tasks.core.config.PairingDeepLink
import app.mosaic.tasks.ui.pairing.QrCodeDecoder
import com.google.zxing.BarcodeFormat
import com.google.zxing.qrcode.QRCodeWriter
import org.junit.Assert.assertEquals
import org.junit.Test
import org.junit.runner.RunWith

/**
 * 扫码链路不依赖相机：用 ZXing 生成与桌面端同格式的二维码位图，
 * 走 [QrCodeDecoder] 与 [PairingDeepLink] 的生产路径。
 */
@RunWith(AndroidJUnit4::class)
class QrScannerInstrumentedTest {
    private val reference = "A".repeat(27) + "b_c-" + "D".repeat(12)

    @Test
    fun decodesDesktopPairingQrCode() {
        val uri = "https://mosaic.example.com/device/mobile/connect#$reference"
        val decoded = QrCodeDecoder.decodeBitmap(renderQr(uri))

        assertEquals(uri, decoded)
        val link = PairingDeepLink.parseLink(decoded)
        assertEquals(reference, link?.reference)
        assertEquals("https://mosaic.example.com", link?.serverUrl)
    }

    @Test
    fun decodesCustomSchemeQrCode() {
        val uri = "mosaic://pair?reference=$reference"
        val link = PairingDeepLink.parseLink(QrCodeDecoder.decodeBitmap(renderQr(uri)))

        assertEquals(reference, link?.reference)
        assertEquals(null, link?.serverUrl)
    }

    private fun renderQr(text: String, size: Int = 640): Bitmap {
        val matrix = QRCodeWriter().encode(text, BarcodeFormat.QR_CODE, size, size)
        val pixels = IntArray(size * size)
        for (y in 0 until size) {
            for (x in 0 until size) {
                pixels[y * size + x] = if (matrix.get(x, y)) Color.BLACK else Color.WHITE
            }
        }
        return Bitmap.createBitmap(pixels, size, size, Bitmap.Config.ARGB_8888)
    }
}
