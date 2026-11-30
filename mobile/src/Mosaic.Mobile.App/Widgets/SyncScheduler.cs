using Android.Appwidget;
using Android.Content;
using Android.Net;
using AndroidX.Work;

namespace Mosaic.Mobile.App.Widgets;

/// <summary>Short-lived scheduling facade. No broadcast performs HTTP/SQLite network work.</summary>
public static class SyncScheduler
{
    public const string UniqueWork = "mosaic.sync.v2";
    public const string PeriodicWork = "mosaic.sync.v2.periodic";

    public static void EnqueueNow(Context context) => Enqueue(context, ExistingWorkPolicy.Keep!);

    // Append work so a task saved after an active worker drained the queue still runs.
    internal static void EnqueueAfterTaskAction(Context context) => Enqueue(context, ExistingWorkPolicy.AppendOrReplace!);

    private static void Enqueue(Context context, ExistingWorkPolicy policy)
    {
        var manager = WorkManager.GetInstance(context);
        var request = new OneTimeWorkRequest.Builder(typeof(MobileSyncWorker))
            .SetConstraints(NetworkConstraints())
            .SetBackoffCriteria(BackoffPolicy.Exponential!, TimeSpan.FromSeconds(10))
            .AddTag("mobile-sync-v2")
            .Build();
        manager.EnqueueUniqueWork(UniqueWork, policy, request);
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

    internal static void ObserveConnectivity(Context context)
    {
        if (context.GetSystemService(Context.ConnectivityService) is ConnectivityManager manager)
        {
            manager.RegisterDefaultNetworkCallback(new WidgetConnectivityCallback(context));
        }
    }

    private sealed class WidgetConnectivityCallback(Context context) : ConnectivityManager.NetworkCallback
    {
        public override void OnAvailable(Network network) => NetworkChanged(reconnect: true);

        public override void OnLost(Network network) => NetworkChanged(reconnect: false);

        private void NetworkChanged(bool reconnect)
        {
            WidgetServerStatusStore.Reset(context);
            var manager = AppWidgetManager.GetInstance(context);
            if (manager is null || WidgetRuntime.InstanceIds(context, manager).Length == 0) return;

            WidgetRuntime.RenderCurrent(context);
            if (reconnect) EnqueueNow(context);
        }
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
            using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var (model, retry) = MobileServices.Kernel.SynchronizeInBackgroundAsync(budget.Token).GetAwaiter().GetResult();
            // The widget used to stay blank until pairing because only the pairing
            // screen rendered: every sync must push its model to the widget.
            WidgetRuntime.RenderAll(ApplicationContext, model);
            WidgetRenderer.NotifyRowsChanged(ApplicationContext);
            // Protocol/capability errors are terminal until the server is upgraded.
            // Retrying them would replay the whole queue and break the frozen wire.
            if (model.State == Mosaic.Mobile.Core.Cards.CardState.Unavailable
                && model.Detail.Contains("同步协议 v2", StringComparison.Ordinal))
            {
                return Result.InvokeFailure();
            }
            return retry ? Result.InvokeRetry() : Result.InvokeSuccess();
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
