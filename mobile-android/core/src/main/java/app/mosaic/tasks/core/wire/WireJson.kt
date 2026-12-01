package app.mosaic.tasks.core.wire

import kotlinx.serialization.json.Json

/**
 * 所有 `/v1` 调用共用的一份 JSON 配置，语义对齐 `mobile/src/Mosaic.Mobile.Wire/WireJson.cs`：
 * - 忽略未知字段：服务端新增字段不能破坏旧客户端；
 * - 未知枚举/空值按默认值处理；
 * - 输出包含默认值，便于 M2/M3 构造完整 payload。
 */
object WireJson {
    val json: Json = Json {
        ignoreUnknownKeys = true
        coerceInputValues = true
        explicitNulls = false
        encodeDefaults = true
        isLenient = false
    }
}
