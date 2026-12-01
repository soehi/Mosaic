using Android.App;
using Android.Content;
using Android.OS;
using Mosaic.Mobile.Core.Cards;

namespace Mosaic.Mobile.App.Widgets;

/// <summary>Routes Launcher clicks to the owning widget or schedules a local task write.</summary>
[BroadcastReceiver(Exported = false, Enabled = true)]
[IntentFilter(new[] { ActionTask })]
public sealed class WidgetActionReceiver : BroadcastReceiver
{
    public const string ActionTask = "app.mosaic.tasks.action.TASK";
    public const string ActionRefresh = "app.mosaic.tasks.action.REFRESH";
    public const string ActionCollapse = "app.mosaic.tasks.action.COLLAPSE";
    public const string ActionToggleArchived = "app.mosaic.tasks.action.TOGGLE_ARCHIVED";
    public const string ExtraTaskId = "task_id";
    public const string ExtraAction = "action";
    public const string ExtraWidgetId = "widget_id";
    public const string ExtraOwner = "owner";
    public const string ExtraDesiredCompletion = "desired_completion";
    public const string ExtraIntentGeneration = "intent_generation";
    public const string DetailAction = "detail";

    // Launcher sends two independent click broadcasts. Match them by instance,
    // owner and task on the application's main thread.
    private const long DoubleTapWindowMs = 450;
    private static readonly Dictionary<int, (string Owner, Guid TaskId, long Time)> LastTaps = new();

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null) return;

        var appContext = context.ApplicationContext ?? context;
        var widgetId = intent.GetIntExtra(ExtraWidgetId, -1);
        if (intent.Action == ActionRefresh)
        {
            ForgetWidget(widgetId);
            WidgetRefreshWorker.Enqueue(appContext);
            return;
        }

        if (intent.Action == ActionCollapse)
        {
            ForgetWidget(widgetId);
            WidgetRuntime.CollapseTask(appContext, widgetId);
            return;
        }

        if (intent.Action == ActionToggleArchived)
        {
            ForgetWidget(widgetId);
            WidgetRuntime.ToggleArchived(appContext, widgetId);
            return;
        }

        var owner = intent.GetStringExtra(ExtraOwner);
        if (intent.Action != ActionTask || widgetId < 0 || string.IsNullOrEmpty(owner)
            || !Guid.TryParse(intent.GetStringExtra(ExtraTaskId), out var taskId))
        {
            return;
        }

        var action = intent.GetStringExtra(ExtraAction);
        bool? desiredCompletion = intent.HasExtra(ExtraDesiredCompletion)
            ? intent.GetBooleanExtra(ExtraDesiredCompletion, false) : null;
        if (action == DetailAction)
        {
            var now = SystemClock.UptimeMillis();
            if (LastTaps.Remove(widgetId, out var firstTap) && firstTap.Owner == owner
                && firstTap.TaskId == taskId && now - firstTap.Time <= DoubleTapWindowMs)
            {
                _ = ExpandAsync(appContext, widgetId, owner, taskId, GoAsync());
            }
            else
            {
                LastTaps[widgetId] = (owner, taskId, now);
            }
            return;
        }

        if (CardActionCodec.TryParseTaskAction(action, out var taskAction))
        {
            if (taskAction == TaskAction.Archive) ForgetWidget(widgetId);
            var renderVersion = intent.GetLongExtra(ExtraIntentGeneration, 0);
            WidgetTaskActionWorker.Enqueue(appContext, taskId, taskAction, owner, desiredCompletion, renderVersion);
        }
    }

    internal static void ForgetWidget(int id) => LastTaps.Remove(id);

    private static async Task ExpandAsync(Context context, int id, string owner, Guid taskId, PendingResult? pending)
    {
        try
        {
            await Task.Run(() => WidgetRuntime.ExpandTaskAsync(context, id, owner, taskId)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Android.Util.Log.Warn(WidgetDiagnostics.Tag, "Unable to open widget task details: " + exception.GetType().Name);
        }
        finally
        {
            pending?.Finish();
        }
    }
}
