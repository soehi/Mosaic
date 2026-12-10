package app.mosaic.tasks.core.network

import app.mosaic.tasks.core.wire.UpdateLatestDto
import kotlinx.coroutines.CancellationException
import java.util.concurrent.atomic.AtomicBoolean

/** 一次可展示的更新提示：远端版本名与下载页地址。 */
data class UpdatePrompt(
    val versionName: String,
    val downloadUrl: String,
)

/**
 * 客户端更新比较的纯逻辑，便于脱离网络单测。
 *
 * 规则对齐 N46 契约：
 * - `android.versionCode` 存在时只比较 code，严格大于当前安装包的 versionCode 才提示；
 * - `versionCode` 缺失时退回 `versionName` 的 major.minor.patch 数值比较；
 * - 任一侧 versionName 无法解析为三段数字（例如 `1.2`）时不提示；
 * - 下载地址统一为 `{server}/device/mobile.apk`，服务器地址末尾斜杠可有可无，
 *   scheme/端口/部署路径前缀原样保留。
 */
object UpdateCheck {
    fun evaluate(
        latest: UpdateLatestDto?,
        currentVersionCode: Int,
        currentVersionName: String,
        serverUrl: String,
    ): UpdatePrompt? {
        val android = latest?.android ?: return null
        val remoteVersion = android.version.trim()
        val newer = android.versionCode?.let { it > currentVersionCode }
            ?: isVersionNameNewer(remoteVersion, currentVersionName)
        if (newer != true) return null
        return UpdatePrompt(
            versionName = remoteVersion,
            downloadUrl = downloadUrl(serverUrl),
        )
    }

    /** `https://host`、`https://host/`、`http://host:5080/` 都得到 `{server}/device/mobile.apk`。 */
    fun downloadUrl(serverUrl: String): String =
        serverUrl.trim().trimEnd('/') + "/device/mobile.apk"

    /**
     * 按 major.minor.patch 数值比较 versionName。远端更高返回 true，相同或更低返回 false；
     * 任一侧无法解析返回 null。`0.5.0-debug` 这类构建后缀只在第一个 `-`/`+` 之前取三段数字。
     */
    fun isVersionNameNewer(remote: String, current: String): Boolean? {
        val remoteParts = parseVersionName(remote) ?: return null
        val currentParts = parseVersionName(current) ?: return null
        for (index in 0..2) {
            if (remoteParts[index] != currentParts[index]) {
                return remoteParts[index] > currentParts[index]
            }
        }
        return false
    }

    private fun parseVersionName(name: String): List<Int>? {
        val core = name.trim().substringBefore('-').substringBefore('+')
        val parts = core.split('.')
        if (parts.size != 3) return null
        return parts.map { part ->
            part.toIntOrNull()?.takeIf { it >= 0 } ?: return null
        }
    }
}

/**
 * 进程级更新检查器。[check] 第一次真正产生提示时把状态置为已提示，之后同一实例的调用都返回
 * null，从而保证「每个进程最多提示一次」；用户关闭对话框无需额外持久化标记。
 *
 * 网络连接失败、3 秒超时、非 200 与 JSON 解析失败都在这里被吞掉（[CancellationException]
 * 除外），调用方只会在确有新版本时拿到非 null 结果，因此启动流程不受影响。
 */
class UpdateChecker(
    private val currentVersionCode: Int,
    private val currentVersionName: String,
    private val fetch: suspend (serverUrl: String) -> UpdateLatestDto?,
) {
    private val promptShown = AtomicBoolean(false)

    suspend fun check(serverUrl: String): UpdatePrompt? {
        if (promptShown.get()) return null
        val latest = try {
            fetch(serverUrl)
        } catch (e: CancellationException) {
            throw e
        } catch (_: Throwable) {
            // 连接、超时、非 200、解析失败一律静默跳过。
            return null
        }
        val prompt = UpdateCheck.evaluate(
            latest = latest,
            currentVersionCode = currentVersionCode,
            currentVersionName = currentVersionName,
            serverUrl = serverUrl,
        ) ?: return null
        // 并发调用时只有一个能抢到提示资格；失败时说明别的调用已经展示过。
        return if (promptShown.compareAndSet(false, true)) prompt else null
    }
}
