package app.mosaic.tasks.core.auth

import android.content.Context
import android.os.Build
import java.util.UUID

/**
 * 设备身份：deviceId 是 v2 同步的幂等键组成，首次启动生成 UUID 后持久化；
 * 标签只用于用户识别设备，不参与鉴权。
 */
class DeviceIdentity(context: Context, val appVersion: String) {
    private val prefs = context.applicationContext
        .getSharedPreferences("mosaic.device.v1", Context.MODE_PRIVATE)

    val deviceId: String
        get() = synchronized(lock) {
            prefs.getString(KEY_DEVICE_ID, null)
                ?: UUID.randomUUID().toString().also { generated ->
                    prefs.edit().putString(KEY_DEVICE_ID, generated).apply()
                }
        }

    val deviceLabel: String
        get() = (Build.MODEL ?: "").trim().takeIf { it.isNotEmpty() } ?: "Android"

    val platform: String
        get() = "android"

    companion object {
        private const val KEY_DEVICE_ID = "deviceId"
        private val lock = Any()
    }
}
