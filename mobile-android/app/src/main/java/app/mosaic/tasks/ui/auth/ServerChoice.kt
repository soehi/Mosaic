package app.mosaic.tasks.ui.auth

import app.mosaic.tasks.core.config.ServerAddress
import app.mosaic.tasks.core.config.ServerConfiguration

/** 登录 / 配对页的服务器来源：内置正式服务器，或用户自填地址。 */
enum class ServerChoice { DEFAULT, OTHER }

/**
 * 「默认服务器 / 其他服务器」的判定与地址解析，纯函数，便于单测。
 *
 * 默认地址由调用方传入（客户端为 `BuildConfig.DEFAULT_SERVER_URL`），
 * 本对象不直接读 BuildConfig，避免测试依赖构建产物。
 */
object ServerChoices {
    /**
     * 首启、上次地址为空或规范化后等于默认地址时选默认；
     * 上次地址是其他合法地址时选「其他服务器」并保留该地址预填；
     * 无法解析的历史值按默认处理，避免把无效地址塞进输入框。
     */
    fun initial(lastServer: String?, defaultUrl: String): ServerChoice =
        if (isDefaultServer(lastServer, defaultUrl) || ServerAddress.normalize(lastServer) == null) {
            ServerChoice.DEFAULT
        } else {
            ServerChoice.OTHER
        }

    /**
     * 提交时的服务器地址：默认选项固定用内置地址，其他选项必须通过 [ServerAddress.normalize]。
     * 返回 null 表示地址无效，调用方应展示 `error_server_invalid` 且不得发起连接。
     */
    fun resolveAddress(
        choice: ServerChoice,
        typedAddress: String,
        defaultUrl: String,
    ): ServerConfiguration? = when (choice) {
        ServerChoice.DEFAULT -> ServerAddress.normalize(defaultUrl)
        ServerChoice.OTHER -> ServerAddress.normalize(typedAddress)
    }

    /** 规范化后与默认地址相同（忽略末尾斜杠、默认端口与大小写差异）。 */
    fun isDefaultServer(url: String?, defaultUrl: String): Boolean {
        val normalized = ServerAddress.normalize(url) ?: return false
        val default = ServerAddress.normalize(defaultUrl) ?: return false
        return normalized.baseUrl == default.baseUrl
    }
}
