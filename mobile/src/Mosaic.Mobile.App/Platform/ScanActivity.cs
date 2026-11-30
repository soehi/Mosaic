using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using AndroidX.Camera.Core;
using AndroidX.Camera.View;
using Android.Text;
using Android.Views;
using Android.Widget;
using AndroidX.Activity;
using AndroidX.Camera.Lifecycle;
using AndroidX.Core.Content;
using Mosaic.Mobile.App.Widgets;
using Mosaic.Mobile.Core.Auth;
using ZXing;
using ZXing.Common;

namespace Mosaic.Mobile.App.Platform;

/// <summary>
/// Full-screen camera preview with live QR decoding. The interface is the phone
/// camera itself: no list, no app chrome beyond a title, a close button and a
/// scan frame. Decoding runs on the Y plane of the camera stream.
/// </summary>
[Activity(Name = "app.mosaic.tasks.ScanActivity", Exported = false, ExcludeFromRecents = true,
    Theme = "@android:style/Theme.Material.NoActionBar.Fullscreen")]
public sealed class ScanActivity : ComponentActivity
{
    private const int PermissionRequest = 0x5343;
    private PreviewView? _preview;
    private ProcessCameraProvider? _provider;
    private int _decoding;
    private bool _opened;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        if (Intent?.Action == Intent.ActionView && Intent.DataString is { Length: > 0 } linked)
        {
            HandleLink(linked);
            return;
        }
        BuildSurface();
        if (ContextCompat.CheckSelfPermission(this, Manifest.Permission.Camera) == Permission.Granted)
        {
            StartCamera();
        }
        else
        {
            RequestPermissions([Manifest.Permission.Camera], PermissionRequest);
        }
    }

    private void BuildSurface()
    {
        var root = new FrameLayout(this)
        {
            LayoutParameters = new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent),
        };
        root.SetBackgroundColor(Color.Black);

        _preview = new PreviewView(this)
        {
            LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent),
        };
        root.AddView(_preview);

        var title = new TextView(this)
        {
            Text = "扫码绑定",
            TextSize = 18,
            LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                Gravity = GravityFlags.Top,
                TopMargin = Dp(44),
            },
        };
        title.SetTextColor(Color.White);
        root.AddView(title);

        var hint = new TextView(this)
        {
            Text = "将桌面配对二维码或下载页二维码放入框内",
            TextSize = 14,
            LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                Gravity = GravityFlags.Bottom,
                BottomMargin = Dp(72),
            },
        };
        hint.SetTextColor(Color.White);
        root.AddView(hint);

        var close = new TextView(this)
        {
            Text = "关闭",
            TextSize = 15,
            LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
            {
                Gravity = GravityFlags.Top | GravityFlags.Right,
                TopMargin = Dp(40),
                RightMargin = Dp(20),
            },
        };
        close.SetTextColor(Color.White);
        close.Click += (_, _) => Finish();
        root.AddView(close);

        root.AddView(new FrameOverlay(this));
        SetContentView(root);
    }

    private void StartCamera()
    {
        var future = ProcessCameraProvider.GetInstance(this);
        future.AddListener(new RunnableAction(() => BindCamera(future.Get() as ProcessCameraProvider)), ContextCompat.GetMainExecutor(this));
    }

    private void BindCamera(ProcessCameraProvider? provider)
    {
        if (provider is null || _preview is null)
        {
            ShowPasteFallback();
            return;
        }
        _provider = provider;
        var preview = new Preview.Builder().Build()!;
        preview.SetSurfaceProvider(ContextCompat.GetMainExecutor(this), _preview!.SurfaceProvider!);
        provider.UnbindAll();
        provider.BindToLifecycle(this, CameraSelector.DefaultBackCamera!, preview);
        ScheduleDecode();
    }

    private readonly Handler _handler = new(Looper.MainLooper!);

    private void ScheduleDecode()
    {
        _handler.PostDelayed(new RunnableAction(DecodeFrame), 600);
    }

    private void DecodeFrame()
    {
        if (_opened || IsFinishing || _preview is null)
        {
            return;
        }
        try
        {
            using var bitmap = _preview.Bitmap;
            var value = bitmap is null ? null : Decode(bitmap);
            if (!string.IsNullOrWhiteSpace(value))
            {
                HandleLink(value);
                return;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
        }
        ScheduleDecode();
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

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode != PermissionRequest)
        {
            return;
        }
        if (grantResults.Length > 0 && grantResults[0] == Permission.Granted)
        {
            StartCamera();
        }
        else
        {
            ShowPasteFallback("相机权限被拒绝，请粘贴链接继续。");
        }
    }

    protected override void OnDestroy()
    {
        _provider?.UnbindAll();
        base.OnDestroy();
    }

    private void HandleLink(string? value)
    {
        if (_opened)
        {
            return;
        }
        var metadata = PackageManager?.GetApplicationInfo(PackageName!, PackageInfoFlags.MetaData)?.MetaData;
        var host = metadata?.GetString("mosaicAppLinkHost");
        if (string.IsNullOrWhiteSpace(host) || !PairingLink.TryNormalize(value, host, out var canonicalUrl, out var reference))
        {
            Interlocked.Exchange(ref _decoding, 0);
            Toast.MakeText(this, "不是有效的 Mosaic 配对二维码", ToastLength.Short)?.Show();
            return;
        }
        _opened = true;
        // Pairing runs in the background worker; the widget shows the 6-digit code.
        PairingRunner.Start(this, new Uri(canonicalUrl), reference);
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

    private int Dp(int value) => (int)(value * Resources!.DisplayMetrics!.Density);

    private sealed class RunnableAction(Action action) : Java.Lang.Object, Java.Lang.IRunnable
    {
        public void Run() => action();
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

    private sealed class FrameOverlay(Context context) : View(context)
    {
        private readonly Paint _paint = new(PaintFlags.AntiAlias)
        {
            Color = Color.White,
            StrokeWidth = 4,
            StrokeCap = Paint.Cap.Round,
        };

        protected override void OnDraw(Canvas? canvas)
        {
            if (canvas is null)
            {
                return;
            }
            base.OnDraw(canvas);
            var side = Math.Min(Width, Height) * 0.62f;
            var left = (Width - side) / 2;
            var top = (Height - side) / 2;
            var corner = side * 0.18f;
            var right = left + side;
            var bottom = top + side;
            canvas.DrawLine(left, top, left + corner, top, _paint);
            canvas.DrawLine(left, top, left, top + corner, _paint);
            canvas.DrawLine(right, top, right - corner, top, _paint);
            canvas.DrawLine(right, top, right, top + corner, _paint);
            canvas.DrawLine(left, bottom, left + corner, bottom, _paint);
            canvas.DrawLine(left, bottom, left, bottom - corner, _paint);
            canvas.DrawLine(right, bottom, right - corner, bottom, _paint);
            canvas.DrawLine(right, bottom, right, bottom - corner, _paint);
        }
    }
}
