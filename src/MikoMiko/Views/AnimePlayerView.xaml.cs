using Microsoft.Web.WebView2.Core;
using MikoMiko.Controls;
using MikoMiko.Services;
using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Threading;

namespace MikoMiko.Views;

/// <summary>
/// 追番/影视的软件内播放器：左侧视频、右侧详情与线路/选集。
/// 只接收解析后的视频流，不加载第三方站点网页；切换网站、线路或选集时重新取流并复用同一个 WebView。
/// </summary>
public partial class AnimePlayerView : UserControl
{
    /// <summary>
    /// 右侧详情面板（简介 / 线路 / 选集 / 热门评论）的滚轮滚动：
    /// 指针下若还有能沿同方向继续滚动的内层列表（选集、热门评论），交给它自己滚；
    /// 其余情况一律直接滚动外层详情面板并吃掉事件，避免被外层容器或内层禁用滚动的列表吞掉导致滚轮没反应。
    /// </summary>
    private void DetailScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer outer) return;
        e.Handled = true;
        if (e.Delta == 0) return;

        for (var node = e.OriginalSource as DependencyObject; node is not null && !ReferenceEquals(node, outer);
             node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
        {
            if (node is not ScrollViewer inner || inner.ScrollableHeight <= 0.5) continue;
            var innerCanMove = e.Delta > 0 ? inner.VerticalOffset > 0.5 : inner.VerticalOffset < inner.ScrollableHeight - 0.5;
            if (innerCanMove)
            {
                var innerStep = Math.Max(40, inner.ViewportHeight * 0.12) * Math.Min(3.0, Math.Abs(e.Delta) / 120.0);
                inner.ScrollToVerticalOffset(Math.Clamp(inner.VerticalOffset + (e.Delta > 0 ? -innerStep : innerStep), 0, inner.ScrollableHeight));
                return;
            }
        }

        if (outer.ScrollableHeight <= 0.5) return;
        var step = Math.Max(56, outer.ViewportHeight * 0.12) * Math.Min(3.0, Math.Abs(e.Delta) / 120.0);
        outer.ScrollToVerticalOffset(Math.Clamp(outer.VerticalOffset + (e.Delta > 0 ? -step : step), 0, outer.ScrollableHeight));
    }

    private readonly AnimeStreamService _streams = new();
    private readonly BilibiliAnimeService _bilibili = new();
    private readonly AnimeCatalogService _catalog = new();
    private readonly AnimeFollowService _follows;
    private readonly AnimeDanmakuService _danmaku;
    private CancellationTokenSource? _probeCts;
    private CancellationTokenSource? _providerProbeCts;
    private bool _providersExpanded;
    private readonly IReadOnlyList<AnimeProvider> _providers;
    /// <summary>「查询网站」当前展示的站点：探测后没有资源的站点直接从列表移除，不再展示红 ✕。</summary>
    private readonly ObservableCollection<AnimeProvider> _visibleProviders = new();
    private AnimePlayback _playback;
    private string _referer;
    private string _providerName = string.Empty;
    private bool _initialized;
    private bool _webReady;
    private bool _syncSelection;
    private bool _syncProvider;
    private bool _providerReady;
    private bool _switching;
    private bool _isFollowing;
    private bool _disposed;
    private bool _anime4K;
    private bool _windowFullscreen;
    private GridLength _detailWidthBeforeFullscreen = new(420);

    private readonly AnimeDownloadService _downloadService = new();
    private readonly ObservableCollection<AnimeDownloadTask> _downloadTasks = new();

    // 0.1.99 弹幕同步：B 站直连自带官方弹幕，第三方源按片名到 B 站匹配后拉取该集弹幕文件。
    private readonly AnimeWebDanmakuService _webDanmaku = new();
    private List<AnimeDanmakuItem> _danmakuItems = new();
    private int _danmakuRequestId;
    private bool _danmakuOn = true;
    private string _danmakuSource = "none";
    private AnimePlayback? _danmakuLoadedPlayback;

    public AnimePlayerView(AnimePlayback playback, IReadOnlyList<AnimeProvider> providers,
        AnimeFollowService follows, AnimeDanmakuService danmaku, Action? closeRequested = null,
        bool anime4K = false)
    {
        _danmakuOn = App.SettingsService.Current.ShowDanmaku;
        InitializeComponent();
        _playback = playback;
        _follows = follows;
        _danmaku = danmaku;
        _providers = providers;
        _referer = playback.Referer;
        _anime4K = anime4K;
        // B 站直连播放时官方弹幕已经在 playback.Danmaku 里，先塞进首帧 HTML；第三方源等网页加载后再异步拉取。
        if (playback.Danmaku is { Count: > 0 })
        {
            _danmakuItems = playback.Danmaku
                .Where(d => !string.IsNullOrWhiteSpace(d.Text))
                .Select(d => new AnimeDanmakuItem { TimeMs = Math.Max(0, d.TimeMs), Text = d.Text.Trim(), Color = "#FFFFFF", Mode = 1 })
                .OrderBy(d => d.TimeMs)
                .Take(3000)
                .ToList();
            _danmakuSource = "bilibili-official";
        }
        CloseRequested = closeRequested;
        Anime4KToggle.IsChecked = anime4K;

        UpdateHeader();
        UpdateDetails();
        UpdateComments();
        InitializeProviderList();
        InitializeSources();
        ProbeSourcesAsync(_playback.Details?.Sources);
        _ = ProbeProvidersAsync();
        UpdateFollowState();
        Unloaded += (_, _) =>
        {
            _probeCts?.Cancel();
            _providerProbeCts?.Cancel();
            if (_windowFullscreen && Window.GetWindow(this) is MainWindow window)
                window.ExitVideoFullscreen();
        };
    }

    /// <summary>播放源列表：后台探测每条线路首集直链，实测拿不到可播流的线路标记为不可用（内部缓存与自动换站依据）。</summary>
    private void ProbeSourcesAsync(IReadOnlyList<AnimeSource>? sources)
    {
        _probeCts?.Cancel();
        if (sources is null || sources.Count == 0 || _playback.IsBilibili) return;
        var targets = sources
            .Where(s => s.Episodes.Count > 0 && !string.IsNullOrWhiteSpace(s.Episodes[0].StreamUrl))
            .ToList();
        if (targets.Count == 0) return;

        var cts = new CancellationTokenSource();
        _probeCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                using var gate = new SemaphoreSlim(3);
                var tasks = targets.Select(async source =>
                {
                    await gate.WaitAsync(cts.Token).ConfigureAwait(false);
                    try
                    {
                        if (cts.IsCancellationRequested) return;
                        var ok = await AnimeAvailabilityService.ProbeStreamAsync(source.Episodes[0].StreamUrl, cts.Token).ConfigureAwait(false);
                        if (cts.IsCancellationRequested) return;
                        _ = Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (!cts.IsCancellationRequested) source.IsUnavailable = !ok;
                        }));
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch
                    {
                    }
                    finally
                    {
                        gate.Release();
                    }
                }).ToList();
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch
            {
            }
        });
    }

    /// <summary>
    /// 展开 / 收回「查询网站」：默认两排横向滚动（自带可见滑块）；
    /// 点「显示全部」后改为 WrapPanel 纵向换行，列表在下方自然撑开显示全部站点、把后面的区块往下推，不遮挡任何内容。
    /// </summary>
    private void ToggleProviders_Click(object sender, RoutedEventArgs e)
    {
        SetProvidersExpanded(!_providersExpanded);
    }

    private void SetProvidersExpanded(bool expanded)
    {
        _providersExpanded = expanded;
        if (ProviderList is null) return;

        var panelKey = expanded ? "ProviderWrapPanel" : "ProviderTwoRowPanel";
        if (FindResource(panelKey) is ItemsPanelTemplate panel)
            ProviderList.ItemsPanel = panel;
        ScrollViewer.SetHorizontalScrollBarVisibility(ProviderList,
            expanded ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(ProviderList, ScrollBarVisibility.Disabled);
        ToggleProvidersButton.Content = expanded ? "关闭展开" : "显示全部";
        ToggleProvidersButton.ToolTip = expanded ? "收回为两排" : "展开查看全部网站";

        // 切换 ItemsPanel 后强制重新生成条目容器，保证布局立即按新面板重算。
        var selected = ProviderList.SelectedItem;
        ProviderList.ItemsSource = null;
        ProviderList.ItemsSource = _visibleProviders;
        ProviderList.SelectedItem = selected;
        ProviderList.UpdateLayout();
        DetailScroll?.UpdateLayout();
    }

    /// <summary>开发期截图：设置「查询网站」展开 / 收起状态。</summary>
    public void DebugSetProvidersExpanded(bool expanded) => SetProvidersExpanded(expanded);

    /// <summary>开发期截图：像点击「下载」一样弹出「选集下载选择」弹窗（非模态 Show，不阻塞截图流程）。</summary>
    /// <summary>1.0.80 取证：调试打开选集下载弹窗后保留引用，便于按弹窗窗口截图。</summary>
    public AnimeDownloadDialog? DebugDownloadDialog { get; private set; }

    public void DebugOpenDownloadDialog()
    {
        try
        {
            var sources = _playback.Details?.Sources;
            if (sources is null || sources.Count == 0) return;
            var source = sources[0];
            var episodes = source.Episodes;
            if (episodes.Count == 0) return;

            var showTitle = string.IsNullOrWhiteSpace(_playback.Title) ? "未命名" : _playback.Title;
            var showDir = _downloadService.ResolveShowDirectory(showTitle);
            var tasks = AnimeDownloadService.CreateTasks(source, _playback.CatalogItem, showTitle, showDir);
            var dialog = new AnimeDownloadDialog(showTitle, tasks) { Owner = Window.GetWindow(this) };
            dialog.SizeProbe = (list, ct) => _downloadService.ProbeSizesAsync(list, _playback, ct);
            dialog.Show();
            DebugDownloadDialog = dialog;
            try
            {
                System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "miko-anime-dl.log"),
                    $"{DateTime.Now:HH:mm:ss} dialog-shown visible={dialog.IsVisible} left={dialog.Left:0} top={dialog.Top:0} w={dialog.ActualWidth:0} h={dialog.ActualHeight:0}{Environment.NewLine}");
            }
            catch { }
        }
        catch
        {
            // 调试弹窗失败忽略。
        }
    }

    /// <summary>开发期截图：把「查询网站」横向滚动到指定偏移（模拟拖动滑块后查看后面的站点）。</summary>
    public void DebugScrollProviders(double offset)
    {
        var sv = FindDescendant<ScrollViewer>(ProviderList);
        sv?.ScrollToHorizontalOffset(offset);
        ProviderList.UpdateLayout();
    }

    /// <summary>开发期截图：返回「查询网站」区域的实测布局摘要（滚动范围、滑块宽度、面板类型），写进截图日志作为证据。</summary>
    public string DebugDescribeProviders()
    {
        var sv = FindDescendant<ScrollViewer>(ProviderList);
        var bar = sv?.Template.FindName("PART_HorizontalScrollBar", sv) as System.Windows.Controls.Primitives.ScrollBar;
        var track = bar?.Template.FindName("PART_Track", bar) as System.Windows.Controls.Primitives.Track;
        var thumbW = track?.Thumb?.ActualWidth ?? 0;
        var panel = FindDescendant<System.Windows.Controls.Primitives.UniformGrid>(ProviderList) is not null ? "UniformGrid2"
            : FindDescendant<WrapPanel>(ProviderList) is not null ? "WrapPanel" : "unknown";
        var svInfo = sv is null
            ? "scrollviewer=null"
            : $"extent={sv.ExtentWidth:F0} viewport={sv.ViewportWidth:F0} scrollable={sv.ScrollableWidth:F0} offset={sv.HorizontalOffset:F0} hbar={sv.ComputedHorizontalScrollBarVisibility} vbar={sv.ComputedVerticalScrollBarVisibility}";
        var barInfo = bar is null
            ? "hbar=null"
            : $"hbarH={bar.ActualHeight:F0} hbarVis={bar.Visibility} thumbW={thumbW:F0}";
        return $"expanded={_providersExpanded} count={_visibleProviders.Count} listW={ProviderList.ActualWidth:F0} listH={ProviderList.ActualHeight:F0} panel={panel} {svInfo} {barInfo}";
    }

    /// <summary>
    /// 开发期截图 / 探针：切换弹幕开关。走与真实点击右下角弹幕按钮完全相同的路径（JS 点击 → 切层 → 回传消息 → 写回设置持久化）。
    /// </summary>
    public void DebugSetDanmaku(bool on)
    {
        _danmakuOn = on;
        if (!_webReady) return;
        try
        {
            var flag = on ? "true" : "false";
            _ = Web.CoreWebView2.ExecuteScriptAsync(
                $"(function(){{ if (window.mikoDanmakuCurrent && window.mikoDanmakuCurrent() !== {flag}) {{ document.getElementById('dmToggle').click(); }} }})()");
        }
        catch
        {
            // 调试切弹幕失败忽略。
        }
    }

    /// <summary>开发期探针：读取播放器网页里弹幕层的实时状态（开关、载入条数、当前在屏条数、播放进度）。</summary>
    public async Task<string> DebugQueryDanmakuAsync()
    {
        var js = "not-ready";
        try
        {
            if (_webReady)
                js = await Web.CoreWebView2.ExecuteScriptAsync("window.mikoDanmakuState ? window.mikoDanmakuState() : ''");
        }
        catch
        {
            js = "error";
        }
        return $"on={_danmakuOn} source={_danmakuSource} items={_danmakuItems.Count} js={js}";
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var found = FindDescendant<T>(child);
            if (found is not null) return found;
        }
        return null;
    }

    /// <summary>打开视频后自动并发检索所有站点：同名资源标蓝 ✓，查不到的站点直接移出列表；切换视频取消上一轮。</summary>
    private async Task ProbeProvidersAsync()
    {
        _providerProbeCts?.Cancel();
        var cts = new CancellationTokenSource();
        _providerProbeCts = cts;

        var title = _playback.Title ?? string.Empty;
        var targets = _providers.Where(p => !string.IsNullOrWhiteSpace(p.Search)).ToList();
        _visibleProviders.Clear();
        foreach (var p in _providers)
        {
            // 没有可检索的站点（或标题为空）时不重置已有徽标，避免无意义地清空。
            if (targets.Count > 0 && !string.IsNullOrWhiteSpace(title))
            {
                p.IsChecking = false;
                p.HasResource = false;
                p.IsUnavailable = false;
            }
            _visibleProviders.Add(p);
        }

        if (targets.Count == 0 || string.IsNullOrWhiteSpace(title))
        {
            ProviderProbeStatus.Text = string.Empty;
            return;
        }

        var done = 0;
        var found = 0;
        ProviderProbeStatus.Text = $"正在查询 0/{targets.Count}…";
        try
        {
            using var gate = new SemaphoreSlim(4);
            var tasks = targets.Select(async provider =>
            {
                await gate.WaitAsync(cts.Token).ConfigureAwait(false);
                try
                {
                    if (cts.IsCancellationRequested) return;
                    await Dispatcher.BeginInvoke(new Action(() => provider.IsChecking = true));
                    var results = await _catalog.SearchAsync(new[] { provider }, title, cts.Token).ConfigureAwait(false);
                    if (cts.IsCancellationRequested) return;
                    var has = MatchTitle(results, title) is not null;
                    if (has) Interlocked.Increment(ref found);
                    await Dispatcher.BeginInvoke(new Action(() =>
                    {
                        provider.HasResource = has;
                        provider.IsUnavailable = !has;
                        provider.IsChecking = false;
                        if (!has) RemoveVisibleProvider(provider);
                    }));
                }
                catch (OperationCanceledException)
                {
                }
                catch
                {
                    await Dispatcher.BeginInvoke(new Action(() =>
                    {
                        provider.HasResource = false;
                        provider.IsUnavailable = true;
                        provider.IsChecking = false;
                        RemoveVisibleProvider(provider);
                    }));
                }
                finally
                {
                    Interlocked.Increment(ref done);
                    gate.Release();
                    await Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (cts.IsCancellationRequested) return;
                        ProviderProbeStatus.Text = $"正在查询 {done}/{targets.Count}…";
                    }));
                }
            }).ToList();
            await Task.WhenAll(tasks).ConfigureAwait(false);
            if (!cts.IsCancellationRequested)
                ProviderProbeStatus.Text = $"已查询 {targets.Count} 站 · {found} 个有资源";
        }
        catch
        {
            // 探测异常不打断播放。
        }
    }

    /// <summary>按规范化标题精确 / 包含匹配，判断站点是否有同一部作品。</summary>
    private static AnimeItem? MatchTitle(List<AnimeItem> results, string title)
    {
        var target = NormalizeTitle(title);
        if (target.Length == 0) return results.FirstOrDefault();
        return results.FirstOrDefault(i => NormalizeTitle(i.Title) == target)
            ?? results.FirstOrDefault(i => NormalizeTitle(i.Title).Contains(target, StringComparison.OrdinalIgnoreCase)
                || target.Contains(NormalizeTitle(i.Title), StringComparison.OrdinalIgnoreCase))
            ?? results.FirstOrDefault();
    }

    public Action? CloseRequested { get; set; }

    private void Anime4K_Toggled(object sender, RoutedEventArgs e)
    {
        _anime4K = Anime4KToggle.IsChecked == true;
        UpdateHeader();
        if (!_webReady) return;
        _ = Web.CoreWebView2.ExecuteScriptAsync(
            $"window.mikoSetAnime4K({(_anime4K ? "true" : "false")})");
    }

    /// <summary>壳层关闭播放器时调用，确保 WebView 释放、声音立即停止。</summary>
    public void Shutdown()
    {
        if (_disposed) return;
        _disposed = true;
        try { Web.Dispose(); } catch { /* 窗口已关闭时忽略 */ }
    }

    /// <summary>最小化 / 切页 / 打开其他页面时暂停视频。</summary>
    public void PausePlayback()
    {
        if (!_webReady || _disposed) return;
        try { _ = Web.CoreWebView2.ExecuteScriptAsync("window.mikoPause && window.mikoPause()"); } catch { }
    }

    private void InitializeProviderList()
    {
        var currentName = _playback.CatalogItem?.Source ?? _playback.Source;
        _syncProvider = true;
        _visibleProviders.Clear();
        foreach (var provider in _providers) _visibleProviders.Add(provider);
        ProviderList.ItemsSource = _visibleProviders;
        var current = _providers.FirstOrDefault(p =>
            string.Equals(p.Name, currentName, StringComparison.OrdinalIgnoreCase));
        ProviderList.SelectedItem = current;
        _syncProvider = false;
        _providerName = current?.Name ?? currentName;

        if (_providers.Count == 0)
            ProviderSection.Visibility = Visibility.Collapsed;
        else
            Loaded += (_, _) => Dispatcher.BeginInvoke(() => _providerReady = true, DispatcherPriority.ApplicationIdle);
    }

    /// <summary>没有资源的站点直接从「查询网站」列表移除；当前正在播放的站点保留展示。</summary>
    private void RemoveVisibleProvider(AnimeProvider provider)
    {
        if (provider is null) return;
        if (string.Equals(provider.Name, _providerName, StringComparison.OrdinalIgnoreCase)) return;
        _visibleProviders.Remove(provider);
    }

    private void InitializeSources()
    {
        var details = _playback.Details;
        var sources = details?.Sources;
        if (sources is null || sources.Count == 0)
        {
            SourceList.ItemsSource = null;
            EpisodeList.ItemsSource = null;
            SourceList.Visibility = Visibility.Collapsed;
            EpisodeList.Visibility = Visibility.Collapsed;
            EpisodeInfoText.Text = _playback.Episode;
            EpisodeCountText.Text = string.Empty;
            return;
        }

        _syncSelection = true;
        SourceList.ItemsSource = sources;
        var selected = _playback.SelectedSource;
        var index = selected is null ? 0 : Math.Max(0, sources.IndexOf(selected));
        if (index >= sources.Count) index = 0;
        SourceList.SelectedIndex = index;
        UpdateEpisodes(sources[index], _playback.SelectedEpisode);
        _syncSelection = false;

        SourceList.Visibility = sources.Count == 1 ? Visibility.Collapsed : Visibility.Visible;
        EpisodeList.Visibility = Visibility.Visible;
    }

    private void UpdateEpisodes(AnimeSource source, AnimeEpisode? selected)
    {
        _syncSelection = true;
        EpisodeList.ItemsSource = source.Episodes;
        var episode = selected;
        if (episode is null || !source.Episodes.Contains(episode))
        {
            episode = source.Episodes.FirstOrDefault(e => e.Order == (selected?.Order ?? -1))
                      ?? source.Episodes.FirstOrDefault();
        }

        EpisodeList.SelectedItem = episode;
        EpisodeCountText.Text = source.Episodes.Count == 0 ? "暂无剧集" : $"共 {source.Episodes.Count} 集";
        EpisodeInfoText.Text = episode?.Name ?? "选集";
        _syncSelection = false;
    }

    private async void Providers_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncProvider || _switching || !_providerReady) return;
        if (ProviderList.SelectedItem is not AnimeProvider provider) return;
        if (string.Equals(provider.Name, _providerName, StringComparison.OrdinalIgnoreCase)) return;
        await SwitchProviderAsync(provider);
    }

    private async Task SwitchProviderAsync(AnimeProvider provider)
    {
        if (_switching || _disposed) return;
        var item = _playback.CatalogItem;
        if (item is null)
        {
            ProviderList_Select(_providerName);
            SwitchStatus.Text = "缺少作品信息，暂时无法查询其他网站。";
            return;
        }

        _switching = true;
        SwitchStatus.Text = $"正在从 {provider.Name} 查询《{_playback.Title}》…";
        LoadingText.Text = $"正在查询 {provider.Name}…";
        LoadingPanel.Visibility = Visibility.Visible;
        var previousProvider = _providerName;
        try
        {
            var results = await _catalog.SearchAsync(new[] { provider }, _playback.Title, CancellationToken.None);
            if (results.Count == 0)
            {
                provider.IsUnavailable = true;
                RemoveVisibleProvider(provider);
                ProviderList_Select(previousProvider);
                SwitchStatus.Text = $"{provider.Name} 没有查询到这部作品，可以换一个网站。";
                return;
            }

            var target = NormalizeTitle(_playback.Title);
            var best = results.FirstOrDefault(i => NormalizeTitle(i.Title) == target)
                       ?? results.FirstOrDefault(i =>
                           NormalizeTitle(i.Title).Contains(target, StringComparison.OrdinalIgnoreCase) ||
                           target.Contains(NormalizeTitle(i.Title), StringComparison.OrdinalIgnoreCase))
                       ?? results[0];

            var next = await _streams.ResolveAsync(best);
            if (next is null || string.IsNullOrWhiteSpace(next.StreamUrl))
            {
                provider.IsUnavailable = true;
                RemoveVisibleProvider(provider);
                ProviderList_Select(previousProvider);
                SwitchStatus.Text = $"{provider.Name} 找到了《{best.Title}》，但暂时取不到视频，可以换一个网站。";
                return;
            }

            provider.IsUnavailable = false;
            _providerName = provider.Name;
            await ApplyPlaybackAsync(next);
            SwitchStatus.Text = $"已切换到 {provider.Name} · {best.Title}";
        }
        catch
        {
            provider.IsUnavailable = true;
            RemoveVisibleProvider(provider);
            ProviderList_Select(previousProvider);
            SwitchStatus.Text = "网站查询失败，请稍后重试。";
        }
        finally
        {
            LoadingPanel.Visibility = Visibility.Collapsed;
            _switching = false;
        }
    }

    private void ProviderList_Select(string providerName)
    {
        _syncProvider = true;
        ProviderList.SelectedItem = _providers.FirstOrDefault(p =>
            string.Equals(p.Name, providerName, StringComparison.OrdinalIgnoreCase));
        _syncProvider = false;
    }

    /// <summary>切换选集时的去重键：MacCMS 直链集没有详情页地址，回退到直链或集名。</summary>
    private static string EpisodeKey(AnimeEpisode? episode)
    {
        if (episode is null) return string.Empty;
        if (!string.IsNullOrWhiteSpace(episode.PageUrl)) return episode.PageUrl;
        if (!string.IsNullOrWhiteSpace(episode.StreamUrl)) return episode.StreamUrl;
        return episode.Name;
    }

    private static string NormalizeTitle(string title)
        => Regex.Replace(title ?? string.Empty, @"[\s:：·\.\-—!！?？,，。()（）\[\]【】《》]", string.Empty);

    private async void Sources_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncSelection || _initialized == false) return;
        if (SourceList.SelectedItem is not AnimeSource source) return;

        var previousOrder = _playback.SelectedEpisode?.Order ?? 0;
        var target = source.Episodes.FirstOrDefault(x => x.Order == previousOrder)
                     ?? source.Episodes.FirstOrDefault();
        UpdateEpisodes(source, target);
        if (target is not null) await SwitchAsync(source, target);
    }

    private async void Episodes_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncSelection) return;
        if (SourceList.SelectedItem is not AnimeSource source) return;
        if (EpisodeList.SelectedItem is not AnimeEpisode episode) return;
        await SwitchAsync(source, episode);
    }

    private async Task SwitchAsync(AnimeSource source, AnimeEpisode episode)
    {
        if (_switching) return;
        if (_playback.Details is null) return;

        var item = _playback.CatalogItem;
        if (item is null)
        {
            SwitchStatus.Text = "缺少作品信息，暂时无法切换剧集。";
            return;
        }

        // 同一线路的同一集不重复请求。
        if (string.Equals(EpisodeKey(_playback.SelectedEpisode), EpisodeKey(episode), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_playback.SelectedSource?.Name, source.Name, StringComparison.Ordinal))
            return;

        _switching = true;
        SwitchStatus.Text = $"正在切换到 {episode.Name}…";
        LoadingText.Text = $"正在解析 {episode.Name}…";
        LoadingPanel.Visibility = Visibility.Visible;

        try
        {
            var playback = _playback.IsBilibili
                ? await _bilibili.ResolveEpisodeAsync(_playback, episode, CancellationToken.None)
                : await _streams.ResolveEpisodeAsync(_playback.Details, source, episode, item);
            if (playback is null || string.IsNullOrWhiteSpace(playback.StreamUrl))
            {
                source.IsUnavailable = true;
                SwitchStatus.Text = $"{source.Name} · {episode.Name} 无法提取，正在自动切换其他站点…";
                LoadingText.Text = "正在自动切换站点…";
                LoadingPanel.Visibility = Visibility.Visible;
                if (await TryAutoSwitchAsync(episode.Order, source.Name))
                    return;
                LoadingPanel.Visibility = Visibility.Collapsed;
                SwitchStatus.Text = $"{source.Name} · {episode.Name} 暂时无法播放，可以换一条线路。";
                return;
            }

            source.IsUnavailable = false;
            _playback = playback;
            await ApplyPlaybackAsync(playback);
            SwitchStatus.Text = string.Empty;
        }
        catch (Exception)
        {
            LoadingPanel.Visibility = Visibility.Collapsed;
            source.IsUnavailable = true;
            SwitchStatus.Text = "切换失败，请稍后再试或换一条线路。";
        }
        finally
        {
            LoadingPanel.Visibility = Visibility.Collapsed;
            _switching = false;
        }
    }

    /// <summary>当前线路取不到流时，按作品名自动检索其他站点，优先找同一集序号。</summary>
    private async Task<bool> TryAutoSwitchAsync(int episodeOrder, string failedProvider)
    {
        var item = _playback.CatalogItem;
        if (item is null) return false;

        var playable = _providers
            .Where(provider => !string.Equals(provider.Name, failedProvider, StringComparison.Ordinal))
            .Where(provider => provider.Parser is "module-poster" or "stui" or "manmankan" or "generic" or "mhys" or "maccms")
            .Where(provider => !string.IsNullOrWhiteSpace(provider.Search))
            .ToList();
        if (playable.Count == 0) return false;

        var results = await _catalog.SearchAsync(playable, item.Title, CancellationToken.None);
        var normalized = NormalizeTitle(item.Title);
        var candidates = results
            .Where(candidate => !string.Equals(candidate.Source, failedProvider, StringComparison.Ordinal))
            .DistinctBy(candidate => candidate.Source + "|" + candidate.Url)
            .OrderBy(candidate => NormalizeTitle(candidate.Title) == normalized ? 0 :
                NormalizeTitle(candidate.Title).Contains(normalized, StringComparison.Ordinal) ? 1 : 2)
            .Take(4)
            .ToList();

        foreach (var candidate in candidates)
        {
            SwitchStatus.Text = $"自动尝试「{candidate.Source}」…";
            try
            {
                var first = await _streams.ResolveAsync(candidate);
                var details = first?.Details;
                if (details is null) continue;
                var source = details.Sources.FirstOrDefault(s => s.Episodes.Any(e => e.Order == episodeOrder))
                             ?? details.Sources.FirstOrDefault();
                var episode = source?.Episodes.FirstOrDefault(e => e.Order == episodeOrder)
                              ?? source?.Episodes.FirstOrDefault();
                if (source is null || episode is null) continue;

                var playback = await _streams.ResolveEpisodeAsync(details, source, episode, candidate);
                if (playback is null || string.IsNullOrWhiteSpace(playback.StreamUrl)) continue;

                _providerName = candidate.Source;
                _playback = playback;
                await ApplyPlaybackAsync(playback);
                ProviderList_Select(candidate.Source);
                SwitchStatus.Text = $"已自动切换到「{candidate.Source}」· {episode.Name}";
                return true;
            }
            catch
            {
                // 单个站点失败后继续尝试下一站。
            }
        }

        return false;
    }

    /// <summary>切换网站 / 线路 / 选集后统一刷新标题、简介、线路、选集与视频画面。</summary>
    private async Task ApplyPlaybackAsync(AnimePlayback playback)
    {
        _playback = playback;
        _referer = string.IsNullOrWhiteSpace(playback.Referer) ? _referer : playback.Referer;
        UpdateHeader();
        UpdateDetails();
        UpdateComments();
        InitializeSources();
        ProbeSourcesAsync(playback.Details?.Sources);
        _ = ProbeProvidersAsync();
        UpdateFollowState();
        await LoadPosterAsync(playback);

        if (_webReady)
        {
            var caption = $"{playback.Title} · {playback.Episode}";
            await Web.CoreWebView2.ExecuteScriptAsync(
                $"window.mikoPlay({JsonSerializer.Serialize(playback.StreamUrl)}, {JsonSerializer.Serialize(caption)})");
        }
        _ = LoadDanmakuAsync(playback);
    }

    /// <summary>
    /// 弹幕同步：B 站直连用播放结果自带的官方弹幕；第三方源交给 <see cref="AnimeWebDanmakuService"/> 按片名匹配 B 站后拉取该集弹幕。
    /// 没有弹幕也照常推送空列表，弹幕开关仍可用，不报错。
    /// </summary>
    private async Task LoadDanmakuAsync(AnimePlayback playback)
    {
        if (ReferenceEquals(_danmakuLoadedPlayback, playback))
        {
            await PushDanmakuAsync();
            return;
        }
        _danmakuLoadedPlayback = playback;
        var requestId = ++_danmakuRequestId;
        List<AnimeDanmakuItem> items;
        string source;
        if (playback.Danmaku is { Count: > 0 })
        {
            items = playback.Danmaku
                .Where(d => !string.IsNullOrWhiteSpace(d.Text))
                .Select(d => new AnimeDanmakuItem { TimeMs = Math.Max(0, d.TimeMs), Text = d.Text.Trim(), Color = "#FFFFFF", Mode = 1 })
                .OrderBy(d => d.TimeMs)
                .Take(3000)
                .ToList();
            source = "bilibili-official";
        }
        else
        {
            items = await _webDanmaku.FetchAsync(playback).ConfigureAwait(true);
            source = items.Count > 0 ? "bilibili-match" : "empty";
        }
        if (requestId != _danmakuRequestId || _disposed) return;
        _danmakuItems = items;
        _danmakuSource = source;
        await PushDanmakuAsync();
    }

    /// <summary>把当前弹幕列表推给播放器网页渲染（无弹幕时推空数组）。</summary>
    private async Task PushDanmakuAsync()
    {
        if (!_webReady) return;
        try
        {
            var payload = JsonSerializer.Serialize(_danmakuItems.Select(i => new DanmakuPayload
            {
                t = i.TimeMs,
                x = i.Text,
                c = i.Color,
                m = i.Mode,
            }));
            await Web.CoreWebView2.ExecuteScriptAsync($"window.mikoSetDanmakuData({payload})");
        }
        catch
        {
            // 弹幕推送失败不影响播放。
        }
    }

    private sealed class DanmakuPayload
    {
        public long t { get; set; }
        public string x { get; set; } = string.Empty;
        public string c { get; set; } = "#FFFFFF";
        public int m { get; set; } = 1;
    }

    private void Web_MessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var typeNode) ? typeNode.GetString() : null;
            if (type == "playerError")
            {
                // 直连流加载失败：把当前线路标记为不可用，留在软件内播放器，不再跳转站点网页播放。
                if (!_playback.IsBilibili)
                {
                    var currentSource = _playback.SelectedSource;
                    if (currentSource is not null) currentSource.IsUnavailable = true;
                }
            }
            else if (type == "fullscreen") ToggleWindowFullscreen();
            else if (type == "exitFullscreen" && _windowFullscreen) ToggleWindowFullscreen();
            else if (type == "danmakuToggle" && root.TryGetProperty("on", out var dmOn))
            {
                // 右下角弹幕开关：写回设置并持久化，下次打开播放页 / 重开软件都记住。
                _danmakuOn = dmOn.GetBoolean();
                App.SettingsService.Current.ShowDanmaku = _danmakuOn;
            }
        }
        catch
        {
            // 非法消息直接忽略，不打断播放。
        }
    }

    private async Task LoadPosterAsync(AnimePlayback playback)
    {
        var poster = string.IsNullOrWhiteSpace(playback.Poster) ? playback.Details?.Poster : playback.Poster;
        if (string.IsNullOrWhiteSpace(poster)) return;
        try
        {
            var image = await ImageLoader.LoadAsync(poster, _referer);
            if (image is not null) PosterImage.Source = image;
        }
        catch
        {
            // 海报失败不影响视频。
        }
    }

    private void UpdateComments()
    {
        var comments = _playback.Comments;
        CommentList.ItemsSource = comments;
        CommentCountText.Text = comments.Count > 0 ? $"{comments.Count} 条" : string.Empty;
        CommentEmpty.Visibility = comments.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateHeader()
    {
        TitleText.Text = _playback.Title;
        MetaText.Text = $"{_playback.Episode} · {_playback.Source}";
        ModeText.Text = (_playback.IsHls ? "HLS 直连" : "MP4 直连") + (_anime4K ? " · Anime4K" : "");
    }

    private void UpdateDetails()
    {        DetailTitle.Text = string.IsNullOrWhiteSpace(_playback.Title) ? "追番 / 影视" : _playback.Title;
        var meta = string.IsNullOrWhiteSpace(_playback.Meta) ? _playback.Source : _playback.Meta;
        DetailMeta.Text = meta;
        var description = _playback.Description?.Trim() ?? string.Empty;
        DescriptionText.Text = description.Length < 20
            ? "该站点没有提供完整简介。播放线路与选集都在这个面板里，可直接切换。"
            : description;
    }

    private async void Web_Loaded(object sender, RoutedEventArgs e)
    {
        if (_initialized) return;
        _initialized = true;
        try
        {
            var dataDir = Path.Combine(SettingsService.CacheDirectory, "webview");
            Directory.CreateDirectory(dataDir);
            // WebView2 默认会拦截带声音的自动播放，播放器打开后应直接出画面。
            var options = new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required");
            var environment = await CoreWebView2Environment.CreateAsync(null, dataDir, options);
            await Web.EnsureCoreWebView2Async(environment);

            var core = Web.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = true;

            await LoadPosterAsync(_playback);

            // 部分第三方 CDN 会校验 Referer，在软件内请求视频分片时补上对应详情页来源。
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, args) =>
            {
                try
                {
                    var uri = args.Request.Uri;
                    if (uri.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                        uri.Contains(".ts", StringComparison.OrdinalIgnoreCase) ||
                        uri.Contains(".key", StringComparison.OrdinalIgnoreCase) ||
                        uri.Contains(".mp4", StringComparison.OrdinalIgnoreCase))
                    {
                        args.Request.Headers.SetHeader("Referer", _referer);
                    }
                }
                catch
                {
                    // 个别请求头不允许修改时保持默认。
                }
            };
            core.NavigationStarting += (_, args) =>
            {
                if (!args.Uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase) &&
                    !args.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    args.Cancel = true;
            };
            core.NavigationCompleted += (_, _) =>
            {
                LoadingPanel.Visibility = Visibility.Collapsed;
                _webReady = true;
                _ = Web.CoreWebView2.ExecuteScriptAsync(
                    $"window.mikoSetAnime4K({(_anime4K ? "true" : "false")})");
                _ = LoadDanmakuAsync(_playback);
            };
            core.WebMessageReceived += Web_MessageReceived;

            core.NavigateToString(BuildHtml(LoadHlsJs()));
        }
        catch (Exception)
        {
            LoadingPanel.Visibility = Visibility.Visible;
            LoadingText.Text = "播放器初始化失败，请重新打开。";
        }
    }

    private void ToggleWindowFullscreen()
    {
        if (Window.GetWindow(this) is not MainWindow window) return;
        if (!_windowFullscreen)
        {
            _windowFullscreen = true;
            _detailWidthBeforeFullscreen = PlayerDetailColumn.Width;
            PlayerDetailColumn.Width = new GridLength(0);
            PlayerTopRow.Height = new GridLength(0);
            window.EnterVideoFullscreen();
            // 追番播放页是浅蓝白主题，全屏时窗口底色也保持浅色而不是默认的黑。
            window.Background = new SolidColorBrush(Color.FromRgb(0xEA, 0xF4, 0xFC));
            _ = Web.CoreWebView2?.ExecuteScriptAsync("window.mikoSetFullscreen && window.mikoSetFullscreen(true)");
        }
        else
        {
            _windowFullscreen = false;
            window.ExitVideoFullscreen();
            PlayerTopRow.Height = new GridLength(52);
            PlayerDetailColumn.Width = _detailWidthBeforeFullscreen;
            _ = Web.CoreWebView2?.ExecuteScriptAsync("window.mikoSetFullscreen && window.mikoSetFullscreen(false)");
        }
    }

    private void Follow_Click(object sender, RoutedEventArgs e)
    {
        if (_playback.CatalogItem is null)
        {
            SwitchStatus.Text = "缺少作品信息，暂时无法收藏。";
            return;
        }

        var following = _follows.Toggle(_playback);
        UpdateFollowState();
        SwitchStatus.Text = following ? "收藏成功" : "已取消收藏";
    }

    private void UpdateFollowState()
    {
        _isFollowing = _follows.Contains(_playback.CatalogItem?.Url);
        FollowText.Text = _isFollowing ? "已收藏" : "收藏";
        // 收藏与下载同为并列次主操作：未收藏用中性描边，已收藏用浅主色底，不做满屏主色实心。
        FollowButton.Background = _isFollowing
            ? ThemeService.Brush("Brush.AccentSoft", System.Windows.Media.Color.FromRgb(0xE8, 0xF4, 0xFC))
            : ThemeService.Brush("Brush.Surface", System.Windows.Media.Color.FromRgb(0xF5, 0xF7, 0xFA));
        FollowText.Foreground = _isFollowing
            ? ThemeService.Brush("Brush.Accent", System.Windows.Media.Color.FromRgb(0x2F, 0x86, 0xB9))
            : ThemeService.Brush("Brush.TextPrimary", System.Windows.Media.Color.FromRgb(0x17, 0x1A, 0x20));
        FollowIcon.Stroke = FollowText.Foreground;
    }

    /// <summary>下载入口：弹出选集勾选窗口，确认后把所选集数交给下载服务。</summary>
    private void DownloadButton_Click(object sender, RoutedEventArgs e)
    {
        var details = _playback.Details;
        var sources = details?.Sources;
        if (sources is null || sources.Count == 0)
        {
            DialogService.ShowWarning("当前剧集没有可下载的选集");
            return;
        }
        var source = SourceList.SelectedItem as AnimeSource ?? _playback.SelectedSource ?? sources[0];
        var episodes = source.Episodes;
        if (episodes.Count == 0)
        {
            DialogService.ShowWarning("当前线路没有可下载的选集");
            return;
        }

        var showTitle = string.IsNullOrWhiteSpace(_playback.Title) ? "未命名" : _playback.Title;
        var showDir = _downloadService.ResolveShowDirectory(showTitle);
        // 1.0.80：集名保留站点原始标题（正片 / 第01话 / PV / 预告），没名字才用「第X集」。
        var tasks = AnimeDownloadService.CreateTasks(source, _playback.CatalogItem, showTitle, showDir);

        var dialog = new AnimeDownloadDialog(showTitle, tasks) { Owner = Window.GetWindow(this) };
        // 弹窗打开后异步探测每集大小（MB），拿不到显示「大小未知」，不阻塞勾选与下载。
        dialog.SizeProbe = (list, ct) => _downloadService.ProbeSizesAsync(list, _playback, ct);
        if (dialog.ShowDialog() != true) return;
        // 弹窗里可能改过「下载位置」：确认后重新按最新下载目录解析剧集文件夹。
        showDir = _downloadService.ResolveShowDirectory(showTitle);
        BeginDownload(dialog.SelectedTasks, showTitle);
    }

    /// <summary>把选中的集数加入下载面板并开始下载（已存在集的覆盖 / 跳过询问也在这里）。</summary>
    private void BeginDownload(IReadOnlyList<AnimeDownloadTask> selected, string showTitle, bool forceOverwrite = false)
    {
        if (selected.Count == 0) return;
        var showDir = _downloadService.ResolveShowDirectory(showTitle);

        // 已存在的集数：询问覆盖 / 跳过；不完整的残留文件不视为已存在。
        var existingCount = selected.Count(t => Directory.EnumerateFiles(showDir, t.EpisodeLabel + ".*")
            .Any(f => !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase) && new FileInfo(f).Length > 0));
        var overwrite = forceOverwrite;
        if (existingCount > 0 && !forceOverwrite)
        {
            var choice = DialogService.Ask("下载", $"已存在 {existingCount} 集的本地文件，是否覆盖重新下载？",
                "覆盖", "跳过", "取消", MikoIcon.Question);
            if (choice == MikoChoice.Cancel) return;
            overwrite = choice == MikoChoice.Primary;
        }

        foreach (var task in selected)
        {
            task.PropertyChanged += (_, _) => Dispatcher.BeginInvoke(new Action(UpdateDownloadSummary));
            _downloadTasks.Add(task);
        }
        DownloadPanel.Visibility = Visibility.Visible;
        DownloadTaskList.ItemsSource = _downloadTasks;
        UpdateDownloadSummary();

        _ = Task.Run(async () =>
        {
            try
            {
                await _downloadService.StartAsync(selected, _playback, overwrite);
            }
            finally
            {
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    UpdateDownloadSummary();
                    var failed = selected.Count(t => t.Status == AnimeDownloadStatus.Failed);
                    var done = selected.Count(t => t.Status == AnimeDownloadStatus.Completed);
                    var skipped = selected.Count(t => t.Status == AnimeDownloadStatus.Skipped);
                    if (failed == 0)
                        DialogService.ShowSuccess($"下载完成：{done} 集" + (skipped > 0 ? $"，{skipped} 集已存在跳过" : ""));
                    else
                        DialogService.ShowWarning($"完成 {done} 集，失败 {failed} 集（{skipped} 集已存在跳过），可在下载列表查看原因");
                }));
            }
        });
    }

    private void CancelDownload_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: AnimeDownloadTask task })
        {
            if (task.Status is AnimeDownloadStatus.Waiting or AnimeDownloadStatus.Downloading)
                task.Cts.Cancel();
        }
    }

    private void UpdateDownloadSummary()
    {
        if (_downloadTasks.Count == 0)
        {
            DownloadPanel.Visibility = Visibility.Collapsed;
            return;
        }
        var active = _downloadTasks.Count(t => t.Status is AnimeDownloadStatus.Waiting or AnimeDownloadStatus.Downloading);
        var done = _downloadTasks.Count(t => t.Status == AnimeDownloadStatus.Completed);
        var failed = _downloadTasks.Count(t => t.Status == AnimeDownloadStatus.Failed);
        DownloadSummaryText.Text = active > 0 ? $"下载中 {active} 集" : $"完成 {done} · 失败 {failed}";

        // 1.0.80 取证：把每一集的集名 / 状态 / 进度 / 大小 / 失败原因写进日志。
        if (active == 0)
        {
            try
            {
                System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "miko-anime-dl.log"),
                    $"{DateTime.Now:HH:mm:ss} {DebugDescribeDownloads()}{Environment.NewLine}");
            }
            catch { }
        }
    }

    /// <summary>1.0.80 取证：当前线路前 count 集直接开始下载（不弹窗、强制覆盖），返回任务列表。</summary>
    public List<AnimeDownloadTask> DebugStartDownload(int count)
    {
        var sources = _playback.Details?.Sources;
        if (sources is null || sources.Count == 0) return new List<AnimeDownloadTask>();
        var source = _playback.SelectedSource ?? sources[0];
        var showTitle = string.IsNullOrWhiteSpace(_playback.Title) ? "未命名" : _playback.Title;
        var showDir = _downloadService.ResolveShowDirectory(showTitle);
        var tasks = AnimeDownloadService.CreateTasks(source, _playback.CatalogItem, showTitle, showDir);
        var selected = tasks.Take(Math.Max(1, count)).ToList();
        BeginDownload(selected, showTitle, forceOverwrite: true);
        return selected;
    }

    /// <summary>1.0.80 取证：拼一行下载状态（集名=状态:进度:大小:失败原因）。</summary>
    public string DebugDescribeDownloads()
        => string.Join(" | ", _downloadTasks.Select(t =>
            $"{t.EpisodeLabel}={t.Status}:{t.Progress:0}%:{t.SizeText}" + (string.IsNullOrEmpty(t.Error) ? "" : $"({t.Error})")));

    /// <summary>1.0.80 取证：是否所有任务都已结束。</summary>
    public bool DebugAllDownloadsFinished()
        => _downloadTasks.Count > 0 && _downloadTasks.All(t =>
            t.Status is AnimeDownloadStatus.Completed or AnimeDownloadStatus.Failed
                or AnimeDownloadStatus.Skipped or AnimeDownloadStatus.Cancelled);

    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private static string LoadHlsJs()
    {
        try
        {
            var info = Application.GetResourceStream(
                new Uri("pack://application:,,,/Assets/Anime/hls.min.js", UriKind.Absolute));
            if (info?.Stream is null) return string.Empty;
            using var reader = new StreamReader(info.Stream);
            return reader.ReadToEnd().Replace("</script", "<\\/script", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>1.1.20：深色模式下覆盖播放器网页的浅蓝白皮肤（只在深色时注入）。</summary>
    private const string DarkPlayerCss = """
<style>
  html, body, #stage, #glCanvas { background:#121212 !important; }
  #playerBar { background:linear-gradient(180deg, rgba(24,24,24,.92), rgba(14,14,14,.98) 60%) !important;
               border-top-color:#2B2B2B !important; color:#E6E6E6 !important; }
  #playerBar button { color:#CFE6F7 !important; background:#202020 !important; border-color:#303030 !important; }
  #playerBar button:hover { background:#2A2A2A !important; }
  #timeText { color:#A0A0A0 !important; }
  #a4kBadge { color:#6FB8E7 !important; background:#1B2B36 !important; border-color:#20323D !important; }
  #status { background:rgba(27,27,27,.96) !important; color:#E6E6E6 !important; border-color:#2B2B2B !important; }
  #caption { color:#C9D4DC !important; text-shadow:0 1px 3px rgba(0,0,0,.9) !important; }
  #fsFloat, #dmToggle { background:linear-gradient(160deg, rgba(32,32,32,.96), rgba(22,22,22,.98)) !important;
                        color:#6FB8E7 !important; border-color:#2E3B44 !important;
                        box-shadow:0 6px 18px rgba(0,0,0,.5) !important; }
  #fsFloat:hover, #dmToggle:hover { background:#2A2A2A !important; }
  #fsFloat svg { stroke:#6FB8E7 !important; }
  #dmToggle .dot { background:#4EA4DD !important; color:#FFFFFF !important; }
  #dmToggle.off { color:#8A8F96 !important; border-color:#2B2B2B !important;
                  background:linear-gradient(160deg, rgba(28,28,28,.92), rgba(18,18,18,.96)) !important; }
  #dmToggle.off .dot { background:#3A3F45 !important; }
</style>
""";

    private string BuildHtml(string hlsJs)
    {
        var source = JsonSerializer.Serialize(_playback.StreamUrl);
        var caption = JsonSerializer.Serialize($"{_playback.Title} · {_playback.Episode}");
        var title = WebUtility.HtmlEncode(_playback.Title);
        var episode = WebUtility.HtmlEncode(_playback.Episode);
        var danmakuJson = JsonSerializer.Serialize(_danmakuItems.Select(i => new DanmakuPayload
        {
            t = i.TimeMs,
            x = i.Text,
            c = i.Color,
            m = i.Mode,
        }));

        var darkStyle = ThemeService.IsDark ? DarkPlayerCss : string.Empty;

        return $$"""
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>{{title}}</title>
<style>  html, body { margin:0; padding:0; width:100%; height:100%; overflow:hidden; background:#EAF4FC; }
  #stage { position:relative; width:100vw; height:100vh; background:#EAF4FC; }
  video { width:100%; height:100%; object-fit:contain; background:transparent; outline:none; }
  #glCanvas { position:absolute; inset:0; width:100%; height:100%; background:#EAF4FC;
              display:none; pointer-events:none; }
  #playerBar { position:absolute; left:0; right:0; bottom:0; height:46px; z-index:12;
               display:none; align-items:center; gap:12px; padding:0 16px; box-sizing:border-box;
               background:linear-gradient(180deg, rgba(255,255,255,.90), rgba(238,247,255,.98) 60%);
               border-top:1px solid #D6E9F8;
               color:#1B2B3A; font:12px "Microsoft YaHei UI", sans-serif; }
  #playerBar button { border:1px solid #BFE2F8; border-radius:7px; height:26px; padding:0 10px; cursor:pointer;
                      color:#1F6E9D; background:#DFF2FE; font:11.5px "Microsoft YaHei UI", sans-serif; }
  #playerBar button:hover { background:#CBE9FC; }
  #seekBar { flex:1; min-width:90px; accent-color:#4EA4DD; cursor:pointer; }
  #timeText { min-width:94px; text-align:center; color:#44637A; font-variant-numeric:tabular-nums; }
  #a4kBadge { color:#2F86B9; border:1px solid #BFE2F8; background:#F4FAFF; border-radius:5px;
              padding:2px 6px; font-size:10px; }
  #status { position:absolute; left:50%; top:50%; transform:translate(-50%,-50%); min-width:210px;
            padding:16px 22px; border-radius:14px; background:rgba(255,255,255,.94); color:#33546B;
            font:13px/1.7 "Microsoft YaHei UI", "Segoe UI", sans-serif; text-align:center;
            border:1px solid #CDE5F7; pointer-events:none; }
  #caption { position:absolute; left:18px; top:16px; color:#2E4A5E;
             font:12px "Microsoft YaHei UI", sans-serif; text-shadow:0 1px 2px rgba(255,255,255,.85); pointer-events:none; }
  #fsFloat { position:absolute; right:18px; bottom:18px; z-index:25; width:46px; height:46px;
             border:1px solid #BFE2F8; border-radius:15px; cursor:pointer;
             background:linear-gradient(160deg, rgba(255,255,255,.94), rgba(223,242,254,.96));
             color:#2F86B9; display:flex; align-items:center; justify-content:center;
             box-shadow:0 6px 18px rgba(78,164,221,.22); transition:background .18s, transform .18s; }
  #fsFloat:hover { background:#CBE9FC; transform:translateY(-1px); }
  #fsFloat svg { width:24px; height:24px; stroke:#2F86B9; stroke-width:2; fill:none; }
  /* 0.1.99 弹幕层：盖在画面上方（不挡住按钮），只在画面上半部分滚动，文字带描边阴影保证可读性 */
  #dmLayer { position:absolute; inset:0; z-index:8; overflow:hidden; pointer-events:none; display:none; }
  #dmLayer .dm { position:absolute; left:0; top:0; white-space:nowrap; font-weight:600;
                 font-family:"Microsoft YaHei UI", "Segoe UI", "PingFang SC", sans-serif;
                 color:#FFFFFF; opacity:.88; text-shadow:0 0 3px rgba(0,0,0,.78), 1px 1px 2px rgba(0,0,0,.6);
                 will-change:transform; }
  #dmLayer .dm.fixed { opacity:.9; }
  /* 0.1.99 弹幕开关：右下角、全屏按钮左侧，浅蓝白胶囊按钮，开/关两态 */
  #dmToggle { position:absolute; right:74px; bottom:22px; z-index:26; height:34px; padding:0 12px 0 6px;
              display:flex; align-items:center; gap:6px; border:1px solid #BFE2F8; border-radius:17px; cursor:pointer;
              background:linear-gradient(160deg, rgba(255,255,255,.94), rgba(223,242,254,.96));
              color:#1F6E9D; font:12px "Microsoft YaHei UI", sans-serif;
              box-shadow:0 6px 18px rgba(78,164,221,.22); transition:background .18s, color .18s, border-color .18s; }
  #dmToggle:hover { background:#CBE9FC; }
  #dmToggle .dot { width:22px; height:22px; border-radius:11px; background:#4EA4DD; color:#FFFFFF;
                   display:flex; align-items:center; justify-content:center;
                   font:600 11px/1 "Microsoft YaHei UI", sans-serif; }
  #dmToggle.off { color:#8AA3B5; border-color:#D6E9F8;
                  background:linear-gradient(160deg, rgba(255,255,255,.92), rgba(238,246,253,.96)); }
  #dmToggle.off .dot { background:#B9CEDD; }
</style>
{{darkStyle}}
</head>
<body>
<div id="stage">
  <video id="video" controls autoplay playsinline preload="auto"></video>
  <canvas id="glCanvas"></canvas>
  <div id="dmLayer"></div>
  <div id="playerBar">
    <button id="ppBtn" type="button">暂停</button>
    <span id="timeText">00:00 / 00:00</span>
    <input id="seekBar" type="range" min="0" max="1000" value="0" step="1">
    <span id="a4kBadge">Anime4K</span>
    <button id="muteBtn" type="button">静音</button>
    <button id="fullBtn" type="button">全屏</button>
  </div>
  <button id="dmToggle" type="button" title="关闭弹幕">
    <span class="dot">弹</span><span id="dmToggleText">弹幕开</span>
  </button>
  <button id="fsFloat" type="button" title="全屏播放">
    <svg viewBox="0 0 24 24"><path d="M4 9V4h5M15 4h5v5M20 15v5h-5M9 20H4v-5"/></svg>
  </button>
  <div id="caption">{{title}} · {{episode}}</div>
  <div id="status">正在连接视频流…</div>
</div>
<script>{{hlsJs}}</script>
<script>
(function () {
  const initial = {{source}};
  const initialCaption = {{caption}};
  const initialAnime4K = {{(_anime4K ? "true" : "false")}};
  const initialDanmaku = {{danmakuJson}};
  const initialDanmakuOn = {{(_danmakuOn ? "true" : "false")}};
  const stage = document.getElementById('stage');
  const video = document.getElementById('video');
  const status = document.getElementById('status');
  const caption = document.getElementById('caption');
  const glCanvas = document.getElementById('glCanvas');
  const playerBar = document.getElementById('playerBar');
  const ppBtn = document.getElementById('ppBtn');
  const timeText = document.getElementById('timeText');
  const seekBar = document.getElementById('seekBar');
  const muteBtn = document.getElementById('muteBtn');
  const fullBtn = document.getElementById('fullBtn');
  const fsFloat = document.getElementById('fsFloat');
  const dmLayer = document.getElementById('dmLayer');
  const dmToggle = document.getElementById('dmToggle');
  const dmToggleText = document.getElementById('dmToggleText');
  let hls = null;
  let retried = 0;
  let a4k = false;
  let gl = null, glProgram = null, glTexture = null, glTexel = null;
  let glReady = false, glWidth = 0, glHeight = 0, rafId = 0, lastDraw = 0;

  // ===== 0.1.99 弹幕引擎：数据按时间轴随视频播放滚动渲染，暂停即停，关闭后隐藏 =====
  let dmOn = !!initialDanmakuOn;
  let dmItems = [];
  let dmIndex = 0, dmLastMs = -1, dmRaf = 0, dmActive = [], dmLaneFree = [];

  function dmFontSize() {
    const w = stage.clientWidth || 960;
    return Math.max(15, Math.min(26, Math.round(w / 48)));
  }
  function dmLaneCount() {
    const h = stage.clientHeight || 480;
    return Math.max(3, Math.min(8, Math.floor(h * 0.52 / (dmFontSize() + 14))));
  }
  function dmClear() {
    for (let i = 0; i < dmActive.length; i++) {
      try { dmActive[i].el.remove(); } catch (_) {}
    }
    dmActive = [];
    dmLaneFree = [];
  }
  function dmReset(nowMs) {
    dmClear();
    dmLastMs = nowMs;
    dmIndex = 0;
    while (dmIndex < dmItems.length && dmItems[dmIndex].t < nowMs - 1200) dmIndex++;
  }
  function dmTextWidth(item, fs) {
    let w = 0;
    for (let i = 0; i < item.x.length; i++) {
      w += item.x.charCodeAt(i) > 255 ? fs : fs * 0.56;
    }
    return w;
  }
  function dmSpawn(item, nowMs) {
    const lanes = dmLaneCount();
    const fs = dmFontSize();
    const width = dmTextWidth(item, fs);
    const stageW = stage.clientWidth || 960;
    const fixed = item.m === 4 || item.m === 5;
    let lane = -1;
    for (let i = 0; i < lanes; i++) {
      if ((dmLaneFree[i] || 0) <= item.t) { lane = i; break; }
    }
    if (lane < 0) return;

    const el = document.createElement('div');
    el.className = fixed ? 'dm fixed' : 'dm';
    el.textContent = item.x;
    el.style.fontSize = fs + 'px';
    el.style.color = (item.c && item.c.toLowerCase() !== '#ffffff') ? item.c : '#FFFFFF';
    dmLayer.appendChild(el);

    const top = Math.round(10 + lane * (fs + 14));
    if (fixed) {
      // 顶部 / 底部弹幕：居中停留 4 秒（4 = 底部，5 = 顶部）。
      el.style.left = '50%';
      el.style.top = (item.m === 4 ? (stage.clientHeight || 480) - 120 - top : top) + 'px';
      el.style.transform = 'translateX(-50%)';
      dmLaneFree[lane] = item.t + 4000;
      dmActive.push({ el: el, fixed: true, startMs: nowMs, durationMs: 4000 });
    } else {
      const duration = Math.max(7.5, Math.min(13, 7.5 + item.x.length * 0.18));
      const speed = (stageW + width) / duration;
      const enterMs = width / speed * 1000;
      dmLaneFree[lane] = item.t + enterMs + 260;
      el.style.transform = 'translate3d(' + stageW + 'px,' + top + 'px,0)';
      dmActive.push({ el: el, fixed: false, startMs: nowMs, durationMs: duration * 1000, speed: speed, stageW: stageW, top: top });
    }
  }
  function dmTick() {
    dmRaf = 0;
    if (!dmOn) return;
    const now = (video.currentTime || 0) * 1000;
    if (dmLastMs < 0 || now < dmLastMs - 500) dmReset(now);
    dmLastMs = now;
    while (dmIndex < dmItems.length && dmItems[dmIndex].t <= now + 60) {
      const item = dmItems[dmIndex++];
      if (now - item.t <= 900) dmSpawn(item, now);
    }
    for (let i = dmActive.length - 1; i >= 0; i--) {
      const a = dmActive[i];
      const elapsed = now - a.startMs;
      if (elapsed < 0 || elapsed > a.durationMs + 400) {
        try { a.el.remove(); } catch (_) {}
        dmActive.splice(i, 1);
        continue;
      }
      if (a.fixed) continue;
      const x = a.stageW - a.speed * (elapsed / 1000);
      a.el.style.transform = 'translate3d(' + x.toFixed(1) + 'px,' + a.top + 'px,0)';
    }
    dmRaf = requestAnimationFrame(dmTick);
  }
  function dmEnsureLoop() {
    if (!dmRaf && dmOn) dmRaf = requestAnimationFrame(dmTick);
  }
  function dmSyncButton() {
    dmToggle.classList.toggle('off', !dmOn);
    dmToggleText.textContent = dmOn ? '弹幕开' : '弹幕关';
    dmToggle.title = dmOn ? '关闭弹幕' : '打开弹幕';
    dmLayer.style.display = dmOn ? 'block' : 'none';
  }
  window.mikoSetDanmaku = function (on) {
    dmOn = !!on;
    dmSyncButton();
    if (!dmOn) { dmClear(); dmRaf = 0; return; }
    dmReset((video.currentTime || 0) * 1000);
    dmEnsureLoop();
  };
  window.mikoSetDanmakuData = function (items) {
    dmItems = (items || []).map(function (raw) { return { t: Number(raw.t) || 0, x: String(raw.x || ''), c: raw.c || '#FFFFFF', m: Number(raw.m) || 1 }; })
      .filter(function (raw) { return raw.x.length > 0; })
      .sort(function (a, b) { return a.t - b.t; });
    dmReset((video.currentTime || 0) * 1000);
    dmEnsureLoop();
  };
  window.mikoDanmakuState = function () {
    return JSON.stringify({ on: dmOn, items: dmItems.length, active: dmActive.length, lanes: dmLaneCount(), fs: dmFontSize(), t: Math.round((video.currentTime || 0) * 1000) });
  };
  window.mikoDanmakuCurrent = function () { return dmOn; };
  dmToggle.addEventListener('click', function () {
    window.mikoSetDanmaku(!dmOn);
    try { if (window.chrome && window.chrome.webview) chrome.webview.postMessage({ type: 'danmakuToggle', on: dmOn }); } catch (_) {}
  });
  window.mikoSetDanmakuData(initialDanmaku);
  dmSyncButton();
  dmEnsureLoop();

  function formatTime(value) {
    const total = Math.max(0, Math.floor(value || 0));
    const m = Math.floor(total / 60), s = total % 60;
    return (m < 10 ? '0' : '') + m + ':' + (s < 10 ? '0' : '') + s;
  }
  function syncTime() {
    const duration = isFinite(video.duration) ? video.duration : 0;
    const current = video.currentTime || 0;
    timeText.textContent = formatTime(current) + ' / ' + formatTime(duration);
    if (!seekBar.dataset.dragging)
      seekBar.value = duration > 0 ? Math.round(current / duration * 1000) : 0;
    ppBtn.textContent = video.paused ? '播放' : '暂停';
    muteBtn.textContent = video.muted || video.volume === 0 ? '已静音' : '静音';
  }
  video.addEventListener('timeupdate', syncTime);
  video.addEventListener('durationchange', syncTime);
  video.addEventListener('play', syncTime);
  video.addEventListener('pause', syncTime);
  video.addEventListener('volumechange', syncTime);

  ppBtn.addEventListener('click', function () {
    if (video.paused) { const p = video.play(); if (p && p.catch) p.catch(function () {}); }
    else video.pause();
  });
  muteBtn.addEventListener('click', function () { video.muted = !video.muted; });
  function toggleWindowFullscreen() {
    if (window.chrome && chrome.webview) {
      chrome.webview.postMessage({ type: 'fullscreen' });
    } else if (document.fullscreenElement) {
      document.exitFullscreen();
    } else if (stage.requestFullscreen) {
      stage.requestFullscreen();
    }
  }
  fullBtn.addEventListener('click', toggleWindowFullscreen);
  fsFloat.addEventListener('click', toggleWindowFullscreen);
  document.addEventListener('keydown', function (e) {
    if (e.key === 'Escape' && window.chrome && chrome.webview)
      chrome.webview.postMessage({ type: 'exitFullscreen' });
  });
  window.mikoSetFullscreen = function (active) {
    fsFloat.title = active ? '退出全屏' : '全屏播放';
    fsFloat.classList.toggle('on', !!active);
  };
  seekBar.addEventListener('input', function () {
    seekBar.dataset.dragging = '1';
    const duration = isFinite(video.duration) ? video.duration : 0;
    if (duration > 0) video.currentTime = duration * (Number(seekBar.value) || 0) / 1000;
  });
  ['change', 'pointerup', 'touchend'].forEach(function (name) {
    seekBar.addEventListener(name, function () { delete seekBar.dataset.dragging; syncTime(); });
  });
  document.addEventListener('fullscreenchange', function () {
    fullBtn.textContent = document.fullscreenElement ? '退出全屏' : '全屏';
    glWidth = 0; glHeight = 0;
    setTimeout(function () { if (a4k) drawGL(); }, 80);
  });

  function compileShader(type, source) {
    const shader = gl.createShader(type);
    gl.shaderSource(shader, source);
    gl.compileShader(shader);
    if (!gl.getShaderParameter(shader, gl.COMPILE_STATUS)) {
      const message = gl.getShaderInfoLog(shader);
      gl.deleteShader(shader);
      throw new Error(message || 'shader compile failed');
    }
    return shader;
  }

  function initGL() {
    if (glReady) return true;
    try {
      gl = glCanvas.getContext('webgl2', {
        alpha: false, antialias: false, depth: false, stencil: false,
        preserveDrawingBuffer: false, powerPreference: 'high-performance'
      });
      if (!gl) return false;
      const vsSource = '#version 300 es\n' +
        'in vec2 a_pos; out vec2 v_uv;\n' +
        'void main(){ v_uv = a_pos * 0.5 + 0.5; gl_Position = vec4(a_pos, 0.0, 1.0); }';
      const fsSource = '#version 300 es\n' +
        'precision mediump float;\n' +
        'in vec2 v_uv; out vec4 outColor;\n' +
        'uniform sampler2D u_tex; uniform vec2 u_texel;\n' +
        'float lum(vec3 c){ return dot(c, vec3(0.299, 0.587, 0.114)); }\n' +
        'void main() {\n' +
        '  vec2 t = u_texel;\n' +
        '  vec3 c = texture(u_tex, v_uv).rgb;\n' +
        '  vec3 l = texture(u_tex, v_uv - vec2(t.x, 0.0)).rgb;\n' +
        '  vec3 r = texture(u_tex, v_uv + vec2(t.x, 0.0)).rgb;\n' +
        '  vec3 u = texture(u_tex, v_uv + vec2(0.0, t.y)).rgb;\n' +
        '  vec3 d = texture(u_tex, v_uv - vec2(0.0, t.y)).rgb;\n' +
        '  vec3 tl = texture(u_tex, v_uv + vec2(-t.x, t.y)).rgb;\n' +
        '  vec3 tr = texture(u_tex, v_uv + vec2(t.x, t.y)).rgb;\n' +
        '  vec3 bl = texture(u_tex, v_uv + vec2(-t.x, -t.y)).rgb;\n' +
        '  vec3 br = texture(u_tex, v_uv + vec2(t.x, -t.y)).rgb;\n' +
        '  vec3 blur = (l + r + u + d) * 0.15 + (tl + tr + bl + br) * 0.1;\n' +
        '  vec3 detail = c - blur;\n' +
        '  float edge = length(c - blur);\n' +
        '  float amount = clamp(0.28 + edge * 2.4, 0.28, 1.25);\n' +
        '  vec3 sharp = c + detail * amount;\n' +
        '  vec3 lo = min(min(min(l, r), min(u, d)), c);\n' +
        '  vec3 hi = max(max(max(l, r), max(u, d)), c);\n' +
        '  sharp = clamp(sharp, lo, hi);\n' +
        '  float lineEdge = smoothstep(0.018, 0.11, edge);\n' +
        '  float g = lum(sharp);\n' +
        '  sharp = mix(sharp, vec3(g) * 0.95, lineEdge * 0.22);\n' +
        '  outColor = vec4(clamp(sharp, 0.0, 1.0), 1.0);\n' +
        '}';
      const program = gl.createProgram();
      gl.attachShader(program, compileShader(gl.VERTEX_SHADER, vsSource));
      gl.attachShader(program, compileShader(gl.FRAGMENT_SHADER, fsSource));
      gl.linkProgram(program);
      if (!gl.getProgramParameter(program, gl.LINK_STATUS)) return false;
      glProgram = program;
      gl.useProgram(program);

      const buffer = gl.createBuffer();
      gl.bindBuffer(gl.ARRAY_BUFFER, buffer);
      gl.bufferData(gl.ARRAY_BUFFER,
        new Float32Array([-1, -1, 1, -1, -1, 1, 1, 1]), gl.STATIC_DRAW);
      const position = gl.getAttribLocation(program, 'a_pos');
      gl.enableVertexAttribArray(position);
      gl.vertexAttribPointer(position, 2, gl.FLOAT, false, 0, 0);

      glTexture = gl.createTexture();
      gl.bindTexture(gl.TEXTURE_2D, glTexture);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
      gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL, true);
      glTexel = gl.getUniformLocation(program, 'u_texel');
      gl.uniform1i(gl.getUniformLocation(program, 'u_tex'), 0);
      glReady = true;
      return true;
    } catch (e) {
      return false;
    }
  }

  function resizeGL() {
    const ratio = Math.min(window.devicePixelRatio || 1, 1.5);
    let w = Math.max(2, Math.round(stage.clientWidth * ratio));
    let h = Math.max(2, Math.round(stage.clientHeight * ratio));
    const cap = 2560 * 1440;
    if (w * h > cap) {
      const scale = Math.sqrt(cap / (w * h));
      w = Math.round(w * scale); h = Math.round(h * scale);
    }
    if (w === glWidth && h === glHeight) return;
    glWidth = w; glHeight = h;
    glCanvas.width = w; glCanvas.height = h;
  }

  function drawGL() {
    if (!a4k || !glReady || !video.videoWidth || video.readyState < 2) return;
    resizeGL();
    gl.activeTexture(gl.TEXTURE0);
    gl.bindTexture(gl.TEXTURE_2D, glTexture);
    try {
      gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, video);
    } catch (e) {
      window.mikoSetAnime4K(false);
      show('Anime4K 无法读取当前视频帧（跨域限制），已自动关闭。');
      return;
    }
    gl.uniform2f(glTexel, 1.0 / video.videoWidth, 1.0 / video.videoHeight);
    const cw = glCanvas.width, ch = glCanvas.height;
    const va = video.videoWidth / video.videoHeight, ca = cw / ch;
    let vx = 0, vy = 0, vw = cw, vh = ch;
    if (ca > va) { vw = Math.round(ch * va); vx = Math.round((cw - vw) / 2); }
    else { vh = Math.round(cw / va); vy = Math.round((ch - vh) / 2); }
    gl.viewport(vx, vy, vw, vh);
    gl.clearColor(0, 0, 0, 1);
    gl.clear(gl.COLOR_BUFFER_BIT);
    gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
  }

  function a4kLoop(timestamp) {
    if (!a4k) return;
    if (timestamp - lastDraw > 28) { drawGL(); lastDraw = timestamp; }
    rafId = requestAnimationFrame(a4kLoop);
  }

  window.mikoSetAnime4K = function (on) {
    if (on && !initGL()) {
      show('Anime4K 初始化失败，当前设备不支持 WebGL2 超分。');
      on = false;
    }
    a4k = !!on;
    if (a4k) {
      video.controls = false;
      glCanvas.style.display = 'block';
      playerBar.style.display = 'flex';
      lastDraw = 0;
      if (!rafId) rafId = requestAnimationFrame(a4kLoop);
      drawGL();
      syncTime();
    } else {
      if (rafId) cancelAnimationFrame(rafId);
      rafId = 0;
      glCanvas.style.display = 'none';
      playerBar.style.display = 'none';
      video.controls = true;
    }
  };


  function show(text) {
    status.textContent = text;
    status.style.display = 'block';
  }
  function hide() { status.style.display = 'none'; }
  function resetVideo() {
    try { video.pause(); } catch (_) {}
    video.removeAttribute('src');
    try { video.load(); } catch (_) {}
  }

  video.addEventListener('playing', hide);
  video.addEventListener('canplay', hide);
  video.addEventListener('waiting', function () { show('正在缓冲视频…'); });
  video.addEventListener('error', function () {
    show('视频加载失败，可能是源站限制或地址已失效。');
    try {
      if (window.chrome && window.chrome.webview) {
        window.chrome.webview.postMessage({ type: 'playerError' });
      }
    } catch (_) {}
  });

  window.mikoPause = function () {
    try { video.pause(); } catch (_) {}
  };

  window.mikoPlay = function (src, text) {
    if (!src) { show('没有拿到可播放的视频地址。'); return; }
    if (text) caption.textContent = text;
    if (hls) { try { hls.destroy(); } catch (_) {} hls = null; }
    retried = 0;
    resetVideo();
    dmReset(0);
    show('正在连接视频流…');

    if (src.indexOf('.m3u8') >= 0) {
      if (window.Hls && Hls.isSupported()) {
        hls = new Hls({ enableWorker: true, lowLatencyMode: false, backBufferLength: 90 });
        hls.loadSource(src);
        hls.attachMedia(video);
        hls.on(Hls.Events.MANIFEST_PARSED, function () {
          const play = video.play();
          if (play && play.catch) play.catch(function () {});
        });
        hls.on(Hls.Events.ERROR, function (_, data) {
          if (!data || !data.fatal) return;
          if (data.type === Hls.ErrorTypes.NETWORK_ERROR && retried < 2) {
            retried++;
            show('视频流重连中…');
            hls.startLoad();
            return;
          }
          if (data.type === Hls.ErrorTypes.MEDIA_ERROR && retried < 2) {
            retried++;
            show('正在恢复画面…');
            hls.recoverMediaError();
            return;
          }
          show('视频加载失败：' + (data.details || '未知错误'));
          try {
            if (window.chrome && window.chrome.webview) {
              window.chrome.webview.postMessage({ type: 'playerError' });
            }
          } catch (_) {}
        });
      } else if (video.canPlayType('application/vnd.apple.mpegurl')) {
        video.src = src;
        const play = video.play();
        if (play && play.catch) play.catch(function () {});
      } else {
        show('当前播放器不支持 HLS 视频流。');
      }
    } else {
      video.src = src;
      const play = video.play();
      if (play && play.catch) play.catch(function () {});
    }
  };

  try {
    window.mikoSetAnime4K(initialAnime4K);
    window.mikoPlay(initial, initialCaption);
    syncTime();
  } catch (e) {
    show('播放失败：' + (e && e.message ? e.message : e));
  }

  window.addEventListener('beforeunload', function () {
    try { if (hls) hls.destroy(); } catch (_) {}
  });
})();
</script>
</body>
</html>
""";
    }
}

