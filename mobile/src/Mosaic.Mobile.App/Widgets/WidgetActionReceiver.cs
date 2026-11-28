using Android.App;
using Android.Content;
using Mosaic.Mobile.Core.Cards;
using Mosaic.Mobile.Core.Commands;

namespace Mosaic.Mobile.App.Widgets;

/// <summary>Commit intent before Finish; network runs only in the unique constrained worker.</summary>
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
        var pending = GoAsync()!;
        _ = Task.Run(async () =>
        {
            try
            {
                if (intent.Action != ActionTask || intent.GetBooleanExtra(ExtraReadOnly, false)
                    || !CardActionCodec.TryParse(intent.GetStringExtra(ExtraAction), out var action))
                {
                    return;
                }

                if (action == CardAction.Refresh)
                {
                    SyncScheduler.EnqueueNow(appContext);
                    return;
                }

                if (!Guid.TryParse(intent.GetStringExtra(ExtraTaskId), out var taskId)
                    || !CardActionCodec.TryParseTaskAction(action, out var taskAction))
                {
                    return;
                }

                var model = await MobileServices.Kernel.EnqueueTaskIntentAsync(taskId, taskAction, CancellationToken.None).ConfigureAwait(false);
                WidgetRuntime.ShowToast(appContext, model.Detail);
                SyncScheduler.EnqueueNow(appContext);
            }
            finally
            {
                pending.Finish();
            }
        });
    }
}
