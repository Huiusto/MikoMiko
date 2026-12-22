using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using MikoMiko.ViewModels;

namespace MikoMiko.Views;

/// <summary>
/// 首页「追番/影视」页：未下载时是下载页（大蓝按钮），下载中显示真实进度，
/// 下载完成后进入模块内容页（片库、搜索、我的追番），页内可带确认地卸载模块。
/// 源码彩蛋：这个页面里藏着几只颜文字，找到它们算你厉害 (๑•̀ㅂ•́)و✧
/// </summary>
public partial class AnimeView : UserControl
{
    private readonly AnimeViewModel _viewModel;
    private DispatcherTimer? _toastTimer;
    private DispatcherTimer? _noResourceTimer;

    public AnimeView(AnimeViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        Loaded += (_, _) => ScrollToTop();
        viewModel.PropertyChanged += OnViewModelChanged;
        Unloaded += (_, _) => viewModel.PropertyChanged -= OnViewModelChanged;
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AnimeViewModel.IsMorePage) or nameof(AnimeViewModel.IsInstalled)
            or nameof(AnimeViewModel.IsSearching) or nameof(AnimeViewModel.IsWatchlistPage))
            ScrollToTop();

        if (e.PropertyName == nameof(AnimeViewModel.NoResourceShown))
        {
            if (_viewModel.NoResourceShown) StartNoResourceTimer();
            else StopNoResourceTimer();
        }
    }

    /// <summary>暂无可用资源轻提示：约 2.8 秒后自动收起，非模态、不拦截点击。</summary>
    private void StartNoResourceTimer()
    {
        _noResourceTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.8) };
        _noResourceTimer.Stop();
        _noResourceTimer.Tick -= NoResourceTimer_Tick;
        _noResourceTimer.Tick += NoResourceTimer_Tick;
        _noResourceTimer.Start();
    }

    private void NoResourceTimer_Tick(object? sender, EventArgs e)
    {
        StopNoResourceTimer();
        _viewModel.NoResourceShown = false;
    }

    private void StopNoResourceTimer() => _noResourceTimer?.Stop();

    private void AnimeScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange > 0 && Math.Abs(e.VerticalChange) < 0.5) return;
        if (_viewModel.IsMorePage || _viewModel.IsWatchlistPage) return;
        if (AnimeScroll.ScrollableHeight - AnimeScroll.VerticalOffset < 420)
            _viewModel.LoadMoreHome();
    }

    private void Top_Click(object sender, RoutedEventArgs e)
        => ScrollToTop();

    public void ResetScroll()
    {
        Keyboard.ClearFocus();
        AnimeScroll.UpdateLayout();
        AnimeScroll.ScrollToVerticalOffset(0);
        Dispatcher.BeginInvoke(() => AnimeScroll.ScrollToVerticalOffset(0), DispatcherPriority.Loaded);
    }

    private void ScrollToTop()
    {
        Dispatcher.BeginInvoke(() =>
        {
            Keyboard.ClearFocus();
            AnimeScroll.ScrollToVerticalOffset(0);
        }, DispatcherPriority.ApplicationIdle);
    }

    private void AnimeSearch_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        if (_viewModel.SearchCommand.CanExecute(null)) _viewModel.SearchCommand.Execute(null);
        e.Handled = true;
    }

    // ---- 以下是 ShellViewModel 对这个页面的约定接口（原 AnimeHubView 的同名方法）----

    /// <summary>轻提示：播放器打开 / 缓冲 / 失败等信息，2.4 秒后自动收起。</summary>
    public void ShowToast(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        ToastText.Text = message;
        ToastPanel.Visibility = Visibility.Visible;
        _toastTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.4) };
        _toastTimer.Stop();
        _toastTimer.Tick -= ToastTimer_Tick;
        _toastTimer.Tick += ToastTimer_Tick;
        _toastTimer.Start();
    }

    private void ToastTimer_Tick(object? sender, EventArgs e)
    {
        _toastTimer?.Stop();
        ToastPanel.Visibility = Visibility.Collapsed;
    }

    /// <summary>打开播放器覆盖层时挂起本页的点击，避免误触 (￣ω￣;)</summary>
    public void Suspend()
    {
        IsHitTestVisible = false;
        HideToast();
    }

    public void Resume() => IsHitTestVisible = true;

    public void Shutdown()
    {
        HideToast();
        StopNoResourceTimer();
        _toastTimer?.Stop();
        // 离开页签时顺手把卸载确认框收起来，下次进来不会还挂着。
        if (_viewModel.IsUninstallConfirmOpen) _viewModel.CancelUninstallCommand.Execute(null);
    }

    private void HideToast()
    {
        _toastTimer?.Stop();
        ToastPanel.Visibility = Visibility.Collapsed;
    }

    /// <summary>截图 / 调试探测用：未下载时模拟点一下大按钮开始下载。</summary>
    public void DebugTap(double x, double y)
    {
        if (_viewModel.IsInstalled || _viewModel.IsDownloading) return;
        if (_viewModel.DownloadModuleCommand.CanExecute(null))
            _viewModel.DownloadModuleCommand.Execute(null);
    }
}