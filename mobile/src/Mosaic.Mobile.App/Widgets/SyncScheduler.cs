using Android.Content;
using AndroidX.Work;
using Mosaic.Mobile.Core.Sync;

namespace Mosaic.Mobile.App.Widgets;

/// <summary>Short-lived scheduling facade. No broadcast performs HTTP/SQLite network work.</summary>
public static class SyncScheduler
{
    public const string UniqueWork = "mosaic.sync.v2";
    public const string PeriodicWork = "mosaic.sync.v2.periodic";
    private static int _scheduledVersion;

    public static void EnqueueNow(Context context)
    {
        var manager = WorkManager.GetInstance(context);
        var request = new OneTimeWorkRequest.Builder(typeof(MobileSyncWorker))
            .SetConstraints(NetworkConstraints())
            .SetBackoffCriteria(BackoffPolicy.Exponential!, TimeSpan.FromSeconds(10))
            .AddTag("mobile-sync-v2")
            .Build();
        manager.EnqueueUniqueWork(UniqueWork, ExistingWorkPolicy.Keep!, request);
        Interlocked.Increment(ref _scheduledVersion);
    }

    public static void SchedulePeriodic(Context context)
    {
        var request = new PeriodicWorkRequest.Builder(typeof(MobileSyncWorker), TimeSpan.FromMinutes(15))
            .SetConstraints(NetworkConstraints())
            .SetBackoffCriteria(BackoffPolicy.Exponential!, TimeSpan.FromSeconds(10))
            .AddTag("mobile-sync-v2")
            .Build();
        WorkManager.GetInstance(context).EnqueueUniquePeriodicWork(PeriodicWork, ExistingPeriodicWorkPolicy.Keep!, request);
    }

    public static void CancelAll(Context context)
    {
        var manager = WorkManager.GetInstance(context);
        manager.CancelUniqueWork(UniqueWork);
        manager.CancelUniqueWork(PeriodicWork);
    }

    internal static Constraints NetworkConstraints() => new Constraints.Builder()
        .SetRequiredNetworkType(NetworkType.Connected!)
        .Build();

    [BroadcastReceiver(Name = "app.mosaic.tasks.SyncBootReceiver", Exported = true, Enabled = true)]
    [IntentFilter(new[] { Intent.ActionBootCompleted, Intent.ActionMyPackageReplaced })]
    public sealed class BootReceiver : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (context is null || intent?.Action is not (Intent.ActionBootCompleted or Intent.ActionMyPackageReplaced))
            {
                return;
            }

            SchedulePeriodic(context);
            EnqueueNow(context);
        }
    }
}

/// <summary>WorkManager retry only after the durable queue survived the failed run.</summary>
[Service(Exported = false, Permission = "android.permission.BIND_JOB_SERVICE")]
public sealed class MobileSyncWorker : Worker
{
    private const int MaxAttempts = 100;
    public MobileSyncWorker(Context context, WorkerParameters parameters) : base(context, parameters) { }

    public override Result DoWork()
    {
        try
        {
            var model = MobileServices.Kernel.SynchronizeAsync(CancellationToken.None).GetAwaiter().GetResult();
            // The widget used to stay blank until pairing because only the pairing
            // screen rendered: every sync must push its model to the widget.
            WidgetRuntime.RenderAll(Application.Context, model);
            // Protocol/capability errors are terminal until the server is upgraded.
            // Retrying them would replay the whole queue and break the frozen wire.
            if (model.State == Mosaic.Mobile.Core.Cards.CardState.Unavailable
                && model.Detail.Contains("同步协议 v2", StringComparison.Ordinal))
            {
                return Result.InvokeFailure();
            }
            return Result.InvokeSuccess();
        }
        catch (OperationCanceledException)
        {
            return Result.InvokeRetry();
        }
        catch (Exception)
        {
            return RunAttemptCount < MaxAttempts ? Result.InvokeRetry() : Result.InvokeFailure();
        }
    }
}
