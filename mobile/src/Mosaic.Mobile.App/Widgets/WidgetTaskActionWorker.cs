using Android.Content;
using AndroidX.Work;
using Mosaic.Mobile.Core.Cards;
using Mosaic.Mobile.Core.Commands;

namespace Mosaic.Mobile.App.Widgets;

/// <summary>Saves completion or archive locally before scheduling silent sync.</summary>
public sealed class WidgetTaskActionWorker(Context context, WorkerParameters parameters) : Worker(context, parameters)
{
    private const string UniqueWorkPrefix = "mosaic.widget.task.";
    private const string ExtraTaskId = "task_id";
    private const string ExtraDesiredCompletion = "desired_completion";

    internal static void Enqueue(Context context, Guid taskId, TaskAction action, string owner, bool? desiredCompletion = null, long renderVersion = 0)
    {
        var generation = renderVersion > 0 ? renderVersion : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var inputBuilder = new Data.Builder()
            .PutString(ExtraTaskId, taskId.ToString("D"))
            .PutLong(WidgetActionReceiver.ExtraIntentGeneration, generation)
            .PutString(WidgetActionReceiver.ExtraAction, action switch
            {
                TaskAction.Archive => CardActionCodec.ArchiveWire,
                TaskAction.ToggleComplete => CardActionCodec.ToggleCompleteWire,
                _ => CardActionCodec.CompleteWire,
            })
            .PutString(WidgetActionReceiver.ExtraOwner, owner);
        if (desiredCompletion is { } desired)
        {
            inputBuilder.PutBoolean(ExtraDesiredCompletion, desired);
        }

        var request = new OneTimeWorkRequest.Builder(typeof(WidgetTaskActionWorker)).SetInputData(inputBuilder.Build()).Build();
        var uniqueName = UniqueWorkPrefix + taskId.ToString("N") + "." + generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
        WorkManager.GetInstance(context).EnqueueUniqueWork(uniqueName, ExistingWorkPolicy.AppendOrReplace!, request);
    }

    public override Result DoWork()
    {
        if (!Guid.TryParse(InputData.GetString(ExtraTaskId), out var taskId))
        {
            return Result.InvokeFailure();
        }

        var action = InputData.GetString(WidgetActionReceiver.ExtraAction) ?? CardActionCodec.CompleteWire;
        var owner = InputData.GetString(WidgetActionReceiver.ExtraOwner);
        var taskAction = action == CardActionCodec.ToggleCompleteWire
            ? TaskAction.ToggleComplete
            : action == CardActionCodec.ArchiveWire ? TaskAction.Archive : TaskAction.Complete;
        var desiredCompletion = taskAction == TaskAction.ToggleComplete
            ? InputData.GetBoolean(ExtraDesiredCompletion, false) : (bool?)null;

        try
        {
            var result = WidgetRuntime.SaveTaskActionAsync(ApplicationContext, taskId, taskAction, owner, desiredCompletion,
                InputData.GetLong(WidgetActionReceiver.ExtraIntentGeneration, 0)).GetAwaiter().GetResult();
            if (result.IsSuccess)
            {
                SyncScheduler.EnqueueAfterTaskAction(ApplicationContext);
                return Result.InvokeSuccess();
            }

            return result.Outcome == CommandOutcome.NotReady && RunAttemptCount < 3
                ? Result.InvokeRetry() : Result.InvokeFailure();
        }
        catch (OperationCanceledException)
        {
            return Result.InvokeRetry();
        }
        catch (Exception)
        {
            return RunAttemptCount < 3 ? Result.InvokeRetry() : Result.InvokeFailure();
        }
    }
}
