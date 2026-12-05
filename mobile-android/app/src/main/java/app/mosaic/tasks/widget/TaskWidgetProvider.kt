package app.mosaic.tasks.widget

import android.app.PendingIntent
import android.appwidget.AppWidgetManager
import android.appwidget.AppWidgetProvider
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.util.Log
import android.view.View
import android.widget.RemoteViews
import app.mosaic.tasks.MainActivity
import app.mosaic.tasks.MosaicApplication
import app.mosaic.tasks.R
import app.mosaic.tasks.core.auth.SessionState
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull

/**
 * 桌面小组件：展示当前账号的未完成任务，点按打开应用。
 *
 * 每行的「完成」「归档」通过广播回到 [onReceive]，在 goAsync() + IO 协程里
 * 走与应用内相同的 TaskWriter，先落 Room 再入 outbox，随后刷新组件并触发一次同步。
 */
class TaskWidgetProvider : AppWidgetProvider() {
    companion object {
        /** 行内「完成」动作；携带 [EXTRA_TASK_KEY]。 */
        const val ACTION_COMPLETE = "app.mosaic.tasks.widget.ACTION_COMPLETE"

        /** 行内「归档」动作；携带 [EXTRA_TASK_KEY]。 */
        const val ACTION_ARCHIVE = "app.mosaic.tasks.widget.ACTION_ARCHIVE"

        /** 被操作任务的 key（payload.id）。 */
        const val EXTRA_TASK_KEY = "app.mosaic.tasks.widget.EXTRA_TASK_KEY"

        private const val TAG = "TaskWidget"
    }

    override fun onUpdate(
        context: Context,
        appWidgetManager: AppWidgetManager,
        appWidgetIds: IntArray,
    ) {
        val result = goAsync()
        CoroutineScope(SupervisorJob() + Dispatchers.IO).launch {
            try {
                val snapshot = TaskWidgets.snapshot(context)
                val views = TaskWidgets.render(context, snapshot)
                appWidgetIds.forEach { id -> appWidgetManager.updateAppWidget(id, views) }
            } catch (_: Throwable) {
                // 组件刷新失败不影响应用；下次同步、系统刷新或重新添加时重试。
            } finally {
                result.finish()
            }
        }
    }

    override fun onReceive(context: Context, intent: Intent) {
        val action = intent.action
        if (action != ACTION_COMPLETE && action != ACTION_ARCHIVE) {
            super.onReceive(context, intent)
            return
        }
        val taskKey = intent.getStringExtra(EXTRA_TASK_KEY)
        val result = goAsync()
        CoroutineScope(SupervisorJob() + Dispatchers.IO).launch {
            try {
                if (!taskKey.isNullOrBlank()) {
                    TaskWidgets.applyAction(context, taskKey, complete = action == ACTION_COMPLETE)
                }
            } catch (throwable: Throwable) {
                // 动作失败保留原状态，不崩溃；下次同步或系统刷新时纠正显示。
                Log.w(TAG, "widget action failed: $action", throwable)
            } finally {
                result.finish()
            }
        }
    }

    override fun onEnabled(context: Context) {
        TaskWidgets.refresh(context)
    }
}

internal object TaskWidgets {
    const val MAX_ROWS = 3
    private const val RESTORE_TIMEOUT_MS = 4_000L
    private const val TAG = "TaskWidget"

    data class Snapshot(
        val signedIn: Boolean,
        val pendingCount: Int,
        val titles: List<String>,
        val keys: List<String>,
    ) {
        companion object {
            fun empty(): Snapshot =
                Snapshot(signedIn = false, pendingCount = 0, titles = emptyList(), keys = emptyList())
        }
    }

    fun hasWidgets(context: Context): Boolean =
        AppWidgetManager.getInstance(context)
            .getAppWidgetIds(ComponentName(context, TaskWidgetProvider::class.java))
            .isNotEmpty()

    fun refresh(context: Context) {
        if (!hasWidgets(context)) return
        val appContext = context.applicationContext
        CoroutineScope(SupervisorJob() + Dispatchers.IO).launch {
            val manager = AppWidgetManager.getInstance(appContext)
            val ids = manager.getAppWidgetIds(ComponentName(appContext, TaskWidgetProvider::class.java))
            if (ids.isEmpty()) return@launch
            val snapshot = snapshot(appContext)
            val views = render(appContext, snapshot)
            ids.forEach { id -> manager.updateAppWidget(id, views) }
        }
    }

    suspend fun snapshot(context: Context): Snapshot {
        val container = (context.applicationContext as? MosaicApplication)?.container
            ?: return Snapshot.empty()
        val state = withTimeoutOrNull(RESTORE_TIMEOUT_MS) {
            container.session.state.first { it !is SessionState.Initializing }
        } ?: container.session.state.value
        val account = (state as? SessionState.Active)?.identity?.account
            ?: return Snapshot.empty()
        val repository = container.cacheFor(account).repository
        val count = runCatching { repository.countPending() }.getOrDefault(0)
        val pending = runCatching { repository.pending(MAX_ROWS) }.getOrDefault(emptyList())
        return Snapshot(
            signedIn = true,
            pendingCount = count,
            titles = pending.map { it.title },
            keys = pending.map { it.key },
        )
    }

