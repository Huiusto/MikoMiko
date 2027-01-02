using MikoMiko.Services;
using MikoMiko.ViewModels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace MikoMiko.Views;

public partial class SettingsView : UserControl
{
    public SettingsView(SettingsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>右侧目录按钮：平滑滚动到对应设置卡片。</summary>
    private void Section_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement button && button.Tag is string key)
        {
            if (DataContext is SettingsViewModel vm) vm.SelectSectionByKey(key);
            ScrollToSection(key);
        }
    }

    /// <summary>点击抽屉遮罩层（弹窗外任意位置）自动关闭更新日志。</summary>
    private void ChangelogOverlay_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, ChangelogOverlay) && DataContext is SettingsViewModel vm)
            vm.CloseChangelog();
    }
    /// <summary>开发期截图辅助：把「应用维护」里的卸载就地确认条滚到视口内。</summary>
    public void RevealUninstallConfirm()
    {
        ScrollToSection("Maintain");
        UpdateLayout();
        if (UninstallConfirmBar is null) return;
        try
        {
            var offset = UninstallConfirmBar.TransformToAncestor(ScrollHost).Transform(new Point(0, 0)).Y
                         + ScrollHost.VerticalOffset;
            ScrollHost.ScrollToVerticalOffset(Math.Max(0, offset - 120));
            UpdateLayout();
        }
        catch
        {
            // 布局还没就绪时忽略，交给下一次 UpdateLayout。
        }
    }

    public void ScrollToSection(string key)
    {
        foreach (var child in SectionsPanel.Children)
        {
            if (child is not FrameworkElement element || element.Tag is not string tag) continue;
            if (tag != key) continue;

            var offset = element.TransformToAncestor(ScrollHost).Transform(new Point(0, 0)).Y + ScrollHost.VerticalOffset;
            ScrollHost.ScrollToVerticalOffset(Math.Max(0, offset - 8));
            return;
        }
    }

    // ------------------------------------------------------------ 拉绳吊灯（1.3.60）

    /// <summary>灯的原图坐标系宽度（三层图共用这套坐标，靠 Viewbox 等比缩放）。</summary>
    private const double LampSourceWidth = 1180;

    /// <summary>绳身原图高度（内部坐标），拉绳时按这个比例把绳子拉长。</summary>
    private const double LampStrandHeight = 312;

    /// <summary>绳子被拉下的判定距离（屏幕像素）。</summary>
    private const double LampPullThreshold = 12;

    /// <summary>绳子最多能拉下的屏幕像素。</summary>
    private const double LampPullMax = 14;

    private bool _lampPressed;
    private bool _lampSwitched;
    private double _lampStartY;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        SyncLamp();
        ThemeService.ThemeChanged += OnThemeServiceChanged;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _lampPressed = false;
        ThemeService.ThemeChanged -= OnThemeServiceChanged;
    }

    private void OnThemeServiceChanged(object? sender, EventArgs e) => SyncLamp();

    /// <summary>开灯 = 浅色模式，关灯 = 深色模式。灯体位置不动，只换灯光、绳身和拉珠。</summary>
    private void SyncLamp()
    {
        if (LampBody is null || LampStrand is null || LampKnob is null) return;
        var dark = ThemeService.IsDark;
        LampBody.Source = LampSource(dark, "body");
        LampStrand.Source = LampSource(dark, "strand");
        LampKnob.Source = LampSource(dark, "knob");
        ResetCord();
        if (LampHint is not null) LampHint.Text = dark ? "拉一下灯绳・开灯" : "拉一下灯绳・关灯";
    }

    private static BitmapImage LampSource(bool dark, string part) =>
        new(new Uri("pack://application:,,,/Assets/Icons/Lamp/lamp-" + (dark ? "off" : "on") + "-" + part + ".png"));

    /// <summary>屏幕像素 → 灯图内部坐标（Viewbox 等比缩放）。</summary>
    private double LampScale() =>
        LampViewbox is null || LampViewbox.ActualWidth <= 0 ? 1 : LampSourceWidth / LampViewbox.ActualWidth;

    /// <summary>把绳子拉出 <paramref name="pullPx"/> 个屏幕像素：绳身从顶端原地变长，拉珠跟着下移。</summary>
    private void SetCordPull(double pullPx)
    {
        var units = pullPx * LampScale();
        LampStretch.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        LampPull.BeginAnimation(TranslateTransform.YProperty, null);
        LampStretch.ScaleY = (LampStrandHeight + units) / LampStrandHeight;
        LampPull.Y = units;
    }

    private void ResetCord()
    {
        LampStretch.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        LampPull.BeginAnimation(TranslateTransform.YProperty, null);
        LampStretch.ScaleY = 1;
        LampPull.Y = 0;
    }

    /// <summary>拉一下灯绳、或直接点一下，都算一次开关。</summary>
    private void Lamp_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        _lampPressed = true;
        _lampSwitched = false;
        _lampStartY = e.GetPosition(LampHost).Y;
        LampHost.CaptureMouse();
        e.Handled = true;
    }

    private void Lamp_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_lampPressed) return;
        var delta = e.GetPosition(LampHost).Y - _lampStartY;
        if (delta <= 0) return;

        // 灯不动，绳子跟着手指往下拉长
        SetCordPull(Math.Min(delta, LampPullMax));
        if (delta >= LampPullThreshold && !_lampSwitched)
        {
            _lampSwitched = true;
            ToggleTheme();
        }
    }

    private void Lamp_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_lampPressed) return;
        _lampPressed = false;
        LampHost.ReleaseMouseCapture();
        ReleaseCord();

        // 没拉动（只是点了一下）也算开关
        if (!_lampSwitched) ToggleTheme();
        e.Handled = true;
    }

    private void Lamp_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_lampPressed || LampHost.IsMouseCaptured) return;
        _lampPressed = false;
        ReleaseCord();
    }

    /// <summary>松手后绳子弹回原长、拉珠归位（带一点回弹）。</summary>
    private void ReleaseCord()
    {
        var easing = new ElasticEase { Oscillations = 2, Springiness = 6, EasingMode = EasingMode.EaseOut };
        var span = TimeSpan.FromMilliseconds(260);
        LampStretch.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(1, span) { EasingFunction = easing });
        LampPull.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(0, span) { EasingFunction = easing });
    }

    private void ToggleTheme()
    {
        if (DataContext is SettingsViewModel vm) vm.ToggleThemeByLamp();
        SyncLamp();
    }
}