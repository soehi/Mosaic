using Android.Content;
using AndroidX.Work;
using Mosaic.Mobile.Core;
using Mosaic.Mobile.Core.Cards;
using Mosaic.Mobile.Core.Commands;

namespace Mosaic.Mobile.App.Widgets;

/// <summary>Saves completion or archive locally before scheduling silent sync.</summary>
public sealed class WidgetTaskActionWorker(Context context, WorkerParameters parameters) : Worker(context, parameters)
{
    private const string UniqueWorkPrefix = "mosaic.widget.task.";
    private const string ExtraTaskId = "task_id";
    private const string ExtraDesiredCompletion = "desired_completion";
    private const string ExtraAttachmentId = "attachment_id";

    internal static void Enqueue(Context context, Guid taskId, TaskAction action, string owner, bool? desiredCompletion = null)
    {
        var inputBuilder = new Data.Builder()
            .PutString(ExtraTaskId, taskId.ToString("D"))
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
        var uniqueName = UniqueWorkPrefix + owner + "." + taskId.ToString("N");
        WorkManager.GetInstance(context).EnqueueUniqueWork(uniqueName, ExistingWorkPolicy.AppendOrReplace!, request);
    }

    /// <summary>
    /// Queues a read-only attachment download. It runs off the Launcher's broadcast
    /// budget so a slow link cannot trip the widget's ANR window. The widget id and task
    /// key are carried along so the worker can report progress in that widget's detail.
    /// </summary>
    internal static void EnqueueAttachmentDownload(Context context, int widgetId, Guid? taskId, string attachmentId, string owner)
    {
        var inputBuilder = new Data.Builder()
            .PutInt(WidgetActionReceiver.ExtraWidgetId, widgetId)
            .PutString(ExtraAttachmentId, attachmentId)
            .PutString(WidgetActionReceiver.ExtraOwner, owner);
        if (taskId is { } taskKey)
        {
            inputBuilder.PutString(AttachmentActionCodec.ExtraTaskKey, taskKey.ToString("D"));
        }

        var input = inputBuilder.Build();
        var request = new OneTimeWorkRequest.Builder(typeof(WidgetTaskActionWorker)).SetInputData(input).Build();
        WorkManager.GetInstance(context).EnqueueUniqueWork(
            UniqueWorkPrefix + "attachment." + owner + "." + attachmentId, ExistingWorkPolicy.Replace!, request);
    }

    public override Result DoWork()
    {
        if (InputData.GetString(ExtraAttachmentId) is { Length: > 0 } attachmentId)
        {
            var widgetId = InputData.GetInt(WidgetActionReceiver.ExtraWidgetId, -1);
            Guid? attachmentTaskId = Guid.TryParse(InputData.GetString(AttachmentActionCodec.ExtraTaskKey), out var parsedTask)
                ? parsedTask : null;
            return DownloadAttachment(attachmentId, widgetId, attachmentTaskId);
        }

        if (!Guid.TryParse(InputData.GetString(ExtraTaskId), out var taskId))
        {
            return Result.InvokeFailure();
        }

        var action = InputData.GetString(WidgetActionReceiver.ExtraAction) ?? CardActionCodec.CompleteWire;
        var owner = InputData.GetString(WidgetActionReceiver.ExtraOwner);
        var taskAction = action switch
        {
            var value when value == CardActionCodec.ToggleCompleteWire => TaskAction.ToggleComplete,
            var value when value == CardActionCodec.ArchiveWire => TaskAction.Archive,
            _ => TaskAction.Complete,
        };
        bool? desiredCompletion = taskAction == TaskAction.ToggleComplete
            && InputData.HasKeyWithValueOfType(ExtraDesiredCompletion, Java.Lang.Class.FromType(typeof(Java.Lang.Boolean)))
            ? InputData.GetBoolean(ExtraDesiredCompletion, false) : null;
        try
        {
            var result = WidgetRuntime.SaveTaskActionAsync(ApplicationContext, taskId, taskAction, owner, desiredCompletion).GetAwaiter().GetResult();
            if (result.IsSuccess)
            {
                SyncScheduler.EnqueueAfterTaskAction(ApplicationContext);
                return Result.InvokeSuccess();
            }

            if (result.Outcome == CommandOutcome.NotReady && RunAttemptCount < 3)
            {
                return Result.InvokeRetry();
            }

            // The local write did not stick; surface a prompt instead of ending silently.
            WidgetRuntime.ShowToast(ApplicationContext,
                string.IsNullOrWhiteSpace(result.Message) ? MobileKernel.SaveFailureDetail : result.Message);
            return Result.InvokeFailure();
        }
        catch (OperationCanceledException)
        {
            return Result.InvokeRetry();
        }
        catch (Exception)
        {
            if (RunAttemptCount < 3)
            {
                return Result.InvokeRetry();
            }

            WidgetRuntime.ShowToast(ApplicationContext, MobileKernel.SaveFailureDetail);
            return Result.InvokeFailure();
        }
    }

    private Result DownloadAttachment(string attachmentId, int widgetId, Guid? taskId)
    {
        var owner = InputData.GetString(WidgetActionReceiver.ExtraOwner);
        if (string.IsNullOrEmpty(owner))
        {
            return Result.InvokeFailure();
        }

        try
        {
            var result = WidgetRuntime
                .DownloadAndOpenAttachmentAsync(ApplicationContext, attachmentId, owner, widgetId, taskId, CancellationToken.None)
                .GetAwaiter().GetResult();
            if (result.IsSuccess)
            {
                return Result.InvokeSuccess();
            }

            return result.Outcome == AttachmentDownloadOutcome.Offline && RunAttemptCount < 3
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
