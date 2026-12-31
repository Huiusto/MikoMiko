using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MikoMiko.ViewModels;

namespace MikoMiko.Views;

/// <summary>角色管理三页（账号详情 / 全部角色 / 角色详情）的原生界面。</summary>
public partial class GameRoleCenterView : UserControl
{
    private string _wikiWebLoaded = string.Empty; // 保留字段占位，百科区已改为纯说明文案

    // 「我的角色」横排：按住鼠标左键左右拖动即可平移（不需要拖滚动条）
    private ScrollViewer? _railViewer;
    private Point _railOrigin;
    private double _railStartOffset;
    private bool _railDragging;

    /// <summary>界面线程调度器（本视图创建时所在线程），供 VM 把百科区数据回到正确线程。</summary>
    internal static System.Windows.Threading.Dispatcher? UiDispatcher { get; private set; }

    public GameRoleCenterView()
    {
        UiDispatcher = Dispatcher;
        InitializeComponent();
        // 角色详情整页铺满：画布宽固定 1600，高按当前页面的实际宽高比反算，
        // Viewbox 等比缩放后正好贴满可视区（不留上下黑边），仍是一屏、不出纵向滚动条。
        // 注意：必须在布局回合结束后再改尺寸（BeginInvoke），直接在 SizeChanged 里改会打断布局。
        DetailLayer.SizeChanged += (_, e) =>
        {
            var size = e.NewSize;
            if (size.Width < 1 || size.Height < 1) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                var height = Math.Round(1600 * size.Height / size.Width);
                var clamped = Math.Clamp(height, 760, 1200);
                if (Math.Abs(DetailCanvas.Height - clamped) > 0.5) DetailCanvas.Height = clamped;
            }), System.Windows.Threading.DispatcherPriority.Background);
        };
        DataContextChanged += (_, __) =>
        {
            if (DataContext is GameRoleCenterViewModel vm) vm.PropertyChanged += Vm_PropertyChanged;
        };

        // 全部角色页的搜索框：有输入就收起占位提示。
        CharacterSearchBox.TextChanged += (_, __) =>
            CharacterSearchHint.Visibility = string.IsNullOrEmpty(CharacterSearchBox.Text)
                ? Visibility.Visible : Visibility.Collapsed;

        // 整页都能滚：鼠标停在任何位置（含顶栏、角色横排、词条卡上）滚轮都滚当前这一页。
        PreviewMouseWheel += OnPreviewMouseWheel;
    }

    /// <summary>当前显示的纵向滚动容器（账号页 / 全部角色页各一个；角色详情页是一屏不滚）。</summary>
    private ScrollViewer? ActiveScroller =>
        AccountScroll.Visibility == Visibility.Visible ? AccountScroll
        : AllScroll.Visibility == Visibility.Visible ? AllScroll
        : null;

    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var scroller = ActiveScroller;
        if (scroller is null || e.Delta == 0) return;
        // 内层如果有能纵向滚动的容器（例如词条列表自己带滚动条），优先让它自己滚。
        if (FindInnerScrollable(e.OriginalSource as DependencyObject) is not null) return;

        var max = Math.Max(0, scroller.ExtentHeight - scroller.ViewportHeight);
        if (max <= 0) return;
        e.Handled = true;
        var target = Math.Clamp(scroller.VerticalOffset - e.Delta * 0.65, 0, max);
        scroller.ScrollToVerticalOffset(target);
    }

    /// <summary>向上找「还没滚到底、能继续纵向滚」的内层 ScrollViewer（排除整页那个本身）。</summary>
    private ScrollViewer? FindInnerScrollable(DependencyObject? node)
    {
        for (; node is not null; node = System.Windows.Media.VisualTreeHelper.GetParent(node))
        {
            if (node is not ScrollViewer sv || ReferenceEquals(sv, ActiveScroller)) continue;
            if (sv.ScrollableHeight > 0) return sv;
        }
        return null;
    }

    /// <summary>开发期截图用：设置 MIKOMIKO_SHOT_SCROLL=wiki|entry 时，百科区一有数据就把它滚到可见位置。</summary>
    private void Vm_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        var mode = System.Environment.GetEnvironmentVariable("MIKOMIKO_SHOT_SCROLL");
        if (string.IsNullOrEmpty(mode)) return;
        if (e.PropertyName is nameof(GameRoleCenterViewModel.WikiState) or nameof(GameRoleCenterViewModel.WikiDetailOpen)
            or nameof(GameRoleCenterViewModel.HasWikiEntries) or nameof(GameRoleCenterViewModel.ShowWikiEntries))
        {
            Dispatcher.BeginInvoke(new System.Action(() =>
            {
                if (mode == "entry")
                {
                    // 词条正文现在是独立页面，不需要再滚到某个位置
                }
                else
                {
                    WikiAnchor.BringIntoView();
                }
            }), System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    /// <summary>「我的角色」横排：按下左键记住起点，移动超过 8px 才当拖动，否则仍算点击角色卡。</summary>
    private void Rail_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ScrollViewer viewer || viewer.ScrollableWidth <= 0) return;
        // 点在滚动条上就交给滚动条自己，别和拖动逻辑打架
        for (var node = e.OriginalSource as DependencyObject; node is not null; node = System.Windows.Media.VisualTreeHelper.GetParent(node))
        {
            if (node is System.Windows.Controls.Primitives.ScrollBar) return;
        }
        _railViewer = viewer;
        _railOrigin = e.GetPosition(viewer);
        _railStartOffset = viewer.HorizontalOffset;
        _railDragging = false;
    }

    private void Rail_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_railViewer is null || e.LeftButton != MouseButtonState.Pressed) return;
        var delta = e.GetPosition(_railViewer).X - _railOrigin.X;

        if (!_railDragging)
        {
            if (Math.Abs(delta) < 8) return; // 长按期间的轻微抖动不算拖动
            _railDragging = true;
            _railViewer.CaptureMouse();
        }

        var target = Math.Clamp(_railStartOffset - delta, 0, _railViewer.ScrollableWidth);
        _railViewer.ScrollToHorizontalOffset(target);
        e.Handled = true; // 拖动期间不再把移动交给角色卡
    }

    /// <summary>松开/丢失捕获：只有真拖动过才吃掉这次抬起，避免误触发角色卡点击。</summary>
    private void Rail_EndDrag(object sender, RoutedEventArgs e)
    {
        if (_railViewer is null) return;
        if (_railDragging)
        {
            _railViewer.ReleaseMouseCapture();
            if (e is MouseButtonEventArgs) e.Handled = true;
        }
        _railViewer = null;
        _railDragging = false;
    }

    /// <summary>百科频道页签切换：交给 VM 拉该频道的词条列表。</summary>
    private void WikiChannel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not GameRoleCenterViewModel vm) return;
        if (WikiChannelList.SelectedItem is not MikoMiko.Models.WikiChannel channel) return;
        if (ReferenceEquals(vm.WikiChannel, channel)) return;
        _ = vm.SelectWikiChannelCommand.ExecuteAsync(channel);
    }

    /// <summary>崩坏学园2 的百科区：官方没有可读百科数据，这里只给如实说明（不伪造内容）。</summary>
    private void WikiWeb_Loaded(object sender, System.Windows.RoutedEventArgs e)
    {
        // 说明文案是静态 XAML，这里不再去内嵌任何网页。
    }
}
