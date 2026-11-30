using Android.App;
using Android.Content;
using Mosaic.Mobile.Core;
using Mosaic.Mobile.Core.Cards;

namespace Mosaic.Mobile.App.Widgets;

/// <summary>
/// The widget's only click sink. A circle tap for an open task schedules the
/// completion worker; a tap on the row body (or on an already completed task)
/// stays read-only so the title can never complete a task by accident.
/// </summary>
[BroadcastReceiver(Exported = false, Enabled = true)]
[IntentFilter(new[] { ActionTask })]
public sealed class WidgetActionReceiver : BroadcastReceiver
{
    public const string ActionTask = "app.mosaic.tasks.action.TASK";
    public const string ActionRefresh = "app.mosaic.tasks.action.REFRESH";
    public const string ExtraTaskId = "task_id";
    public const string ExtraAction = "action";
    public const string ExtraWidgetId = "widget_id";
    public const string ExtraReadOnly = "read_only";

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null)
        {
            return;
        }

        var appContext = context.ApplicationContext ?? context;
        if (intent.Action == ActionRefresh)
        {
            WidgetRefreshWorker.Enqueue(appContext);
            return;
        }

        if (intent.Action != ActionTask)
        {
            return;
        }

        if (intent.GetBooleanExtra(ExtraReadOnly, false)
            || !string.Equals(intent.GetStringExtra(ExtraAction), CardActionCodec.CompleteWire, StringComparison.Ordinal)
            || !Guid.TryParse(intent.GetStringExtra(ExtraTaskId), out var taskId))
        {
            WidgetRuntime.ShowToast(appContext, MobileKernel.RowHintMessage);
            return;
        }

        WidgetTaskActionWorker.Enqueue(appContext, taskId);
    }
}
