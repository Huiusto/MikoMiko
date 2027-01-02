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

    // ------------------------------------------------------------ 拉绳开关（1.3.70）

    /// <summary>拉绳图的宽高比（裁切后 520 × 2018）。</summary>
    private const double CordAspect = 2018.0 / 520.0;

    /// <summary>绳子中线在裁切图里的横向占比（原图绳子中心 1245 / 裁切宽 2301）。</summary>
    private const double CordCenterRatio = 0.532;

    /// <summary>挂出来的拉绳显示宽度（屏幕像素）。</summary>
    private const double CordWidth = 96;

    /// <summary>绳子被拉下的判定距离（屏幕像素）。</summary>
    private const double CordPullThreshold = 26;

    /// <summary>绳子最多能拉下的屏幕像素。</summary>
    private const double CordPullMax = 64;

    /// <summary>左右能摆开的最大角度（以蓝条为端点往上摆）。</summary>
    private const double CordSwingMax = 45;

    /// <summary>横向拖到这么多像素就摆满 45°。</summary>
    private const double CordSwingSpan = 110;

    private Image? _cordImage;
    private Border? _cordHit;
    private ScaleTransform? _cordScale;
    private RotateTransform? _cordRotate;
    private bool _cordPressed;
    private bool _cordSwitched;
    private Point _cordAnchor;
    private Point _cordTab;
    private double _cordLength;
    private Vector _cordGrabOffset;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        BuildCord();
        SyncCordLayout();
        ThemeService.ThemeChanged += OnThemeServiceChanged;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) { }

    private void OnThemeServiceChanged(object? sender, EventArgs e) => SyncCordLayout();

    /// <summary>整张透明拉绳图 + 一条不可见的抓取条，只建一次。</summary>
    private void BuildCord()
    {
        if (CordLayer is null || _cordImage is not null) return;

        _cordScale = new ScaleTransform(1, 1);
        _cordRotate = new RotateTransform(0);
        var group = new TransformGroup();
        group.Children.Add(_cordScale);
        group.Children.Add(_cordRotate);
        _cordImage = new Image
        {
            Width = CordWidth,
            Height = CordWidth * CordAspect,
            Stretch = Stretch.Fill,
            IsHitTestVisible = false,
            // 旋转与伸长都以「绳顶 = 蓝色短横条中点」为支点
            RenderTransformOrigin = new Point(CordCenterRatio, 0),
            RenderTransform = group,
            Source = new BitmapImage(new Uri("pack://application:,,,/Assets/Icons/Lamp/pull-cord.png"))
        };

        _cordHit = new Border
        {
            Width = 62,
            Background = System.Windows.Media.Brushes.Transparent,
            Cursor = System.Windows.Input.Cursors.Hand
        };
        _cordHit.MouseLeftButtonDown += Cord_MouseDown;
        _cordHit.MouseMove += Cord_MouseMove;
        _cordHit.MouseLeftButtonUp += Cord_MouseUp;
        _cordHit.MouseLeave += Cord_MouseLeave;

        CordLayer.Children.Add(_cordImage);
        CordLayer.Children.Add(_cordHit);
        UpdateCordTip();
        ContentHost.SizeChanged += (_, _) => SyncCordLayout();
    }

    /// <summary>把绳顶对齐到署名下方蓝色短横条的中点，绳子从条下垂直往下垂。</summary>
    private void SyncCordLayout()
    {
        if (CordLayer is null || _cordImage is null || _cordHit is null || CordBar is null) return;
        if (CordBar.ActualWidth <= 0) return;

        Point pos;
        try
        {
            pos = CordBar.TransformToAncestor(ContentHost).Transform(new Point(0, 0));
        }
        catch
        {
            return;
        }

        var centerX = pos.X + CordBar.ActualWidth / 2;
        var top = pos.Y + CordBar.ActualHeight - 1;
        var height = CordWidth * CordAspect;

        Canvas.SetLeft(_cordImage, centerX - CordWidth * CordCenterRatio);
        Canvas.SetTop(_cordImage, top);

        // 绳顶支点（蓝条中点）与绳子原长，拖动时用它们把绳底（Miko 拉环）送到鼠标位置
        _cordAnchor = new Point(centerX, top);
        _cordLength = height;
        _cordTab = new Point(centerX, top + height);
        PlaceCordHit(_cordTab);
    }

    /// <summary>把可抓取的拉环热区放到绳底，跟着拉环一起动。</summary>
    private void PlaceCordHit(Point tab)
    {
        if (_cordHit is null) return;
        _cordHit.Height = 74;
        Canvas.SetLeft(_cordHit, tab.X - _cordHit.Width / 2);
        Canvas.SetTop(_cordHit, tab.Y - _cordHit.Height + 22);
    }

    private void UpdateCordTip()
    {
        if (_cordHit is null) return;
        _cordHit.ToolTip = ThemeService.IsDark ? "拉一下绳子・切回浅色" : "拉一下绳子・切到深色";
    }

    /// <summary>把绳子拉出 <paramref name="pullPx"/> 个屏幕像素：顶端不动，整条绳从拉点往下伸长。</summary>
    private void SetCordPull(double pullPx)
    {
        if (_cordImage is null || _cordScale is null) return;
        var baseHeight = _cordImage.Height;
        if (baseHeight <= 0) return;
        _cordScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _cordScale.ScaleY = (baseHeight + pullPx) / baseHeight;
    }

    private void ResetCord()
    {
        if (_cordScale is null || _cordRotate is null) return;
        _cordScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _cordScale.ScaleY = 1;
        _cordRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        _cordRotate.Angle = 0;
    }

    /// <summary>按横向拖动量把绳子绕蓝条端点摆开，最多左右各 45°。</summary>
    private void SetCordSwing(double deltaX)
    {
        if (_cordRotate is null) return;
        var angle = Math.Max(-CordSwingMax, Math.Min(CordSwingMax, deltaX / CordSwingSpan * CordSwingMax));
        _cordRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        _cordRotate.Angle = angle;
    }

    private void Cord_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || _cordHit is null) return;
        _cordPressed = true;
        _cordSwitched = false;
        // 记住「按在拉环上的哪个点」，拖动时绳底跟着鼠标保持这个相对位置，不会跳一下
        _cordGrabOffset = (Vector)_cordTab - (Vector)e.GetPosition(ContentHost);
        _cordHit.CaptureMouse();
        e.Handled = true;
    }

    private void Cord_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_cordPressed || _cordHit is null || _cordScale is null || _cordRotate is null) return;

        // 绳顶钉在蓝条中点，绳底（Miko 拉环）跟着鼠标走：方向 = 支点指向目标点
        var target = e.GetPosition(ContentHost) + _cordGrabOffset;
        var dx = target.X - _cordAnchor.X;
        var dy = target.Y - _cordAnchor.Y;
        if (dy <= 4) return;

        // WPF 角度顺时针为正，这里取反，保证鼠标往左绳子就往左摆
        var angle = -Math.Atan2(dx, dy) * 180 / Math.PI;
        angle = Math.Max(-CordSwingMax, Math.Min(CordSwingMax, angle));

        var dist = Math.Sqrt(dx * dx + dy * dy);
        var maxScale = 1 + CordPullMax / Math.Max(1, _cordLength);
        var scale = Math.Min(dist / Math.Max(1, _cordLength), maxScale);
        scale = Math.Max(1, scale);

        _cordRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        _cordRotate.Angle = angle;
        _cordScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _cordScale.ScaleY = scale;

        // 热区跟着拉环走，鼠标始终贴在拉环上
        var rad = angle * Math.PI / 180;
        var len = _cordLength * scale;
        _cordTab = new Point(_cordAnchor.X - Math.Sin(rad) * len, _cordAnchor.Y + Math.Cos(rad) * len);
        PlaceCordHit(_cordTab);

        // 拖动过程中只跟手，不切换模式；切换放到松手时再做
        _cordSwitched = (scale - 1) * _cordLength >= CordPullThreshold || Math.Abs(angle) >= CordSwingMax * 0.4;
    }

    private void Cord_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_cordPressed || _cordHit is null) return;
        _cordPressed = false;
        _cordHit.ReleaseMouseCapture();
        ReleaseCord();
        _cordTab = new Point(_cordAnchor.X, _cordAnchor.Y + _cordLength);
        PlaceCordHit(_cordTab);
        // 松手之后才切换浅色 / 深色（点一下、拉一下都算一次）
        _cordSwitched = false;
        ToggleTheme();
        e.Handled = true;
    }

    private void Cord_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_cordPressed || (_cordHit?.IsMouseCaptured ?? false)) return;
        _cordPressed = false;
        ReleaseCord();
    }

    /// <summary>松手后绳子从当前拉长量 Q 弹地弹回原长：拉得越长，回弹次数越多、越有弹性。</summary>
    private void ReleaseCord()
    {
        if (_cordScale is null || _cordImage is null) return;
        var baseHeight = _cordImage.Height;
        if (baseHeight <= 0) return;

        var from = _cordScale.ScaleY;
        var pulled = Math.Max(0, (from - 1) * baseHeight);
        // 拉得越长，回弹的过冲与次数越多（64px 满拉时约 3 次摆动、780ms）
        var swing = Math.Abs(_cordRotate?.Angle ?? 0) / CordSwingMax;
        var ratio = Math.Min(1, Math.Max(pulled / CordPullMax, swing));
        var easing = new ElasticEase
        {
            Oscillations = 2 + (int)Math.Round(ratio * 2),
            Springiness = 3.2 + ratio * 2.6,
            EasingMode = EasingMode.EaseOut
        };
        var span = TimeSpan.FromMilliseconds(300 + ratio * 480);
        _cordScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(from, 1, span) { EasingFunction = easing });

        if (_cordRotate is not null)
        {
            var fromAngle = _cordRotate.Angle;
            _cordRotate.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(fromAngle, 0, span) { EasingFunction = easing });
        }
    }

    private void ToggleTheme()
    {
        if (DataContext is SettingsViewModel vm) vm.ToggleThemeByLamp();
        UpdateCordTip();
    }
}
