using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;
using Mosaic.Mobile.Core.Auth;
using ZXing;
using ZXing.Mobile;

namespace Mosaic.Mobile.App.Platform;

/// <summary>
/// The phone's binding surface. The widget's 扫码绑定 button and the App Link
/// both land in the same pairing flow. A QR result is accepted only after
/// <see cref="PairingLink"/> normalizes it against the manifest App Link host,
/// so scanning the desktop connect QR or the download-page QR produces the same
/// canonical <c>/device/mobile/connect#reference</c> intent.
///
/// The camera is optional: if permission is denied or ZXing cannot start, the
/// activity keeps the paste-a-link path and tells the user to scan with the
/// system camera instead.
/// </summary>
[Activity(Name = "app.mosaic.tasks.ScanActivity", Exported = false, Label = "@string/scan_title",
    Theme = "@android:style/Theme.Material.Light.NoActionBar", ExcludeFromRecents = true)]
public sealed class ScanActivity : Activity
{
    private const int CameraRequestCode = 0x5343;
    private TextView? _status;
    private EditText? _manual;
    private Button? _scanButton;
    private bool _scanning;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        BuildUi();
        if (savedInstanceState is null)
        {
            TryStartScanner();
        }
    }

    private void BuildUi()
    {
        var scroll = new ScrollView(this);
        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var padding = Dp(24);
        root.SetPadding(padding, padding, padding, padding);

        var headline = new TextView(this)
        {
            Text = GetString(Resource.String.scan_headline),
            TextSize = 22,
        };
        headline.SetTextColor(Color.ParseColor("#2B201C"));
        headline.SetTypeface(null, TypefaceStyle.Bold);
        root.AddView(headline);

        var hint = new TextView(this)
        {
            Text = GetString(Resource.String.scan_hint),
            TextSize = 14,
        };
        hint.SetTextColor(Color.ParseColor("#644334"));
        hint.SetPadding(0, Dp(8), 0, Dp(16));
        root.AddView(hint);

        _scanButton = new Button(this) { Text = GetString(Resource.String.scan_start) };
        _scanButton.SetAllCaps(false);
        _scanButton.Click += (_, _) => TryStartScanner();
        root.AddView(_scanButton, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        _status = new TextView(this) { TextSize = 13, Visibility = ViewStates.Gone };
        _status.SetTextColor(Color.ParseColor("#B3261E"));
        _status.SetPadding(0, Dp(12), 0, Dp(4));
        root.AddView(_status);

        var manualLabel = new TextView(this)
        {
            Text = GetString(Resource.String.scan_manual_help),
            TextSize = 13,
        };
        manualLabel.SetTextColor(Color.ParseColor("#644334"));
        manualLabel.SetPadding(0, Dp(16), 0, Dp(8));
        root.AddView(manualLabel);

        _manual = new EditText(this)
        {
            Hint = GetString(Resource.String.scan_manual_hint),
            InputType = InputTypes.ClassText | InputTypes.TextVariationUri,
        };
        _manual.SetSingleLine(true);
        root.AddView(_manual, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        var bind = new Button(this) { Text = GetString(Resource.String.scan_bind) };
        bind.SetAllCaps(false);
        bind.Click += (_, _) => HandleScanned(_manual?.Text);
        root.AddView(bind, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));

        scroll.AddView(root);
        SetContentView(scroll);
    }

    private void TryStartScanner()
    {
        if (_scanning)
        {
            return;
        }

        if (CheckSelfPermission(Android.Manifest.Permission.Camera) != Permission.Granted)
        {
            RequestPermissions([Android.Manifest.Permission.Camera], CameraRequestCode);
            return;
        }

        _ = ScanAsync();
    }

    private async Task ScanAsync()
    {
        _scanning = true;
        if (_scanButton is not null)
        {
            _scanButton.Enabled = false;
        }

        SetStatus(GetString(Resource.String.scan_scanning), error: false);
        try
        {
            var options = new MobileBarcodeScanningOptions
            {
                TryHarder = true,
                PossibleFormats = [BarcodeFormat.QR_CODE],
            };
            var scanner = new MobileBarcodeScanner();
            var result = await scanner.Scan(this, options);
            if (result?.Text is { Length: > 0 } text)
            {
                HandleScanned(text);
            }
        }
        catch (Exception)
        {
            SetStatus(GetString(Resource.String.scan_failed), error: true);
        }
        finally
        {
            _scanning = false;
            if (_scanButton is not null)
            {
                _scanButton.Enabled = true;
            }
        }
    }

    private void HandleScanned(string? raw)
    {
        if (_manual is not null && !string.IsNullOrWhiteSpace(raw))
        {
            _manual.SetText(raw, TextView.BufferType.Editable);
        }

        var application = PackageManager?.GetApplicationInfo(PackageName!, PackageInfoFlags.MetaData);
        var host = application?.MetaData?.GetString("mosaicAppLinkHost");
        if (!PairingLink.TryNormalize(raw, host ?? string.Empty, out var canonicalUrl, out _))
        {
            SetStatus(GetString(Resource.String.scan_invalid), error: true);
            return;
        }

        SetStatus(GetString(Resource.String.scan_found), error: false);
        var intent = new Intent(this, typeof(PairingActivity));
        intent.SetAction(Intent.ActionView);
        intent.SetData(Android.Net.Uri.Parse(canonicalUrl));
        StartActivity(intent);
        Finish();
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode != CameraRequestCode)
        {
            return;
        }

        if (grantResults.Length > 0 && grantResults[0] == Permission.Granted)
        {
            _ = ScanAsync();
        }
        else
        {
            SetStatus(GetString(Resource.String.scan_permission), error: true);
        }
    }

    private void SetStatus(string text, bool error)
    {
        if (_status is null)
        {
            return;
        }

        _status.Text = text;
        _status.SetTextColor(Color.ParseColor(error ? "#B3261E" : "#2B201C"));
        _status.Visibility = ViewStates.Visible;
    }

    private int Dp(int value) => (int)(value * Resources!.DisplayMetrics!.Density);
}
