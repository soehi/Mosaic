using Android.App;
using Android.Content;
using Mosaic.Mobile.Core;

namespace Mosaic.Mobile.App.Widgets;

/// <summary>
/// The widget's only click sink. Task rows never enqueue or execute anything on
/// the phone: every task click shows <see cref="MobileKernel.ReadOnlyMessage"/>
/// and a refresh click only schedules the read-only pull.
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
            WidgetRuntime.RenderAll(appContext, MobileServices.Syncing());
            SyncScheduler.EnqueueNow(appContext);
            return;
        }

        if (intent.Action == ActionTask)
        {
            WidgetRuntime.ShowToast(appContext, MobileKernel.ReadOnlyMessage);
        }
    }
}
