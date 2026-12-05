package app.mosaic.tasks.ui.tasks

import android.content.Context
import app.mosaic.tasks.core.auth.SessionAccount
import java.io.File
import java.security.MessageDigest

/**
 * 已下载附件的按账号缓存目录。
 *
 * 目录摘要与 [app.mosaic.tasks.core.data.AttachmentService] 的下载缓存完全一致
 * （`serverUrl` NUL `userId` 的 SHA-256），因此清理这里会连同 `.part` 临时文件一起删除，
 * 而不会碰其他账号的目录。两者算法一旦漂移，下载会落在清理范围之外；
 * `LocalDataSettingsInstrumentedTest` 用一次真实下载校验该约束。
 */
object AttachmentDownloads {
    data class Outcome(
        val deletedFiles: Int,
        val failedPaths: List<String>,
    ) {
        val complete: Boolean get() = failedPaths.isEmpty()
    }

    fun accountDirectory(context: Context, account: SessionAccount): File {
        val digest = MessageDigest.getInstance("SHA-256")
            .digest("${account.serverUrl}\u0000${account.userId}".toByteArray(Charsets.UTF_8))
        val key = digest.joinToString("") { "%02x".format(it) }
        return File(context.cacheDir, "attachments/$key")
    }

    /**
     * 删除该账号的全部已下载附件（含下载中的 `.part`）。删除失败不抛出，
     * 逐条记录绝对路径交给调用方展示，避免静默留下旧文件。
     */
    fun clear(context: Context, account: SessionAccount): Outcome {
        val root = accountDirectory(context, account)
        if (!root.exists()) return Outcome(0, emptyList())
        var deletedFiles = 0
        val failedPaths = mutableListOf<String>()

        fun deleteTree(node: File) {
            if (node.isDirectory) node.listFiles()?.forEach(::deleteTree)
            val wasFile = node.isFile
            if (node.delete()) {
                if (wasFile) deletedFiles++
            } else if (node.exists()) {
                failedPaths += node.absolutePath
            }
        }

        deleteTree(root)
        return Outcome(deletedFiles, failedPaths.toList())
    }
}