using Android.App;
using Android.Content;
using Android.Content.PM;
using Xamarin.Google.MLKit.Vision.Barcode.Common;
using Xamarin.Google.MLKit.Vision.CodeScanner;
using Android.Gms.Tasks;
using Android.OS;
using Android.Text;
using Android.Widget;
using Mosaic.Mobile.Core.Auth;

namespace Mosaic.Mobile.App.Platform;

/// <summary>
/// Uses Google Play Services' native code scanner. No application UI is drawn:
/// Android presents its own scan sheet, and a positive result goes straight to
/// PairingActivity. Pasting a link remains the fallback on devices without the
/// Google scanner.
/// </summary>
[Activity(Name = "app.mosaic.tasks.ScanActivity", Exported = false, ExcludeFromRecents = true,
    Theme = "@android:style/Theme.Translucent.NoTitleBar")]
public sealed class ScanActivity : Activity, IOnSuccessListener, IOnFailureListener, IOnCanceledListener
{
    private bool _opened;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        if (savedInstanceState is not null)
        {
            Finish();
            return;
        }
        StartNativeScan();
    }

    private void StartNativeScan()
    {
        try
        {
            var options = new GmsBarcodeScannerOptions.Builder()
                .SetBarcodeFormats(Barcode.FormatQrCode)
                .Build();
            GmsBarcodeScanning.GetClient(this, options)
                .StartScan()
                .AddOnSuccessListener(this)
                .AddOnFailureListener(this)
                .AddOnCanceledListener(this);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ShowPasteFallback();
        }
    }

    public void OnSuccess(Java.Lang.Object? result)
    {
        if (result is Barcode barcode && !string.IsNullOrWhiteSpace(barcode.RawValue))
        {
            HandleLink(barcode.RawValue);
            return;
        }
        ShowPasteFallback();
    }

    public void OnFailure(Java.Lang.Exception? exception) => ShowPasteFallback();

    public void OnCanceled() => Finish();

    private void HandleLink(string? value)
    {
        var metadata = PackageManager?.GetApplicationInfo(PackageName!, PackageInfoFlags.MetaData)?.MetaData;
        var host = metadata?.GetString("mosaicAppLinkHost");
        if (string.IsNullOrWhiteSpace(host) || !PairingLink.TryNormalize(value, host, out var canonicalUrl, out _))
        {
            ShowPasteFallback("链接不是有效的 Mosaic 配对地址。");
            return;
        }
        _opened = true;
        var intent = new Intent(this, typeof(PairingActivity));
        intent.SetAction(Intent.ActionView);
        intent.SetData(Android.Net.Uri.Parse(canonicalUrl));
        StartActivity(intent);
        Finish();
    }

    private void ShowPasteFallback(string? message = null)
    {
        if (_opened || IsFinishing)
        {
            return;
        }
        var input = new EditText(this)
        {
            Hint = "粘贴桌面配对窗口或下载页链接",
            InputType = InputTypes.TextVariationUri,
            TextSize = 15,
        };
        var builder = new AlertDialog.Builder(this)!;
        builder.SetTitle("扫码绑定");
        builder.SetMessage(message ?? "当前设备不支持系统扫码，请粘贴链接继续。");
        builder.SetView(input);
        builder.SetPositiveButton("继续", (_, _) => HandleLink(input.Text));
        builder.SetNegativeButton("取消", (_, _) => Finish());
        var dialog = builder.Create()!;
        dialog.SetOnDismissListener(new DismissListener(this));
        dialog.Show();
    }

    private sealed class DismissListener(ScanActivity owner) : Java.Lang.Object, IDialogInterfaceOnDismissListener
    {
        public void OnDismiss(IDialogInterface? dialog)
        {
            if (!owner._opened)
            {
                owner.Finish();
            }
        }
    }
}
