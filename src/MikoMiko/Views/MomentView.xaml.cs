using MikoMiko.Models;
using MikoMiko.ViewModels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MikoMiko.Views;

public partial class MomentView : UserControl
{
    private readonly MomentViewModel _vm;

    public MomentView(MomentViewModel viewModel)
    {
        InitializeComponent();
        _vm = viewModel;
        DataContext = viewModel;
        MomentScroll.ScrollChanged += OnMomentScrollChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private System.Windows.Threading.DispatcherTimer? _autoRefresh;

    /// <summary>0.1.83：关注页在后台每 1 小时自动同步一次关注用户的最新动态。</summary>
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _autoRefresh ??= new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromHours(1),
        };
        _autoRefresh.Tick -= OnAutoRefreshTick;
        _autoRefresh.Tick += OnAutoRefreshTick;
        _autoRefresh.Start();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => _autoRefresh?.Stop();

    private async void OnAutoRefreshTick(object? sender, EventArgs e)
    {
        if (!_vm.NeedsLogin) await _vm.LoadAsync();
    }

    /// <summary>0.1.83：滑到接近底部时继续加载更早的动态（默认每个用户先显示最新 5 条）。</summary>
    private async void OnMomentScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange <= 0) return;
        if (MomentScroll.VerticalOffset + MomentScroll.ViewportHeight < MomentScroll.ExtentHeight - 320) return;
        await _vm.LoadMoreAsync();
    }

    /// <summary>点击动态里的头像或昵称：打开该用户的米游社主页。</summary>
    private void MomentAuthor_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MomentItem moment })
        {
            _vm.OpenMomentAuthorCommand.Execute(moment);
            e.Handled = true;
        }
    }

    private void BackToTop_Click(object sender, RoutedEventArgs e) => MomentScroll.ScrollToTop();

    private void FloatingRefresh_Click(object sender, RoutedEventArgs e)
    {
        MomentScroll.ScrollToTop();
        _vm.RefreshCommand.Execute(null);
    }
}