    /**
     * 行内动作：与应用内 TaskWriter 相同路径写库并入队 outbox。
     * 写库后立即刷新组件；会话为 Active 时触发一次同步并记录结果。
     *
     * @return true 表示本次确实改动了任务（写库返回 true）；false 表示未登录、
     * 任务不存在或已是目标状态，属于幂等无变化，组件仍按库内真实状态刷新。
     */
    suspend fun applyAction(context: Context, taskKey: String, complete: Boolean): Boolean {
        val container = (context.applicationContext as? MosaicApplication)?.container ?: return false
        val state = withTimeoutOrNull(RESTORE_TIMEOUT_MS) {
            container.session.state.first { it !is SessionState.Initializing }
        } ?: container.session.state.value
        val account = (state as? SessionState.Active)?.identity?.account ?: return false
        val cache = container.cacheFor(account)

        val applied = runCatching {
            if (complete) cache.writer.setCompleted(taskKey, true) else cache.writer.setArchived(taskKey, true)
        }.onFailure { Log.w(TAG, "widget write failed: $taskKey", it) }.getOrNull() ?: return false

        // 先按库内状态刷新，行立即消失或更新。
        refresh(context)

        if (container.session.state.value is SessionState.Active) {
            val outcome = runCatching { cache.syncRunner.run() }
                .onFailure { Log.w(TAG, "widget sync failed", it) }
                .getOrNull()
            Log.i(TAG, "widget action $taskKey complete=$complete applied=$applied sync=$outcome")
            refresh(context)
        }
        return applied
    }

    fun render(context: Context, snapshot: Snapshot): RemoteViews {
        val views = RemoteViews(context.packageName, R.layout.task_widget)
        views.setOnClickPendingIntent(R.id.widget_root, openIntent(context))

        val rows = intArrayOf(R.id.widget_row_1, R.id.widget_row_2, R.id.widget_row_3)
        val completeButtons = intArrayOf(
            R.id.widget_complete_1,
            R.id.widget_complete_2,
            R.id.widget_complete_3,
        )
        val archiveButtons = intArrayOf(
            R.id.widget_archive_1,
            R.id.widget_archive_2,
            R.id.widget_archive_3,
        )
        if (!snapshot.signedIn) {
            views.setTextViewText(R.id.widget_count, context.getString(R.string.widget_signed_out_count))
            rows.forEach { views.setViewVisibility(it, View.GONE) }
            // 未登录不渲染任何动作按钮，避免点击落到空账号。
            completeButtons.forEach { views.setViewVisibility(it, View.GONE) }
            archiveButtons.forEach { views.setViewVisibility(it, View.GONE) }
            views.setTextViewText(R.id.widget_status, context.getString(R.string.widget_signed_out))
            return views
        }

        views.setTextViewText(
            R.id.widget_count,
            context.getString(R.string.widget_pending_count, snapshot.pendingCount),
        )
        rows.forEachIndexed { index, rowId ->
            val title = snapshot.titles.getOrNull(index)
            val key = snapshot.keys.getOrNull(index)
            if (title == null || key == null) {
                views.setViewVisibility(rowId, View.GONE)
                views.setViewVisibility(completeButtons[index], View.GONE)
                views.setViewVisibility(archiveButtons[index], View.GONE)
            } else {
                views.setViewVisibility(rowId, View.VISIBLE)
                views.setViewVisibility(completeButtons[index], View.VISIBLE)
                views.setViewVisibility(archiveButtons[index], View.VISIBLE)
                setRowText(views, index, title)
                views.setOnClickPendingIntent(
                    completeButtons[index],
                    actionIntent(context, TaskWidgetProvider.ACTION_COMPLETE, index, key),
                )
                views.setOnClickPendingIntent(
                    archiveButtons[index],
                    actionIntent(context, TaskWidgetProvider.ACTION_ARCHIVE, index, key),
                )
            }
        }
        views.setTextViewText(
            R.id.widget_status,
            context.getString(
                if (snapshot.pendingCount == 0) R.string.widget_empty else R.string.widget_open_hint,
            ),
        )
        return views
    }

    private val TASK_TEXT_IDS = intArrayOf(R.id.widget_task_1, R.id.widget_task_2, R.id.widget_task_3)

    private fun setRowText(views: RemoteViews, index: Int, title: String) {
        views.setTextViewText(TASK_TEXT_IDS[index], title)
    }

    private fun actionIntent(
        context: Context,
        action: String,
        index: Int,
        taskKey: String,
    ): PendingIntent {
        val intent = Intent(context, TaskWidgetProvider::class.java).apply {
            this.action = action
            putExtra(TaskWidgetProvider.EXTRA_TASK_KEY, taskKey)
        }
        val requestCode = 100 + index * 2 + if (action == TaskWidgetProvider.ACTION_COMPLETE) 0 else 1
        return PendingIntent.getBroadcast(
            context,
            requestCode,
            intent,
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
    }

    private fun openIntent(context: Context): PendingIntent {
        val intent = Intent(context, MainActivity::class.java).apply {
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP)
        }
        return PendingIntent.getActivity(
            context,
            0,
            intent,
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
    }
}
