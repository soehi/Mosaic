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
