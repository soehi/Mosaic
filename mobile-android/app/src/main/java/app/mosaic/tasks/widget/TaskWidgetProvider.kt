package app.mosaic.tasks.widget

import android.app.PendingIntent
import android.appwidget.AppWidgetManager
import android.appwidget.AppWidgetProvider
import android.content.ComponentName
import android.content.Context
import android.content.Intent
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

/** 桌面小组件：展示当前账号的未完成任务，点按打开应用。 */
class TaskWidgetProvider : AppWidgetProvider() {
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

    override fun onEnabled(context: Context) {
        TaskWidgets.refresh(context)
    }
}

internal object TaskWidgets {
    const val MAX_ROWS = 3
    private const val RESTORE_TIMEOUT_MS = 4_000L

    data class Snapshot(
        val signedIn: Boolean,
        val pendingCount: Int,
        val titles: List<String>,
    )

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
            ?: return Snapshot(signedIn = false, pendingCount = 0, titles = emptyList())
        val state = withTimeoutOrNull(RESTORE_TIMEOUT_MS) {
            container.session.state.first { it !is SessionState.Initializing }
        } ?: container.session.state.value
        val account = (state as? SessionState.Active)?.identity?.account
            ?: return Snapshot(signedIn = false, pendingCount = 0, titles = emptyList())
        val repository = container.cacheFor(account).repository
        val count = runCatching { repository.countPending() }.getOrDefault(0)
        val titles = runCatching {
            repository.pending(MAX_ROWS).map { it.title }
        }.getOrDefault(emptyList())
        return Snapshot(signedIn = true, pendingCount = count, titles = titles)
    }

    fun render(context: Context, snapshot: Snapshot): RemoteViews {
        val views = RemoteViews(context.packageName, R.layout.task_widget)
        views.setOnClickPendingIntent(R.id.widget_root, openIntent(context))

        val rows = intArrayOf(R.id.widget_task_1, R.id.widget_task_2, R.id.widget_task_3)
        if (!snapshot.signedIn) {
            views.setTextViewText(R.id.widget_count, context.getString(R.string.widget_signed_out_count))
            rows.forEach { views.setViewVisibility(it, View.GONE) }
            views.setTextViewText(R.id.widget_status, context.getString(R.string.widget_signed_out))
            return views
        }

        views.setTextViewText(
            R.id.widget_count,
            context.getString(R.string.widget_pending_count, snapshot.pendingCount),
        )
        rows.forEachIndexed { index, id ->
            val title = snapshot.titles.getOrNull(index)
            if (title == null) {
                views.setViewVisibility(id, View.GONE)
            } else {
                views.setViewVisibility(id, View.VISIBLE)
                views.setTextViewText(id, title)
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
