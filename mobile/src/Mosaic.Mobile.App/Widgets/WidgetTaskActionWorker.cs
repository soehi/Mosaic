using Android.Content;
using AndroidX.Work;
using Mosaic.Mobile.Core.Commands;

namespace Mosaic.Mobile.App.Widgets;

/// <summary>
/// Completes one task from the widget circle. The broadcast only schedules this
/// worker; the worker saves and redraws locally before scheduling silent sync.
/// </summary>
public sealed class WidgetTaskActionWorker(Context context, WorkerParameters parameters) : Worker(context, parameters)
{
    private const string UniqueWorkPrefix = "mosaic.widget.task.";
    private const string ExtraTaskId = "task_id";

    internal static void Enqueue(Context context, Guid taskId)
    {
        var request = new OneTimeWorkRequest.Builder(typeof(WidgetTaskActionWorker))
            .SetInputData(new Data.Builder().PutString(ExtraTaskId, taskId.ToString("D")).Build())
            .Build();
        WorkManager.GetInstance(context).EnqueueUniqueWork(
            UniqueWorkPrefix + taskId.ToString("N"), ExistingWorkPolicy.Replace!, request);
    }

    public override Result DoWork()
    {
        if (!Guid.TryParse(InputData.GetString(ExtraTaskId), out var taskId))
        {
            return Result.InvokeFailure();
        }

        try
        {
            var result = WidgetRuntime.SaveCompletionAsync(ApplicationContext, taskId).GetAwaiter().GetResult();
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
