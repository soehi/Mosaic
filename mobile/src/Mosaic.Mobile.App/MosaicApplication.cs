using Android.App;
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
        // ZXing's scan activity resolves the foreground activity through
        // Xamarin.Essentials; initialize it before any widget click can start a scan.
        Xamarin.Essentials.Platform.Init(this);
        LegacyInstallCleanup.Run(this);
        WidgetSnapshotStore.RemoveRetiredFixture(this);
        MobileServices.Initialize(this);
        SyncScheduler.SchedulePeriodic(this);
    }
}