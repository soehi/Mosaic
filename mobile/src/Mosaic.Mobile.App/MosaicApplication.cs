using Android.App;
using Android.Appwidget;
using Android.Runtime;
using Mosaic.Mobile.App.Platform;
using Mosaic.Mobile.App.Widgets;

namespace Mosaic.Mobile.App;

/// <summary>
/// The only entry point of the app. There is no Activity: every surface is a
/// system AppWidget or a broadcast from one, so the process is started by the
/// system and the kernel is composed here.
/// </summary>
[Application]
public sealed class MosaicApplication : Application
{
    public MosaicApplication(IntPtr handle, JniHandleOwnership ownership)
        : base(handle, ownership)
    {
    }

    public override void OnCreate()
    {
        base.OnCreate();
        LegacyInstallCleanup.Run(this);
        WidgetSnapshotStore.RemoveRetiredFixture(this);
        MobileServices.Initialize(this);
        SyncScheduler.SchedulePeriodic(this);
        SyncScheduler.ObserveConnectivity(this);

        // The launcher can reset its views during a package update before it asks for a refresh.
        var manager = AppWidgetManager.GetInstance(this);
        if (manager is not null && WidgetRuntime.InstanceIds(this, manager).Length > 0)
        {
            _ = Task.Run(() => WidgetRuntime.RenderCachedAsync(this));
        }
    }
}