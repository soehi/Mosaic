using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;

namespace Mosaic.Mobile.App.Platform;

/// <summary>
/// Launcher surface for the headless widget host. Installation previously had no
/// MAIN activity, so tapping "打开" after installing showed nothing; this screen
/// explains the widget flow and opens the scanner used for pairing.
/// </summary>
[Activity(Name = "app.mosaic.tasks.MainActivity", Exported = true, Label = "Mosaic",
    Theme = "@android:style/Theme.Material.Light.NoActionBar")]
public sealed class MainActivity : Activity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        var density = Resources!.DisplayMetrics!.Density;
        int Dp(int value) => (int)(value * density);

        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        root.SetPadding(Dp(24), Dp(32), Dp(24), Dp(24));
        root.SetBackgroundColor(Color.ParseColor("#FFF8EE"));

        root.AddView(Label("Mosaic 手机组件", 26, "#2B201C"));
        var intro = Label("手机端只读显示桌面任务。先扫码绑定账号，再把「Mosaic 任务」组件添加到主屏幕。", 16, "#5A4A40");
        intro.SetPadding(0, 0, 0, Dp(20));
        root.AddView(intro);

        var bind = new Button(this) { Text = "扫码绑定" };
        bind.Click += (_, _) => StartActivity(new Intent(this, typeof(ScanActivity)));
        root.AddView(bind);

        var help = new Button(this) { Text = "如何添加组件" };
        help.Click += (_, _) => ShowHelp();
        root.AddView(help);

        var hint = Label("在桌面端：账户页 → 连接手机 → 扫描二维码，然后在桌面输入手机显示的 6 位确认码。", 14, "#7A685C");
        hint.SetPadding(0, Dp(20), 0, 0);
        root.AddView(hint);

        SetContentView(root);
    }

    private TextView Label(string text, float size, string color)
    {
        var view = new TextView(this) { Text = text, TextSize = size };
        view.SetTextColor(Color.ParseColor(color));
        return view;
    }

    private void ShowHelp()
    {
        var builder = new AlertDialog.Builder(this);
        builder.SetTitle("添加主屏幕组件");
        builder.SetMessage("长按桌面空白处 → 小组件/微件 → 找到 Mosaic → 把「Mosaic 任务」拖到桌面。未绑定时组件会显示「未登录」。");
        builder.SetPositiveButton("知道了", (_, _) => { });
        builder.Show();
    }
}
