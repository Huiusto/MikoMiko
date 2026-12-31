using MikoMiko.Controls;
using MikoMiko.Localization;
using MikoMiko.Models;
using MikoMiko.Services;
using MikoMiko.ViewModels;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace MikoMiko.Views;

public partial class MainWindow : Window
{
    private readonly ShellViewModel _shell;
    private readonly AppSettings _settings;
    private Forms.NotifyIcon? _tray;
    private bool _allowClose;

    public MainWindow(ShellViewModel shell, SettingsService service)
    {
        InitializeComponent();
        _shell = shell;
        _settings = service.Current;
        DataContext = shell;

        RestoreWindowBounds();
        PreviewKeyDown += (_, e) =>
        {
            if (IsVideoFullscreen && e.Key == Key.Escape)
            {
                ExitVideoFullscreen();
                e.Handled = true;
                return;
            }
            // 1.2.00：角色详情页整页接管，Esc 只回「该游戏的账号详情页」，不跳「我的」列表
            if (e.Key == Key.Escape && _shell.MineViewModel.RoleCenter.IsDetailOpen)
            {
                _shell.MineViewModel.RoleCenter.CloseCharacterCommand.Execute(null);
                e.Handled = true;
                return;
            }
            // 1.0.60：积分兑换抽屉打开时，Esc 关闭（点外部关闭的键盘等价物）
            if (e.Key == Key.Escape && _shell.IsRedeemDrawerOpen)
            {
                _shell.CloseRedeemDrawer();
                e.Handled = true;
                return;
            }
            // 追番「自定义规则」面板打开时，Esc 关闭（窗口级隧道，不依赖当前焦点落在哪个控件）
            if (e.Key == Key.Escape && _shell.Anime.IsRulePanelOpen)
            {
                _shell.Anime.CloseRulePanelCommand?.Execute(null);
                e.Handled = true;
            }
        };
        StateChanged += (_, _) =>
        {
            UpdateMaximizeVisual();
            if (WindowState == WindowState.Minimized) _shell.PauseAllPlayback();
        };

        // 页面切换 / 阅读器 / 浏览器 / 弹窗等新内容挂到视觉树后再补一次翻译，
        // 解决启动即非中文、或切换语言后新打开页面仍显示硬编码中文的问题。
        _shell.PropertyChanged += OnShellPropertyChanged;
        ContentRendered += (_, _) => TranslateNow();
        // 页面数据、列表虚拟化、异步加载都会在导航之后继续往视觉树里加内容，
        // 用 LayoutUpdated 节流补翻，兜住这些晚到的文本。
        LayoutUpdated += (_, _) => TranslateNowThrottled();
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is "CurrentView" or "IsReaderOpen" or "IsBrowserOpen" or "IsWebHubOpen"
            or "IsUploadOpen" or "IsProfileOpen" or "IsAnimePageOpen" or "IsRedeemDrawerOpen")
            TranslateNow();
    }

    private void TranslateNow()
    {
        if (Loc.Instance.Language == "zh-CN") return;
        Dispatcher.BeginInvoke(new Action(() => Loc.Instance.TranslateTree(this)));
    }

    private DateTime _lastTranslate;
    private bool _translateQueued;

    private void TranslateNowThrottled()
    {
        if (_translateQueued || Loc.Instance.Language == "zh-CN") return;
        var now = DateTime.UtcNow;
        if ((now - _lastTranslate).TotalMilliseconds < 350) return;
        _lastTranslate = now;
        _translateQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _translateQueued = false;
            Loc.Instance.TranslateTree(this);
        }), DispatcherPriority.Background);
    }

    // ---------------------------------------------------------------- 窗口尺寸

    private void RestoreWindowBounds()
    {
        if (_settings.WindowWidth >= MinWidth) Width = _settings.WindowWidth;
        if (_settings.WindowHeight >= MinHeight) Height = _settings.WindowHeight;
        if (_settings.WindowLeft >= 0 && _settings.WindowTop >= 0)
        {
            Left = _settings.WindowLeft;
            Top = _settings.WindowTop;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        if (_settings.IsMaximized) WindowState = WindowState.Maximized;
    }

    private void UpdateMaximizeVisual()
    {
        var maximized = WindowState == WindowState.Maximized;
        MaxIcon.Data = Geometry.Parse(maximized
            ? "M0.5 3.5 H6.5 V9.5 H4.5 M3.5 0.5 H9.5 V6.5 H7.5"
            : "M0.5 0.5 H9.5 V9.5 H0.5 Z");
        RootBorder.CornerRadius = maximized ? new CornerRadius(0) : new CornerRadius(10);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(handle)?.AddHook(WndProc);
        ApplyWindowCorners(handle);
    }

    private void ApplyWindowCorners(IntPtr handle)
    {
        try
        {
            var preference = _settings.RoundedWindow ? 2 : 1;
            DwmSetWindowAttribute(handle, 33, ref preference, sizeof(int));
        }
        catch
        {
            // Windows 10 不支持圆角偏好
        }
    }

    // ---------------------------------------------------------------- 页头交互

    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_shell.IsCollectionReaderOpen) return;
        if (CollectionHost.IsMouseOver) return;
        _shell.CloseCollectionReader();
    }

    // ---------- 1.1.20：左上角游戏图标条（点击切换 / 左键长按拖动排序） ----------

    private ShellViewModel.HeaderGameIcon? _pressGameIcon;
    private FrameworkElement? _pressHost;
    private System.Windows.Point _pressPoint;
    private DispatcherTimer? _pressTimer;
    private bool _draggingGameIcon;
    private const int LongPressMs = 320;

    private void HeaderGameIcon_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement host) return;
        var icon = host.DataContext as ShellViewModel.HeaderGameIcon;
        if (icon is not null)
        {
            _shell.SelectHeaderGame(icon);
            e.Handled = true; // 拦下页头的拖动窗口，避免点图标变成拖窗
        }

        // 记录长按候选：按住 320ms 不动即进入拖动排序
        _pressHost = host;
        _pressGameIcon = icon;
        _pressPoint = e.GetPosition(this);
        _draggingGameIcon = false;
        StartLongPressTimer();
    }

    private void StartLongPressTimer()
    {
        StopLongPressTimer();
        if (_pressGameIcon is null) return;
        _pressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(LongPressMs) };
        _pressTimer.Tick += (_, _) =>
        {
            StopLongPressTimer();
            if (_pressGameIcon is null || _pressHost is null) return;
            _draggingGameIcon = true;
            // 拖拽反馈：放大 + 半透明
            _pressHost.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
            _pressHost.RenderTransform = new ScaleTransform(1.26, 1.26);
            _pressHost.Opacity = 0.6;
            System.Windows.Controls.Panel.SetZIndex(_pressHost, 20);
            Cursor = System.Windows.Input.Cursors.SizeAll;
        };
        _pressTimer.Start();
    }

    private void StopLongPressTimer()
    {
        if (_pressTimer is null) return;
        _pressTimer.Stop();
        _pressTimer = null;
    }

    private void HeaderGameStrip_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_pressGameIcon is null) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndGameDrag();
            return;
        }

        var pos = e.GetPosition(this);
        if (!_draggingGameIcon)
        {
            // 没等到长按就移动了：当作普通点击，不当拖拽
            if (Math.Abs(pos.X - _pressPoint.X) > 8 || Math.Abs(pos.Y - _pressPoint.Y) > 8) EndGameDrag();
            return;
        }

        if (Math.Abs(pos.X - _pressPoint.X) < 4) return;

        var target = FindGameIcon(e.OriginalSource as DependencyObject);
        if (target is null || ReferenceEquals(target, _pressGameIcon)) return;

        var from = _shell.HeaderGames.IndexOf(_pressGameIcon);
        var to = _shell.HeaderGames.IndexOf(target);
        if (from < 0 || to < 0 || from == to) return;

        _shell.HeaderGames.Move(from, to);
        _pressPoint = pos;
        e.Handled = true;
    }

    private void HeaderGameStrip_LeftUp(object sender, MouseButtonEventArgs e)
    {
        var dragged = _draggingGameIcon;
        EndGameDrag();
        if (!dragged) return;
        // 松手时落盘，重启后保持新顺序（启动页内的游戏菜单也会同步）。
        _shell.SaveHeaderGameOrder();
        e.Handled = true;
    }

    private void EndGameDrag()
    {
        StopLongPressTimer();
        if (_pressHost is not null)
        {
            _pressHost.Opacity = 1;
            _pressHost.RenderTransform = Transform.Identity;
            System.Windows.Controls.Panel.SetZIndex(_pressHost, 0);
        }
        Cursor = System.Windows.Input.Cursors.Arrow;
        _pressHost = null;
        _pressGameIcon = null;
        _draggingGameIcon = false;
    }

    private ShellViewModel.HeaderGameIcon? FindGameIcon(DependencyObject? source)
    {
        while (source is not null and not System.Windows.Controls.ItemsControl)
        {
            if (source is FrameworkElement { DataContext: ShellViewModel.HeaderGameIcon icon }) return icon;
            source = VisualTreeHelper.GetParent(source);
        }
        return null;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        try
        {
            DragMove();
        }
        catch
        {
            // 松开鼠标过快时忽略
        }
    }

    private void ToggleMaximize()
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private WindowState _stateBeforeVideoFullscreen = WindowState.Normal;
    private WindowStyle _styleBeforeVideoFullscreen = WindowStyle.SingleBorderWindow;
    private ResizeMode _resizeBeforeVideoFullscreen = ResizeMode.CanResize;
    private Rect _boundsBeforeVideoFullscreen;
    private bool _topmostBeforeVideoFullscreen;
    private Thickness _resizeBorderBeforeVideoFullscreen = new(6);
    private Brush? _backgroundBeforeVideoFullscreen;

    /// <summary>视频页最大化：隐藏左侧导航、页头与窗口边距，并真正覆盖任务栏所在的整块屏幕。</summary>
    public void ToggleVideoFullscreen()
    {
        if (IsVideoFullscreen) ExitVideoFullscreen();
        else EnterVideoFullscreen();
    }

    public bool IsVideoFullscreen { get; private set; }

    public void EnterVideoFullscreen()
    {
        if (IsVideoFullscreen) return;
        _stateBeforeVideoFullscreen = WindowState;
        _styleBeforeVideoFullscreen = WindowStyle;
        _resizeBeforeVideoFullscreen = ResizeMode;
        _boundsBeforeVideoFullscreen = WindowState == WindowState.Normal
            ? new Rect(Left, Top, Width, Height)
            : RestoreBounds;
        _topmostBeforeVideoFullscreen = Topmost;
        _backgroundBeforeVideoFullscreen = Background;
        var chrome = WindowChrome.GetWindowChrome(this);
        if (chrome is not null)
        {
            _resizeBorderBeforeVideoFullscreen = chrome.ResizeBorderThickness;
            chrome.ResizeBorderThickness = new Thickness(0);
        }
        Background = System.Windows.Media.Brushes.Black;
        IsVideoFullscreen = true;
        NavColumn.Width = new GridLength(0);
        HeaderRow.Height = new GridLength(0);
        RootBorder.BorderThickness = new Thickness(0);
        RootBorder.CornerRadius = new CornerRadius(0);

        // 仅最大化只会铺满工作区，任务栏仍会露出来；这里改成无边框 + 显示器物理边界。
        WindowState = WindowState.Normal;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ApplyMonitorBounds();
        // 切换 WindowStyle 后 DWM 可能再按旧尺寸布局一次，延后到本次布局完成再覆盖一次。
        Dispatcher.BeginInvoke(new Action(ApplyMonitorBounds),
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    public void ExitVideoFullscreen()
    {
        if (!IsVideoFullscreen) return;
        IsVideoFullscreen = false;
        NavColumn.Width = new GridLength(72);
        HeaderRow.Height = new GridLength(64);
        RootBorder.BorderThickness = new Thickness(1);
        RootBorder.CornerRadius = new CornerRadius(
            _stateBeforeVideoFullscreen == WindowState.Maximized ? 0 : 10);

        Topmost = _topmostBeforeVideoFullscreen;
        Background = _backgroundBeforeVideoFullscreen ?? (Brush)FindResource("Brush.WindowBg");
        var chrome = WindowChrome.GetWindowChrome(this);
        if (chrome is not null)
            chrome.ResizeBorderThickness = _resizeBorderBeforeVideoFullscreen;
        WindowStyle = _styleBeforeVideoFullscreen;
        ResizeMode = _resizeBeforeVideoFullscreen;
        if (_stateBeforeVideoFullscreen == WindowState.Maximized)
        {
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowState = WindowState.Normal;
            Left = _boundsBeforeVideoFullscreen.Left;
            Top = _boundsBeforeVideoFullscreen.Top;
            Width = _boundsBeforeVideoFullscreen.Width;
            Height = _boundsBeforeVideoFullscreen.Height;
        }
        UpdateMaximizeVisual();
    }

    /// <summary>把窗口定位到当前显示器的完整物理边界（包含任务栏区域）。</summary>
    private void ApplyMonitorBounds()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        var info = new MonitorInfo
        {
            cbSize = Marshal.SizeOf<MonitorInfo>(),
        };
        if (!GetMonitorInfo(monitor, ref info)) return;
        // 无边框窗口仍带 1px 非客户区与 DWM 阴影，正好贴在显示器边界时四边会漏出桌面。
        // 向四周各多铺 FullscreenOverscan 像素，把边框推到屏幕外。
        SetWindowPos(hwnd, HwndTopmost,
            info.rcMonitor.Left - FullscreenOverscan, info.rcMonitor.Top - FullscreenOverscan,
            info.rcMonitor.Right - info.rcMonitor.Left + FullscreenOverscan * 2,
            info.rcMonitor.Bottom - info.rcMonitor.Top + FullscreenOverscan * 2,
            SwpShowWindow | SwpFrameChanged | SwpNoActivate);
    }

    private const int FullscreenOverscan = 10;
    private const int MonitorDefaultToNearest = 2;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpNoActivate = 0x0010;
    private static readonly IntPtr HwndTopmost = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int x, int y, int cx, int cy, uint flags);

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_shell.GoBackCommand.CanExecute(null)) _shell.GoBackCommand.Execute(null);
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e) => _shell.ClearSearch();

    private void SearchInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _ = _shell.SearchAsync();
    }

    // ---------------------------------------------------------------- 关闭 / 托盘

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_allowClose)
        {
            base.OnClosing(e);
            return;
        }

        SaveWindowBounds();

        switch (_settings.CloseAction)
        {
            case "Tray":
                e.Cancel = true;
                HideToTray();
                return;
            case "Ask":
                var choice = DialogService.Ask(
                    "MikoMiko",
                    "要最小化到系统托盘吗？\n选择「退出」将关闭 MikoMiko。",
                    "最小化到托盘", "退出", "取消",
                    MikoIcon.Question, this);
                if (choice == MikoChoice.Cancel)
                {
                    e.Cancel = true;
                    return;
                }
                if (choice == MikoChoice.Primary)
                {
                    e.Cancel = true;
                    HideToTray();
                    return;
                }
                break;
        }

        _allowClose = true;
        _tray?.Dispose();
        _tray = null;
        Application.Current.Shutdown();
    }

    private void SaveWindowBounds()
    {
        _settings.IsMaximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal)
        {
            _settings.WindowWidth = Width;
            _settings.WindowHeight = Height;
            _settings.WindowLeft = Left;
            _settings.WindowTop = Top;
        }
    }

    private void HideToTray()
    {
        _shell.PauseAllPlayback();
        _tray ??= CreateTray();
        _tray.Visible = true;
        Hide();
    }

    private Forms.NotifyIcon CreateTray()
    {
        var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/icon.ico"))?.Stream;
        var icon = stream is null ? SystemIcons.Application : new Icon(stream);

        var menu = new Forms.ContextMenuStrip();
        TrayMenuStyle.Apply(menu);
        var open = TrayMenuStyle.Item("打开主窗口");
        open.Click += (_, _) => ShowFromTray();
        menu.Items.Add(open);
        var exit = TrayMenuStyle.Item("退出程序");
        exit.Click += (_, _) =>
        {
            _allowClose = true;
            if (_tray is not null) _tray.Visible = false;
            Application.Current.Shutdown();
        };
        menu.Items.Add(exit);

        var notify = new Forms.NotifyIcon
        {
            Icon = icon,
            Text = "MikoMiko",
            ContextMenuStrip = menu,
            Visible = true,
        };
        notify.DoubleClick += (_, _) => ShowFromTray();
        notify.BalloonTipTitle = "MikoMiko";
        notify.BalloonTipText = "已最小化到系统托盘，双击图标可恢复窗口。";
        notify.ShowBalloonTip(1500);
        return notify;
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = _settings.IsMaximized ? WindowState.Maximized : WindowState.Normal;
        Activate();
    }

    // ---------------------------------------------------------------- Win32

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int left;
        public int top;
        public int right;
        public int bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x0024)
        {
            AdjustMaximizedBounds(hwnd, lParam, IsVideoFullscreen);
            handled = true;
        }

        // 1.2.00：鼠标侧键（XBUTTON1）在角色详情页等同于「返回该游戏的账号详情页」
        if (msg is 0x020B or 0x020C)
        {
            var xButton = ((int)wParam.ToInt64() >> 16) & 0xFFFF;
            if (xButton == 1)
            {
                var roleCenter = _shell?.MineViewModel?.RoleCenter;
                if (roleCenter is { IsDetailOpen: true })
                {
                    roleCenter.CloseCharacterCommand.Execute(null);
                    handled = true;
                }
            }
        }

        return IntPtr.Zero;
    }

    private static void AdjustMaximizedBounds(IntPtr hwnd, IntPtr lParam, bool fullMonitor)
    {
        var info = Marshal.PtrToStructure<MINMAXINFO>(lParam);
        var monitor = MonitorFromWindow(hwnd, 2);
        if (monitor != IntPtr.Zero)
        {
            var monitorInfo = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref monitorInfo))
            {
                var work = monitorInfo.rcWork;
                var area = monitorInfo.rcMonitor;
                // 视频全屏使用显示器物理边界，普通最大化仍使用工作区（避开任务栏）。
                var target = fullMonitor ? area : work;
                var overscan = fullMonitor ? FullscreenOverscan : 0;
                var areaWidth = Math.Abs(target.Right - target.Left);
                var areaHeight = Math.Abs(target.Bottom - target.Top);
                info.ptMaxPosition.x = Math.Abs(target.Left - area.Left) - overscan;
                info.ptMaxPosition.y = Math.Abs(target.Top - area.Top) - overscan;
                info.ptMaxSize.x = areaWidth + overscan * 2;
                info.ptMaxSize.y = areaHeight + overscan * 2;
                // 关键：Windows 会按 ptMaxTrackSize 限制普通 SetWindowPos 的最大尺寸。
                // 若只把目标尺寸加 padding 而不放开上限，窗口会被裁回显示器大小，
                // 从负坐标铺出去的左/上边有效，右/下边就会各漏一条桌面背景。
                info.ptMaxTrackSize.x = info.ptMaxSize.x;
                info.ptMaxTrackSize.y = info.ptMaxSize.y;
            }
        }

        Marshal.StructureToPtr(info, lParam, true);
    }
}
