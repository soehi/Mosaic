using Android.App;
using Android.Content;
using Android.OS;
using Android.Widget;
using Mosaic.Mobile.App.Widgets;

namespace Mosaic.Mobile.App.Platform;

[Activity(Name = "app.mosaic.tasks.PairingLinkActivity", Exported = true, ExcludeFromRecents = true,
    NoHistory = true, Theme = "@android:style/Theme.NoDisplay")]
public sealed class PairingLinkActivity : Activity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        // Only a visible screen can host the Android 13+ notification prompt; the app
        // has no main activity, so the two foreground entry points ask once.
        WidgetRuntime.RequestNotificationPermissionOnce(this);
        try
        {
            if (Intent?.Action == Intent.ActionView && !PairingRunner.TryStart(this, Intent.DataString))
                Toast.MakeText(this, "不是有效的 Mosaic 配对链接", ToastLength.Short)?.Show();
        }
        finally
        {
            Finish();
        }
    }
}
