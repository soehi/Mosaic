using Android.Content;
using System.Diagnostics;
using AndroidX.Work;
using Mosaic.Mobile.Core.Cards;

namespace Mosaic.Mobile.App.Widgets;

/// <summary>Runs a user-requested refresh even when the device is offline.</summary>
public sealed class WidgetRefreshWorker(Context context, WorkerParameters parameters) : Worker(context, parameters)
{
    private const string UniqueWork = "mosaic.widget.refresh";
    private const int MinimumFeedbackMilliseconds = 450;
    private static string? _activeRequest;

    internal static bool IsRefreshing => Volatile.Read(ref _activeRequest) is not null;

    internal static void Enqueue(Context context)
    {
        if (IsRefreshing) return;

        var request = new OneTimeWorkRequest.Builder(typeof(WidgetRefreshWorker)).Build();
        var id = request.Id.ToString();
        if (Interlocked.CompareExchange(ref _activeRequest, id, null) is not null) return;

        try
        {
            WorkManager.GetInstance(context).EnqueueUniqueWork(UniqueWork, ExistingWorkPolicy.Replace!, request);
        }
        catch (Java.Lang.Exception)
        {
            Interlocked.CompareExchange(ref _activeRequest, null, id);
            WidgetRuntime.RenderCurrent(context);
            return;
        }
        WidgetRuntime.RenderCurrent(context);
    }

    public override Result DoWork()
    {
        var id = Id.ToString();
        var active = Interlocked.CompareExchange(ref _activeRequest, id, null) ?? id;
        if (active != id) return Result.InvokeSuccess();

        try
        {
            var started = Stopwatch.GetTimestamp();
            WidgetRuntime.RenderCachedAsync(ApplicationContext).GetAwaiter().GetResult();
            var model = WidgetRuntime.RefreshAsync(ApplicationContext).GetAwaiter().GetResult();
            WidgetRuntime.RenderAll(ApplicationContext, model);
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (elapsed < MinimumFeedbackMilliseconds)
                Thread.Sleep(MinimumFeedbackMilliseconds - (int)elapsed);
            return Result.InvokeSuccess();
        }
        finally
        {
            // Compare the same object stored in the field, including after process restart.
            if (ReferenceEquals(Interlocked.CompareExchange(ref _activeRequest, null, active), active))
            {
                WidgetRuntime.RenderCurrent(ApplicationContext);
            }
        }
    }
}
