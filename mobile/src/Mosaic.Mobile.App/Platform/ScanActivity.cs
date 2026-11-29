using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Provider;
using Android.Text;
using Android.Widget;
using AndroidX.Core.Content;
using Mosaic.Mobile.Core.Auth;
using ZXing;
using ZXing.Common;

namespace Mosaic.Mobile.App.Platform;

/// <summary>
/// Opens the device camera app, captures one photo and decodes the QR locally.
/// No custom scanner UI is drawn: the only visible surface is the system camera.
/// A pasted link remains the fallback when the camera or decoder fails.
/// </summary>
[Activity(Name = "app.mosaic.tasks.ScanActivity", Exported = false, ExcludeFromRecents = true,
    Theme = "@android:style/Theme.Translucent.NoTitleBar")]
public sealed class ScanActivity : Activity
{
    private const int CaptureRequest = 0x5343;
    private const string CaptureFileName = "mosaic-pairing.jpg";
    private bool _opened;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        if (savedInstanceState is not null)
        {
            Finish();
            return;
        }
        StartCapture();
    }

    private void StartCapture()
    {
        try
        {
            var file = new Java.IO.File(CacheDir, CaptureFileName);
            if (file.Exists())
            {
                file.Delete();
            }
            var authority = PackageName + ".fileprovider";
            var uri = FileProvider.GetUriForFile(this, authority, file);
            var intent = new Intent(MediaStore.ActionImageCapture);
            intent.PutExtra(MediaStore.ExtraOutput, uri);
            intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission);
            StartActivityForResult(intent, CaptureRequest);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ShowPasteFallback();
        }
    }

    protected override void OnActivityResult(int requestCode, Android.App.Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode != CaptureRequest)
        {
            return;
        }
        if (resultCode != Android.App.Result.Ok)
        {
            Finish();
            return;
        }
        try
        {
            var file = new Java.IO.File(CacheDir, CaptureFileName);
            using var bitmap = BitmapFactory.DecodeFile(file.AbsolutePath);
            var value = bitmap is null ? null : Decode(bitmap);
            file.Delete();
            if (value is null)
            {
                ShowPasteFallback("未识别到二维码，请重新拍摄或粘贴链接。");
                return;
            }
            HandleLink(value);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ShowPasteFallback();
        }
    }

    private static string? Decode(Bitmap bitmap)
    {
        var width = bitmap.Width;
        var height = bitmap.Height;
        var pixels = new int[width * height];
        bitmap.GetPixels(pixels, 0, width, 0, 0, width, height);
        var raw = new byte[pixels.Length * 4];
        for (var i = 0; i < pixels.Length; i++)
        {
            var color = pixels[i];
            raw[i * 4] = (byte)(color & 0xFF);
            raw[i * 4 + 1] = (byte)((color >> 8) & 0xFF);
            raw[i * 4 + 2] = (byte)((color >> 16) & 0xFF);
            raw[i * 4 + 3] = (byte)((color >> 24) & 0xFF);
        }
        var source = new RGBLuminanceSource(raw, width, height, RGBLuminanceSource.BitmapFormat.BGRA32);
        var reader = new BarcodeReaderGeneric
        {
            Options = new DecodingOptions { PossibleFormats = [BarcodeFormat.QR_CODE], TryHarder = true },
        };
        return reader.Decode(source)?.Text;
    }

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
        builder.SetMessage(message ?? "无法打开相机，请粘贴链接继续。");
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
