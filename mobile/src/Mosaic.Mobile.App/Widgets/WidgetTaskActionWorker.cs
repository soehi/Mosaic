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

    internal static void Enqueue(Context context, Guid taskId, TaskAction action, string owner)
    {
        var input = new Data.Builder()
            .PutString(ExtraTaskId, taskId.ToString("D"))
            .PutString(WidgetActionReceiver.ExtraAction, action == TaskAction.Archive ? CardActionCodec.ArchiveWire : CardActionCodec.CompleteWire)
            .PutString(WidgetActionReceiver.ExtraOwner, owner)
            .Build();
        var request = new OneTimeWorkRequest.Builder(typeof(WidgetTaskActionWorker)).SetInputData(input).Build();
        WorkManager.GetInstance(context).EnqueueUniqueWork(
            UniqueWorkPrefix + taskId.ToString("N"), ExistingWorkPolicy.AppendOrReplace!, request);
    }

    public override Result DoWork()
    {
        if (!Guid.TryParse(InputData.GetString(ExtraTaskId), out var taskId))
        {
            return Result.InvokeFailure();
        }

        // Work scheduled by 0.3.10 only contains the task ID and always means complete.
        var action = InputData.GetString(WidgetActionReceiver.ExtraAction) ?? CardActionCodec.CompleteWire;
        var owner = InputData.GetString(WidgetActionReceiver.ExtraOwner);
        if (!CardActionCodec.TryParse(action, out var cardAction) || !CardActionCodec.TryParseTaskAction(cardAction, out var taskAction))
        {
            return Result.InvokeFailure();
        }

        try
        {
            var result = WidgetRuntime.SaveTaskActionAsync(ApplicationContext, taskId, taskAction, owner).GetAwaiter().GetResult();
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
