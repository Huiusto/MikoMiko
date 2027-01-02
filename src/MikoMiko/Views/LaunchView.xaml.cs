using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using MikoMiko.Controls;
using MikoMiko.Localization;
using MikoMiko.Services;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace MikoMiko.Views;

/// <summary>
/// 启动页（仿 MikoNest）：整页由内嵌 HTML 渲染，官方启动器的壁纸与 .webm 动态壁纸
/// 交给 WebView2 / Chromium 播放；左侧靠近边缘浮现官方壁纸切换条。
/// </summary>
public partial class LaunchView : UserControl
{
    private const string VirtualHost = "mikomiko.local";

    private static readonly Dictionary<string, string> IconFiles = new()
    {
        ["genshin"] = "game-genshin.png",
        ["starrail"] = "game-star-rail.png",
        ["zzz"] = "game-zzz.png",
        ["bh3"] = "game-honkai3.png",
        ["hyg"] = "game-xingbugudi.png",
    };

    private static readonly string[] LogoFiles =
    {
        "tl_zzz.png", "tl_starrail.png", "tl_bh3.png", "tl_hyg.png",
    };

    private static readonly Dictionary<string, (string Source, string Target)> FallbackFiles = new()
    {
        ["genshin"] = ("Assets/Launch/bg_genshin.jpg", "fallback_genshin.jpg"),
        ["starrail"] = ("Assets/Launch/bg_StarRail.jpg", "fallback_starrail.jpg"),
        ["zzz"] = ("Assets/Launch/bg_zzz.jpg", "fallback_zzz.jpg"),
        ["bh3"] = ("Assets/Launch/bg_bh3.jpg", "fallback_bh3.jpg"),
        ["hyg"] = ("Assets/Launch/bg_hyg.jpg", "fallback_hyg.jpg"),
    };

    private static readonly Dictionary<string, string> Websites = new()
    {
        ["genshin"] = "https://ys.mihoyo.com/",
        ["starrail"] = "https://sr.mihoyo.com/",
        ["zzz"] = "https://zzz.mihoyo.com/",
        ["bh3"] = "https://bh3.mihoyo.com/",
        ["hyg"] = "https://planet.mihoyo.com/",
    };

    private string _selectedKey = "genshin";
    private List<LauncherBackgroundService.BackgroundItem> _bgItems = new();
    private readonly Dictionary<string, GameContentService.Content> _feedCache = new();
    private readonly Dictionary<string, string> _feedCoverCache = new();
    private readonly HashSet<string> _feedLoading = new();
    private int _bgIndex;
    private bool _paused;
    private bool _preparing;
    private bool _showReserve = true;
    private bool _showMhyy = true;
    private bool _showFeed = true;
    private bool _showGameText = true;
    private bool _webReady;
    private bool _webInit;
    private readonly HashSet<string> _runningGames = new();
    private List<string> _gameOrder = new();
    private Dictionary<string, GameUpdateService.UpdateState> _updateStates = new();
    private readonly Dictionary<string, InstallJob> _installJobs = new();
    private readonly System.Windows.Threading.DispatcherTimer _preTimer;
    private string _lastPreSignature = "";
    private readonly Dictionary<string, bool> _dx12Prefs = new();

    /// <summary>启动页安装任务：配置页关闭后继续在后台下载，按钮原位显示进度。</summary>
    private sealed class InstallJob
    {
        public string GameKey { get; init; } = string.Empty;
        public string Target { get; init; } = string.Empty;
        public CancellationTokenSource Cts { get; } = new();
        public GameInstallService.PauseController Pause { get; } = new();
        public string Stage { get; set; } = "正在准备安装…";
        public long Done { get; set; }
        public long Total { get; set; }
        public long DownloadDone { get; set; }
        public long DownloadTotal { get; set; }
        public long InstallDone { get; set; }
        public long InstallTotal { get; set; }
        public double Speed { get; set; }
        public double DownloadSpeed { get; set; }
        public double InstallSpeed { get; set; }
        public long LastSpeedTick { get; set; }
        public long LastDownloadBytes { get; set; }
        public long LastInstallBytes { get; set; }
        public bool Cancelling { get; set; }
        public bool OwnsTarget { get; set; }
        public bool IsUpdate { get; set; }

        public double Percent => Total > 0 ? Math.Clamp(Done * 100.0 / Total, 0, 100) : 0;
    }

    /// <summary>启动页需要在内置浏览器打开的网址（米哈云游等），由 Shell 接管。</summary>
    public event Action<string>? OpenUrlRequested;

    /// <summary>WebView2 是独立子窗口，会被上层页面自带的 WebView2 抢 z 序；覆盖层打开时先隐藏。</summary>
    public void SetWebHidden(bool hidden)
    {
        Web.Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
        // 隐藏 WebView2 后，上传弹层等覆盖页下面会露出这个底色；深色会像一块黑屏。
        Root.Background = new System.Windows.Media.SolidColorBrush(
            hidden && !ThemeService.IsDark
                ? System.Windows.Media.Color.FromRgb(0xF3, 0xF7, 0xFB)
                : System.Windows.Media.Color.FromRgb(0x0B, 0x0D, 0x12));
    }

    /// <summary>预约卡片：参数为游戏键（planet / yinyuan 等）和官网兜底链接。</summary>
    public event Action<string, string?>? ReservationRequested;

    // ---------- 1.1.20：顶部游戏图标条 ----------

    /// <summary>图标条条目：只把已定位到安装路径的游戏放上去。</summary>
    public sealed record LaunchGameEntry(string Key, string Name, System.Windows.Media.ImageSource? Icon);

    /// <summary>启动页里的当前游戏变化（网页内切换或图标条切换都会触发）。</summary>
    public event Action? GameSelectionChanged;

    public string SelectedGameKey => _selectedKey;

    /// <summary>按用户拖动后的顺序返回已定位游戏，供主界面左上角图标条使用。</summary>
    public IReadOnlyList<LaunchGameEntry> GetLocatedGames()
        => OrderedGames()
            .Where(game => IsLocated(game.Key))
            .Select(game => new LaunchGameEntry(game.Key, game.Name, LoadGameIcon(game.Key)))
            .ToList();

    /// <summary>供主界面图标条调用：切到指定游戏的启动页面。</summary>
    public void SelectGame(string key)
    {
        if (string.IsNullOrEmpty(key) || key == _selectedKey) return;
        if (MikoNestBridge.Games.All(game => game.Key != key)) return;
        _selectedKey = key;
        LoadBackgrounds(key);
        PushState();
        _ = EnsureCurrentVideoAsync();
        _ = GamePreDownloadService.PrefetchPlanAsync(key);
        GameSelectionChanged?.Invoke();
    }

    /// <summary>供主界面图标条调用：保存拖动后的顺序，并同步给启动页内的游戏菜单。</summary>
    public void ApplyGameOrder(IReadOnlyList<string> keys)
    {
        _gameOrder = keys.Where(key => !string.IsNullOrWhiteSpace(key)).Distinct().ToList();
        LauncherBackgroundService.SaveGameOrder(_gameOrder);
        PushState();
    }

    private static System.Windows.Media.ImageSource? LoadGameIcon(string key)
    {
        if (!IconFiles.TryGetValue(key, out var file)) return null;
        try
        {
            var image = new System.Windows.Media.Imaging.BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri("pack://application:,,,/Assets/Launch/icons/" + file);
            image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>1.0.80：启动页「相关内容」点击 → 交给 Shell 用软件内阅读器打开，可在阅读器里循环看下一条。</summary>
    public event Action<string>? FeedOpenRequested;

    /// <summary>1.0.80：当前选中游戏「相关内容」的原始条目（活动 / 公告 / 资讯），供阅读器拼循环顺序。</summary>
    public IReadOnlyList<GameContentService.Post> CurrentFeedPosts =>
        _feedCache.TryGetValue(_selectedKey, out var content) ? content.Posts : Array.Empty<GameContentService.Post>();

    private static readonly Dictionary<string, string> UninstallBiz = new()
    {
        ["genshin"] = "hk4e_cn",
        ["starrail"] = "hkrpg_cn",
        ["zzz"] = "nap_cn",
        ["bh3"] = "bh3_cn",
        ["hyg"] = "hyg_cn",
    };

    public LaunchView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnVisibleChanged;
        LauncherBackgroundService.BackgroundReady += OnBackgroundReady;
        GamePreDownloadService.PlanReady += OnPlanReady;
        _preTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(900),
        };
        _preTimer.Tick += (_, _) => PushPreState();
    }

    /// <summary>页面被切回来后 WebView2 / 动态壁纸可能停在黑帧，重新推送并恢复播放。</summary>
    private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!(bool)e.NewValue || !_webReady) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            PushState();
            _ = Web.CoreWebView2?.ExecuteScriptAsync(
                "try { if (window.mikoRepaintBackground) window.mikoRepaintBackground(); } catch(e) {}");
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _preTimer.Start();
        MikoNestBridge.Reload();
        LoadDx12Preferences();
        _gameOrder = LauncherBackgroundService.LoadGameOrder();
        var settings = App.SettingsService.Current;
        _showReserve = settings.ShowReserve;
        _showMhyy = settings.ShowMhyy;
        _showFeed = settings.ShowFeed;
        _showGameText = settings.ShowGameText;
        if (_webReady)
        {
            PushState();
            return;
        }
        await InitWebAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _preTimer.Stop();
        if (!_webReady) return;
        _ = Web.CoreWebView2?.ExecuteScriptAsync(
            "try { const v=document.getElementById('bgVideo'); if(v) v.pause(); } catch(e) {}");
    }

    private async Task InitWebAsync()
    {
        // 页面切回会重复触发 Loaded；WebView2 controller 不能并发创建，否则报 0x800700AA。
        if (_webInit || _webReady) return;
        _webInit = true;
        try
        {
            Directory.CreateDirectory(SettingsService.DataDirectory);
            PrepareFiles();

            await Web.EnsureCoreWebView2Async();

            var settings = Web.CoreWebView2.Settings;
            settings.AreDevToolsEnabled = false;
            settings.AreDefaultContextMenusEnabled = false;
            settings.IsStatusBarEnabled = false;
            settings.AreBrowserAcceleratorKeysEnabled = false;
            settings.IsZoomControlEnabled = false;
            Web.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 11, 13, 18);

            Web.CoreWebView2.SetVirtualHostNameToFolderMapping(
                VirtualHost, SettingsService.DataDirectory, CoreWebView2HostResourceAccessKind.Allow);
            Web.CoreWebView2.WebMessageReceived += OnWebMessage;

            // 米游社图床会校验 Referer，直接 <img src> 会被拦截成空白；统一补上官方来源。
            const string feedImageReferer = "https://www.miyoushe.com/";
            foreach (var pattern in new[]
                     {
                         "https://upload-bbs.miyoushe.com/*",
                         "https://upload-bbs.mihoyo.com/*",
                         "https://launcher-webstatic.mihoyo.com/*",
                     })
            {
                Web.CoreWebView2.AddWebResourceRequestedFilter(
                    pattern, CoreWebView2WebResourceContext.All);
            }
            Web.CoreWebView2.WebResourceRequested += (_, e) =>
            {
                try
                {
                    var host = new Uri(e.Request.Uri).Host;
                    if (host.Contains("miyoushe.com", StringComparison.OrdinalIgnoreCase) ||
                        host.Contains("mihoyo.com", StringComparison.OrdinalIgnoreCase))
                    {
                        e.Request.Headers.SetHeader("Referer", feedImageReferer);
                    }
                }
                catch
                {
                    // 非图片请求或非法 URI 直接忽略。
                }
            };
            Web.CoreWebView2.NavigationCompleted += async (_, __) =>
            {
                _webReady = true;
                SelectFirstGame();
                LoadBackgrounds(_selectedKey);
                PushState();
                _ = PrefetchFeedsAsync();
                _ = LauncherBackgroundService.PrefetchAllAsync();
                _ = GamePreDownloadService.PrefetchAllAsync();
                _ = EnsureCurrentVideoAsync();
                _ = RefreshUpdateStatesAsync();
            };
            Web.CoreWebView2.Navigate($"https://{VirtualHost}/launch/launch.html");
        }
        catch (Exception ex)
        {
            _webInit = false;
            DialogService.ShowWarning("启动页初始化失败：" + ex.Message, "MikoMiko");
        }
    }

    /// <summary>安装程序结束时调用：把启动页 HTML、壁纸与图标提前写入用户数据目录。</summary>
    internal static void PrepareLaunchAssetsForInstall()
    {
        Directory.CreateDirectory(SettingsService.DataDirectory);
        PrepareFiles();
    }

    /// <summary>把 HTML、兜底壁纸与游戏图标复制到 WebView2 虚拟目录。</summary>
    private static void PrepareFiles()
    {
        var launchDir = Path.Combine(SettingsService.DataDirectory, "launch");
        var assetDir = Path.Combine(launchDir, "assets");
        var iconDir = Path.Combine(assetDir, "icons");
        Directory.CreateDirectory(iconDir);

        CopyResource("Assets/Launch/launch.html", Path.Combine(launchDir, "launch.html"));

        foreach (var (source, target) in FallbackFiles.Values)
            CopyResource(source, Path.Combine(assetDir, target));

        foreach (var file in IconFiles.Values)
            CopyResource("Assets/Launch/icons/" + file, Path.Combine(iconDir, file));

        foreach (var file in LogoFiles)
            CopyResource("Assets/Launch/icons/" + file, Path.Combine(iconDir, file));
    }

    private static void CopyResource(string resourcePath, string targetPath)
    {
        try
        {
            using var stream = Application.GetResourceStream(
                new Uri("pack://application:,,,/" + resourcePath))?.Stream;
            if (stream == null) return;
            using var fs = File.Create(targetPath);
            stream.CopyTo(fs);
        }
        catch
        {
            // 资源缺失时页面仍有兜底背景
        }
    }

    // ---------- 状态推送 ----------

    private List<NestGame> OrderedGames()
    {
        var result = new List<NestGame>();
        var remaining = MikoNestBridge.Games.ToList();
        var preferred = _gameOrder.Count > 0
            ? _gameOrder
            : MikoNestBridge.Settings.LaunchGameOrder ?? new List<string>();
        foreach (var key in preferred)
        {
            var game = remaining.FirstOrDefault(g => g.Key == key);
            if (game == null) continue;
            result.Add(game);
            remaining.Remove(game);
        }
        result.AddRange(remaining);
        return result;
    }

    private void SelectFirstGame()
    {
        var first = OrderedGames().FirstOrDefault();
        if (first != null) _selectedKey = first.Key;
    }

    private void LoadBackgrounds(string key)
    {
        var cached = LauncherBackgroundService.GetCached(key);
        _bgItems = cached?.Items ?? new List<LauncherBackgroundService.BackgroundItem>();
        _bgIndex = Math.Clamp(LauncherBackgroundService.LoadIndex(key), 0,
            Math.Max(0, _bgItems.Count - 1));
        _paused = false;
        _preparing = false;
        _ = LoadFeedAsync(key);
        _ = PrefetchFeedsAsync();
        _ = RefreshOfficialAsync(key);
    }

    /// <summary>后台逐个游戏预取「相关内容」，避免并发请求被米游社接口限流导致大量卡片没有封面。</summary>
    private async Task PrefetchFeedsAsync()
    {
        var keys = new[] { "genshin", "starrail", "zzz", "bh3", "hyg" };
        foreach (var key in keys)
        {
            await LoadFeedAsync(key).ConfigureAwait(false);
            await Task.Delay(350).ConfigureAwait(false);
        }
        // 首轮失败或只拿到部分内容的游戏再补一次，封面下载不阻塞下一轮。
        foreach (var key in keys.Where(k => !_feedCache.ContainsKey(k)))
        {
            await LoadFeedAsync(key).ConfigureAwait(false);
            await Task.Delay(350).ConfigureAwait(false);
        }
    }

    private static readonly HttpClient FeedImageHttp = new() { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>把「相关内容」的封面提前下载到本地虚拟目录，卡片轮播时直接读本地图，避免现场加载空白。</summary>
    private async Task CacheFeedCoversAsync(GameContentService.Content content)
    {
        var dir = Path.Combine(SettingsService.DataDirectory, "launch", "feed-cache");
        Directory.CreateDirectory(dir);
        using var gate = new SemaphoreSlim(4, 4);
        var added = false;

        async Task DownloadAsync(GameContentService.Post post)
        {
            var src = post.Cover;
            if (string.IsNullOrWhiteSpace(src)) return;
            if (src.StartsWith("//", StringComparison.Ordinal)) src = "https:" + src;
            if (_feedCoverCache.ContainsKey(post.Cover)) return;

            string? local = null;
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var name = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(src)).AsSpan(0, 10));
                var existing = Directory.EnumerateFiles(dir, name + ".*").FirstOrDefault();
                if (existing != null)
                {
                    local = existing;
                }
                else
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, src);
                    request.Headers.UserAgent.ParseAdd(
                        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) MikoMiko/" + AppInfo.Version +
                        " AppleWebKit/537.36 Chrome/120 Safari/537.36");
                    request.Headers.Referrer = new Uri("https://www.miyoushe.com/");
                    using var response = await FeedImageHttp.SendAsync(request).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode) return;
                    var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    if (bytes.Length == 0 || bytes.Length > 12 * 1024 * 1024) return;
                    var media = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
                    var ext = media.Contains("png") ? ".png"
                        : media.Contains("webp") ? ".webp"
                        : media.Contains("gif") ? ".gif"
                        : media.Contains("jpeg") || media.Contains("jpg") ? ".jpg"
                        : ".jpg";
                    var path = Path.Combine(dir, name + ext);
                    await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
                    local = path;
                }
            }
            catch
            {
                return;
            }
            finally
            {
                gate.Release();
            }

            if (local == null) return;
            var url = ToUrl(local);
            if (url == null) return;
            _feedCoverCache[post.Cover] = url;
            added = true;
        }

        await Task.WhenAll(content.Posts.Select(DownloadAsync)).ConfigureAwait(false);
        if (added)
        {
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_webReady) PushState();
            }));
        }
    }

    /// <summary>官方启动器「相关内容」：活动 / 公告 / 资讯，直接取 HoYoPlay 数据。</summary>
    private async Task LoadFeedAsync(string key)
    {
        if (_feedCache.ContainsKey(key) || !_feedLoading.Add(key)) return;
        if (key == _selectedKey) PushState();

        var content = await GameContentService.LoadAsync(key).ConfigureAwait(false);
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            _feedLoading.Remove(key);
            if (content.Posts.Count > 0)
            {
                _feedCache[key] = content;
                if (key == _selectedKey) PushState();
                _ = CacheFeedCoversAsync(content);
                return;
            }
            if (key == _selectedKey) PushState();
        }));
    }

    private async Task RefreshOfficialAsync(string key)
    {
        var meta = await LauncherBackgroundService.RefreshAsync(key);
        if (meta == null || key != _selectedKey) return;

        var oldIndex = _bgIndex;
        _bgItems = meta.Items;
        _bgIndex = Math.Clamp(LauncherBackgroundService.LoadIndex(key), 0,
            Math.Max(0, _bgItems.Count - 1));
        if (_bgItems.Count == 0) _bgIndex = oldIndex;
        PushState();
    }

    private void OnBackgroundReady(string key)
    {
        if (!_webReady || key != _selectedKey) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var cached = LauncherBackgroundService.GetCached(key);
            if (cached == null) return;
            _bgItems = cached.Items;
            _bgIndex = Math.Clamp(_bgIndex, 0, Math.Max(0, _bgItems.Count - 1));
            PushState();
        }));
    }

    private void OnPlanReady(string key)
    {
        if (!_webReady) return;
        Dispatcher.BeginInvoke(new Action(PushState), System.Windows.Threading.DispatcherPriority.Background);
    }

    private static object? PrePlanFor(string key)
    {
        var plan = GamePreDownloadService.GetCachedPlan(key);
        return plan is null ? null : PrePlanPayload(plan);
    }

    private static object PrePlanPayload(GamePreDownloadService.PlanInfo plan) => new
    {
        version = plan.Version,
        currentVersion = plan.CurrentVersion,
        mode = plan.Mode,
        gameSize = plan.GameSize,
        gameParts = plan.GameParts,
        audioSize = plan.AudioSize,
        requiredSpace = plan.RequiredSpace,
        audioOptions = plan.AudioOptions.Select(x => new
        {
            language = x.Language,
            label = x.Label,
            size = x.Size,
            parts = x.Parts,
        }).ToList(),
    };

    private void PushState()
    {
        if (!_webReady) return;

        // 以持久化设置为准，避免页面初始化先拿到旧字段导致开关失效。
        var saved = App.SettingsService.Current;
        _showReserve = saved.ShowReserve;
        _showMhyy = saved.ShowMhyy;
        _showFeed = saved.ShowFeed;
        _showGameText = saved.ShowGameText;

        var games = OrderedGames().Select(game => new
        {
            key = game.Key,
            name = game.Name,
            located = IsLocated(game.Key),
            running = _runningGames.Contains(game.Key),
            preDownload = _updateStates.TryGetValue(game.Key, out var update) && update.HasPreDownload,
            preDownloadVisible = _updateStates.TryGetValue(game.Key, out var preState) && preState.HasPreDownload,
            preDownloadVersion = _updateStates.TryGetValue(game.Key, out var version) ? version.PreVersion : "",
            hasUpdate = _updateStates.TryGetValue(game.Key, out var pending) && pending.HasUpdate,
            updateVersion = _updateStates.TryGetValue(game.Key, out var pendingVersion) ? pendingVersion.MainVersion : "",
            prePlan = PrePlanFor(game.Key),
            dx12Supported = game.Key == "zzz",
            dx12Enabled = game.Key == "zzz" && IsDx12Enabled(game.Key),
            icon = IconFiles.TryGetValue(game.Key, out var iconFile)
                ? ToUrl(Path.Combine(SettingsService.DataDirectory, "launch", "assets", "icons", iconFile))
                : null,
        }).ToList();

        var officialItems = new List<object>();
        foreach (var item in _bgItems)
        {
            if (item.ImagePath == null) continue;
            officialItems.Add(new
            {
                id = item.Id,
                image = ToUrl(item.ImagePath),
                // 本地缓存尚未下载完成时先直接播放官方视频流，
                // 与官方启动器一致，避免选中动态壁纸后长时间停在静态首帧。
                video = ToUrl(item.VideoPath) ?? item.VideoUrl,
                localVideo = ToUrl(item.VideoPath),
            });
        }

        // 官方壁纸同步完成前先用内置同款壁纸占位，避免启动页整块变黑；
        // 一旦官方列表到达，会立即替换为官方壁纸。
        var items = new List<object>(officialItems);
        var usingFallback = false;
        if (officialItems.Count == 0 && FallbackFiles.TryGetValue(_selectedKey, out var fallback))
        {
            var path = Path.Combine(SettingsService.DataDirectory, "launch", "assets", fallback.Target);
            var url = ToUrl(path);
            if (url != null)
            {
                items.Add(new { id = "fallback", image = url, video = (string?)null });
                usingFallback = true;
            }
        }

        _bgIndex = Math.Clamp(_bgIndex, 0, Math.Max(0, items.Count - 1));
        var shownIndex = usingFallback ? 0 : _bgIndex;

        var selectedGame = MikoNestBridge.Games.FirstOrDefault(g => g.Key == _selectedKey);
        var selectedDir = MikoNestBridge.GetGameDir(_selectedKey);
        var selectedExe = MikoNestBridge.FindGameExe(_selectedKey);
        var gameInfo = new
        {
            name = selectedGame?.Name ?? _selectedKey,
            exe = selectedGame is null ? "" : string.Join(" / ", selectedGame.ExeNames),
            dir = selectedDir ?? "",
            free = FormatFreeSpace(selectedDir),
            located = selectedExe != null,
        };

        var preloadImages = new List<string>();
        foreach (var feed in _feedCache.Values)
        {
            foreach (var post in feed.Posts)
            {
                if (string.IsNullOrWhiteSpace(post.Cover)) continue;
                var cover = _feedCoverCache.TryGetValue(post.Cover, out var localCover) ? localCover : post.Cover;
                if (!preloadImages.Contains(cover)) preloadImages.Add(cover);
            }
        }
        foreach (var gameKey in new[] { "genshin", "starrail", "zzz", "bh3", "hyg" })
        {
            var cached = LauncherBackgroundService.GetCached(gameKey);
            if (cached == null) continue;
            foreach (var item in cached.Items)
            {
                if (item.ImagePath == null) continue;
                var url = ToUrl(item.ImagePath);
                if (url != null && !preloadImages.Contains(url)) preloadImages.Add(url);
            }
        }

        var state = new
        {
            games,
            selected = _selectedKey,
            feed = BuildFeed(_selectedKey),
            backgrounds = items,
            officialBackgrounds = officialItems,
            preloadImages,
            index = shownIndex,
            officialIndex = _bgIndex,
            paused = _paused,
            preparing = _preparing,
            showReserve = _showReserve,
            showMhyy = _showMhyy,
            showFeed = _showFeed,
            showGameText = _showGameText,
            accent = "#4EA4DD",
            hint = BuildHint(),
            customBackground = false,
            gameInfo,
            install = InstallStateFor(_selectedKey),
            resume = ResumeStateFor(_selectedKey),
            pre = PreStateFor(_selectedKey),
            lang = Loc.Instance.Language,
            texts = Services.LaunchWebTexts.BuildMap(),
        };

        _lastPreSignature = PreSignature(_selectedKey);
        _ = Web.CoreWebView2.ExecuteScriptAsync(
            $"window.mikoInit({JsonSerializer.Serialize(state)});");
    }

    private object? PreStateFor(string key)
    {
        var status = GamePreDownloadService.GetStatus(key);
        if (status is null) return null;
        var percent = status.Total > 0
            ? Math.Clamp(status.Done * 100.0 / status.Total, 0, 100)
            : 0;
        return new
        {
            phase = status.Phase,
            version = status.Version,
            percent,
            done = status.Done,
            total = status.Total,
            speed = status.Speed,
            eta = status.EtaSeconds,
            includeGame = status.IncludeGame,
            languages = status.Languages,
            error = status.Error,
        };
    }

    private void PushPreState()
    {
        if (!_webReady) return;
        var signature = PreSignature(_selectedKey);
        if (signature == _lastPreSignature) return;
        _lastPreSignature = signature;
        PushPatch(new { pre = PreStateFor(_selectedKey) });
    }

    private static string PreSignature(string key)
    {
        var status = GamePreDownloadService.GetStatus(key);
        return status is null
            ? "none"
            : $"{status.Phase}|{status.Done}|{status.Total}|{status.Error}";
    }

    private object BuildFeed(string key)
    {
        var game = MikoNestBridge.Games.FirstOrDefault(g => g.Key == key);
        var cached = _feedCache.TryGetValue(key, out var content) ? content : null;
        var items = cached?.Posts.Select(post => new
        {
            kind = post.Kind,
            title = post.Title,
            date = post.Date,
            url = post.Url,
            cover = _feedCoverCache.TryGetValue(post.Cover, out var localCover) ? localCover : post.Cover,
        }).ToArray() ?? Array.Empty<object>();

        return new
        {
            title = $"{game?.Name ?? cached?.GameName ?? "当前游戏"} · 相关内容",
            loading = _feedLoading.Contains(key),
            failed = cached == null && !_feedLoading.Contains(key),
            icon = IconFiles.TryGetValue(key, out var iconFile)
                ? $"https://{VirtualHost}/launch/assets/icons/{iconFile}"
                : "",
            items,
            tabs = new[]
            {
                new { key = "activity", label = "活动" },
                new { key = "announce", label = "公告" },
                new { key = "info", label = "资讯" },
            },
        };
    }

    private void PushPatch(object patch)
    {
        if (!_webReady) return;
        _ = Web.CoreWebView2.ExecuteScriptAsync(
            $"window.mikoUpdate({JsonSerializer.Serialize(patch)});");
    }

    private object? InstallStateFor(string key)
    {
        if (!_installJobs.TryGetValue(key, out var job)) return null;
        return new
        {
            active = true,
            paused = job.Pause.IsPaused,
            cancelling = job.Cancelling,
            isUpdate = job.IsUpdate,
            percent = Math.Round(job.Percent, 1),
            stage = job.Stage,
            done = FormatSize(job.Done),
            total = FormatSize(job.Total),
            downloadDone = FormatSize(job.DownloadDone),
            downloadTotal = FormatSize(job.DownloadTotal),
            downloadDoneBytes = job.DownloadDone,
            downloadTotalBytes = job.DownloadTotal,
            installDone = FormatSize(job.InstallDone),
            installTotal = FormatSize(job.InstallTotal),
            installDoneBytes = job.InstallDone,
            installTotalBytes = job.InstallTotal,
            speed = job.Speed > 0 ? $"{job.Speed / 1024.0 / 1024.0:0.0} MB/s" : string.Empty,
            speedBytes = job.Speed,
            downloadSpeed = job.DownloadSpeed > 0 ? $"{job.DownloadSpeed / 1024.0 / 1024.0:0.00} MB/s" : string.Empty,
            installSpeed = job.InstallSpeed > 0 ? $"{job.InstallSpeed / 1024.0 / 1024.0:0.00} MB/s" : string.Empty,
        };
    }

    private void PushInstallState(string key)
    {
        if (key != _selectedKey) return;
        PushPatch(new
        {
            install = InstallStateFor(key),
            hint = BuildHint(),
        });
    }

    /// <summary>
    /// 上次未完成的下载任务（退出 / 被杀进程 / 取消后保留）：返回累计进度与上次的安装目录，
    /// 启动页主按钮据此显示「继续安装 x%」，点击后沿用上次目录校验续传，不再从头下载、旧文件也不再白占空间。
    /// </summary>
    private object? ResumeStateFor(string key)
    {
        if (_installJobs.ContainsKey(key)) return null;
        if (MikoNestBridge.FindGameExe(key) != null) return null;
        var pending = GameDownloadState.GetUnfinishedTask(key);
        if (pending is null) return null;
        if (pending.Mode != "install" && pending.Mode != "update") return null;
        var total = pending.TotalBytes > 0 ? pending.TotalBytes : pending.TotalInstallBytes;
        var done = pending.TotalBytes > 0 ? pending.DoneBytes : pending.InstallDoneBytes;
        if (total <= 0) return null;
        var percent = Math.Clamp(done * 100.0 / total, 0, 100);
        return new
        {
            active = true,
            isUpdate = string.Equals(pending.Mode, "update", StringComparison.OrdinalIgnoreCase),
            targetDir = pending.TargetDir,
            version = pending.Version,
            percent = Math.Round(percent, 1),
            done = FormatSize(done),
            total = FormatSize(total),
            doneBytes = done,
            totalBytes = total,
        };
    }

    private async Task RunInstallAsync(string key, string name, string target, string language, bool isUpdate = false)
    {
        if (_installJobs.ContainsKey(key)) return;

        var job = new InstallJob { GameKey = key, Target = target, IsUpdate = isUpdate };
        try
        {
            // 安装前目标目录为空时，整个目录都是这次安装新建的，取消可以直接清掉。
            job.OwnsTarget = !Directory.Exists(target) || !Directory.EnumerateFileSystemEntries(target).Any();
        }
        catch
        {
            job.OwnsTarget = false;
        }
        _installJobs[key] = job;
        PushInstallState(key);
        Toast($"已开始安装「{name}」，可在按钮上暂停");

        var progress = new Progress<GameInstallService.Progress>(p =>
        {
            var total = p.Total > 0 ? p.Total : p.InstallTotal;
            var done = p.Done > 0 ? p.Done : p.InstallDone;
            var stage = string.IsNullOrWhiteSpace(p.Stage) ? job.Stage : p.Stage;
            if (job.Pause.IsPaused) stage = "已暂停，正在完成当前分块";
            else if (job.Cancelling) stage = "正在取消，已下载进度会保留…";

            job.Stage = stage;
            job.Done = done;
            job.Total = total;
            job.DownloadDone = p.Done;
            job.DownloadTotal = p.Total;
            job.InstallDone = p.InstallDone;
            job.InstallTotal = p.InstallTotal;
            job.Speed = p.BytesPerSecond;
            var nowTick = Stopwatch.GetTimestamp();
            if (job.LastSpeedTick == 0)
            {
                job.LastSpeedTick = nowTick;
                job.LastDownloadBytes = p.Done;
                job.LastInstallBytes = p.InstallDone;
            }
            else
            {
                var seconds = (nowTick - job.LastSpeedTick) / (double)Stopwatch.Frequency;
                if (seconds >= 0.45)
                {
                    var downloadDelta = Math.Max(0, p.Done - job.LastDownloadBytes);
                    var installDelta = Math.Max(0, p.InstallDone - job.LastInstallBytes);
                    if (downloadDelta > 0) job.DownloadSpeed = downloadDelta / seconds;
                    if (installDelta > 0) job.InstallSpeed = installDelta / seconds;
                    job.LastSpeedTick = nowTick;
                    job.LastDownloadBytes = p.Done;
                    job.LastInstallBytes = p.InstallDone;
                }
            }
            PushInstallState(key);
        });

        try
        {
            var installed = await GameInstallService.InstallAsync(
                key, target, language, progress, job.Cts.Token, job.Pause, isUpdate);
            MikoNestBridge.SetLocalGamePath(key, installed);
            SaveInstalledByApp(key, installed);
            _updateStates.Remove(key);
            Toast(isUpdate ? $"「{name}」更新完成，可以开始游戏了" : $"「{name}」安装完成，可以开始游戏了");
        }
        catch (OperationCanceledException)
        {
            CleanupCancelledInstall(job);
            Toast(isUpdate ? "已取消更新，已下载进度已保留，下次继续更新从断点恢复" : "已取消安装，已下载进度已保留，下次继续安装从断点恢复");
        }
        catch (Exception ex)
        {
            Toast(isUpdate ? $"「{name}」更新失败：{ex.Message}" : $"「{name}」安装失败：{ex.Message}");
        }
        finally
        {
            _installJobs.Remove(key);
            if (key == _selectedKey) PushState();
        }
    }

    private void ToggleInstallPause(string key)
    {
        if (!_installJobs.TryGetValue(key, out var job) || job.Cancelling) return;
        if (job.Pause.IsPaused)
        {
            job.Pause.Resume();
            job.Stage = job.IsUpdate ? "继续更新…" : "继续安装…";
            Toast(job.IsUpdate ? "已继续更新" : "已继续安装");
        }
        else
        {
            job.Pause.Pause();
            job.Stage = "已暂停，正在完成当前分块";
            Toast(job.IsUpdate ? "更新已暂停" : "安装已暂停");
        }
        PushInstallState(key);
    }

    private void CancelInstall(string key)
    {
        if (!_installJobs.TryGetValue(key, out var job) || job.Cancelling) return;
        job.Cancelling = true;
        job.Stage = job.IsUpdate ? "正在取消更新并清理…" : "正在取消安装并清理…";
        job.Cts.Cancel();
        job.Pause.Resume();
        PushInstallState(key);
        Toast(job.IsUpdate ? "正在取消更新并清理本次写入的文件" : "正在取消安装并清理本次写入的文件");
    }

    /// <summary>取消安装后收拾目录：本次新建的目录整体删除，原来就有内容的只清空目录壳。</summary>
    private static void CleanupCancelledInstall(InstallJob job)
    {
        // 断点续传：取消时不再删除目标目录或已写入的文件，已完成的文件与 .part 都保留，
        // 下次点「开始游戏 / 获取游戏 / 更新游戏」会先校验本地文件再从断点继续；这里只清空空目录。
        try
        {
            if (string.IsNullOrWhiteSpace(job.Target) || !Directory.Exists(job.Target)) return;
            foreach (var dir in Directory.GetDirectories(job.Target, "*", SearchOption.AllDirectories)
                         .OrderByDescending(path => path.Length))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                        Directory.Delete(dir, recursive: false);
                }
                catch
                {
                    // 被占用的目录留给后续手动清理
                }
            }
        }
        catch
        {
            // 清理失败不覆盖取消结果
        }
    }

    private static string InstallRegistryFile =>
        Path.Combine(SettingsService.DataDirectory, "launch-installed-games.json");

    private static Dictionary<string, string> LoadInstalledByApp()
    {
        try
        {
            if (!File.Exists(InstallRegistryFile)) return new();
            return JsonSerializer.Deserialize<Dictionary<string, string>>(
                       File.ReadAllText(InstallRegistryFile)) ?? new();
        }
        catch
        {
            return new();
        }
    }

    private static void SaveInstalledByApp(string key, string path)
    {
        try
        {
            var map = LoadInstalledByApp();
            map[key] = path;
            Directory.CreateDirectory(SettingsService.DataDirectory);
            File.WriteAllText(InstallRegistryFile, JsonSerializer.Serialize(map));
        }
        catch
        {
            // 记录失败不影响游戏启动
        }
    }

    private static void RemoveInstalledByApp(string key)
    {
        try
        {
            var map = LoadInstalledByApp();
            if (!map.Remove(key)) return;
            File.WriteAllText(InstallRegistryFile, JsonSerializer.Serialize(map));
        }
        catch
        {
            // 清理失败不影响卸载流程
        }
    }

    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private void Toast(string text)
    {
        if (!_webReady) return;
        _ = Web.CoreWebView2.ExecuteScriptAsync($"window.mikoToast({JsonSerializer.Serialize(text)});");
    }

    private string BuildHint()
    {
        if (_installJobs.TryGetValue(_selectedKey, out var job))
        {
            // 安装中只保留主按钮悬停卡里的进度，页面提示区不再显示“正在写入 xxx”。
            return job.Cancelling ? "正在取消，已下载进度会保留…" : string.Empty;
        }
        if (_runningGames.Contains(_selectedKey)) return "游戏运行中，退出游戏后按钮会自动恢复。";
        if (MikoNestBridge.GetGameDir(_selectedKey) == null &&
            GameDownloadState.GetUnfinishedTask(_selectedKey) is { } pending2 &&
            (pending2.Mode == "install" || pending2.Mode == "update"))
        {
            var t = pending2.TotalBytes > 0 ? pending2.TotalBytes : pending2.TotalInstallBytes;
            var d = pending2.TotalBytes > 0 ? pending2.DoneBytes : pending2.InstallDoneBytes;
            if (t > 0)
                return $"{FormatSize(d)} / {FormatSize(t)}";
        }
        var dir = MikoNestBridge.GetGameDir(_selectedKey);
        if (dir == null) return "未找到本地游戏，点「获取游戏」即可立即安装。";
        if (MikoNestBridge.FindGameExe(_selectedKey) == null)
            return "已找到游戏目录，但没有找到主程序：" + dir + "；点「定位游戏」重新选择包含游戏程序的文件夹。";
        return "已定位：" + dir;
    }

    private bool IsLocated(string key) => MikoNestBridge.FindGameExe(key) != null;

    private static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "0 B";
        var units = new[] { "B", "KB", "MB", "GB", "TB" };
        var value = (double)bytes;
        var i = 0;
        while (value >= 1024 && i < units.Length - 1)
        {
            value /= 1024;
            i++;
        }
        return $"{value:0.##} {units[i]}";
    }

    private static string FormatFreeSpace(string? dir)
    {
        try
        {
            var root = dir is null ? null : Path.GetPathRoot(dir);
            if (string.IsNullOrWhiteSpace(root)) return "—";
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return "—";
            return (drive.AvailableFreeSpace / 1024d / 1024d / 1024d).ToString("0.0") + " GB";
        }
        catch
        {
            return "—";
        }
    }

    private string? ToUrl(string? absolutePath)
    {
        if (string.IsNullOrWhiteSpace(absolutePath)) return null;
        var full = Path.GetFullPath(absolutePath).Replace('\\', '/');
        var root = Path.GetFullPath(SettingsService.DataDirectory).Replace('\\', '/').TrimEnd('/');
        if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            return $"https://{VirtualHost}" + full[root.Length..];
        return null;
    }

    // ---------- 页面消息 ----------

    private async void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string type;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            type = doc.RootElement.GetProperty("type").GetString() ?? "";
        }
        catch
        {
            return;
        }

        try
        {
            switch (type)
            {
                case "ready":
                    PushState();
                    break;

                case "selectGame":
                {
                    var key = ReadString(e.WebMessageAsJson, "key");
                    if (string.IsNullOrEmpty(key) || key == _selectedKey) break;
                    if (MikoNestBridge.Games.All(g => g.Key != key)) break;
                    SelectGame(key);
                    break;
                }

                case "bg":
                    await SelectBackgroundAsync((int)ReadNumber(e.WebMessageAsJson, "index"));
                    break;

                case "officialBg":
                    await SelectBackgroundAsync((int)ReadNumber(e.WebMessageAsJson, "index"));
                    break;

                case "pauseToggle":
                    _paused = !_paused;
                    PushPatch(new { paused = _paused });
                    break;

                case "uiFlag":
                {
                    var name = ReadString(e.WebMessageAsJson, "name");
                    var value = ReadNumber(e.WebMessageAsJson, "value") != 0;
                    if (name == "showReserve") _showReserve = value;
                    else if (name == "showMhyy") _showMhyy = value;
                    else if (name == "showFeed") _showFeed = value;
                    else if (name == "showGameText") _showGameText = value;
                    else break;

                    var settings = App.SettingsService.Current;
                    settings.ShowReserve = _showReserve;
                    settings.ShowMhyy = _showMhyy;
                    settings.ShowFeed = _showFeed;
                    settings.ShowGameText = _showGameText;
                    PushPatch(new { showReserve = _showReserve, showMhyy = _showMhyy, showFeed = _showFeed, showGameText = _showGameText });
                    break;
                }

                case "saveBg":
                    SaveCurrentBackground();
                    break;

                case "start":
                    await StartGameAsync();
                    break;

                case "update":
                    UpdateGame();
                    break;

                case "install":
                    if (_installJobs.ContainsKey(_selectedKey)) ToggleInstallPause(_selectedKey);
                    else InstallGame();
                    break;

                case "installPauseToggle":
                    ToggleInstallPause(_selectedKey);
                    break;

                case "cancelInstall":
                    CancelInstall(_selectedKey);
                    break;

                case "predownload":
                case "preOpen":
                {
                    // 启动页打开时已经预取过计划，这里直接取缓存，点击即时弹出。
                    var plan = GamePreDownloadService.GetCachedPlan(_selectedKey);
                    if (plan is null)
                        plan = await GamePreDownloadService.GetPlanAsync(_selectedKey);
                    if (plan is null)
                    {
                        Toast("当前没有可预下载的官方资源");
                        break;
                    }
                    _ = Web.CoreWebView2.ExecuteScriptAsync(
                        $"window.mikoPrePlan({JsonSerializer.Serialize(PrePlanPayload(plan))});");
                    break;
                }

                case "preStart":
                {
                    var includeGame = ReadBool(e.WebMessageAsJson, "includeGame");
                    var languages = ReadStringArray(e.WebMessageAsJson, "languages");
                    var ok = await GamePreDownloadService.StartAsync(_selectedKey, includeGame, languages);
                    PushPreState();
                    if (!ok) Toast("预下载启动失败，请检查磁盘空间或网络");
                    break;
                }

                case "prePause":
                    GamePreDownloadService.Pause(_selectedKey);
                    PushPreState();
                    break;

                case "preResume":
                    GamePreDownloadService.Resume(_selectedKey);
                    PushPreState();
                    break;

                case "preCancel":
                    GamePreDownloadService.Cancel(_selectedKey);
                    PushPreState();
                    break;

                case "preClear":
                    await GamePreDownloadService.ClearAsync(_selectedKey);
                    PushPreState();
                    break;

                case "moveGame":
                {
                    var key = ReadString(e.WebMessageAsJson, "key");
                    var delta = (int)ReadNumber(e.WebMessageAsJson, "delta");
                    if (string.IsNullOrEmpty(key) || delta == 0) break;
                    var ordered = OrderedGames().Select(g => g.Key).ToList();
                    var index = ordered.IndexOf(key);
                    if (index < 0) break;
                    var target = Math.Clamp(index + delta, 0, ordered.Count - 1);
                    if (target == index) break;
                    ordered.RemoveAt(index);
                    ordered.Insert(target, key);
                    _gameOrder = ordered;
                    LauncherBackgroundService.SaveGameOrder(ordered);
                    PushState();
                    break;
                }

                case "reorderGames":
                {
                    var keys = ReadStringArray(e.WebMessageAsJson, "keys");
                    if (keys.Count == 0) break;
                    var ordered = OrderedGames().Select(g => g.Key).ToList();
                    // 只接受同一批游戏的重排结果，避免前端状态过期时把列表改乱
                    if (keys.Count != ordered.Count || keys.Any(k => !ordered.Contains(k))) break;
                    _gameOrder = keys;
                    LauncherBackgroundService.SaveGameOrder(keys);
                    PushState();
                    break;
                }

                case "locate":
                    PickGame();
                    break;

                case "dx12":
                {
                    var enabled = ReadBool(e.WebMessageAsJson, "enabled");
                    _dx12Prefs[_selectedKey] = enabled;
                    SaveDx12Preferences();
                    PushState();
                    break;
                }

                case "openDir":
                    OpenGameDir();
                    break;

                case "uninstall":
                    UninstallGame();
                    break;

                case "openFeed":
                {
                    var url = ReadString(e.WebMessageAsJson, "url");
                    if (string.IsNullOrWhiteSpace(url)) break;
                    // 1.0.80：相关内容在软件内阅读器打开（帖子阅读器样式），不再直接丢给网页视图。
                    if (FeedOpenRequested is { } handler) handler(url);
                    else OpenUrlRequested?.Invoke(url);
                    break;
                }

                case "mhyy":
                    OpenUrlRequested?.Invoke("https://mhyy.mihoyo.com/");
                    break;

                case "reserve":
                {
                    var game = ReadString(e.WebMessageAsJson, "game");
                    var url = ReadString(e.WebMessageAsJson, "url");
                    if (!string.IsNullOrEmpty(game))
                    {
                        ReservationRequested?.Invoke(game, url);
                    }
                    else if (!string.IsNullOrEmpty(url))
                    {
                        OpenUrlRequested?.Invoke(url);
                    }
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Toast("操作失败：" + ex.Message);
        }
    }

    private static string? ReadString(string json, string property)
        => JsonDocument.Parse(json).RootElement.TryGetProperty(property, out var value) &&
           value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static double ReadNumber(string json, string property)
        => JsonDocument.Parse(json).RootElement.TryGetProperty(property, out var value) &&
           value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : 0;

    private static bool ReadBool(string json, string property)
        => JsonDocument.Parse(json).RootElement.TryGetProperty(property, out var value) &&
           (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False) &&
           value.GetBoolean();

    private static List<string> ReadStringArray(string json, string property)
    {
        var result = new List<string>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.Array)
            return result;
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var text = item.GetString();
                if (!string.IsNullOrWhiteSpace(text)) result.Add(text);
            }
        }
        return result;
    }

    // ---------- 壁纸 ----------

    private async Task SelectBackgroundAsync(int index)
    {
        if (index < 0 || index >= _bgItems.Count) return;

        _bgIndex = index;
        _paused = false;
        LauncherBackgroundService.SaveIndex(_selectedKey, index);

        // 静态图立即上屏，动态壁纸在后台落盘；未落盘时 HTML 直接用官方视频流播放。
        var item = _bgItems[index];
        PushState();
        if (item.VideoPath == null && !string.IsNullOrWhiteSpace(item.VideoUrl))
            _ = BackgroundVideoAsync(_selectedKey, item);
    }

    private async Task EnsureCurrentVideoAsync()
    {
        var item = _bgIndex >= 0 && _bgIndex < _bgItems.Count ? _bgItems[_bgIndex] : null;
        if (item == null || item.VideoPath != null || string.IsNullOrWhiteSpace(item.VideoUrl)) return;
        await BackgroundVideoAsync(_selectedKey, item);
    }

    private async Task BackgroundVideoAsync(string key, LauncherBackgroundService.BackgroundItem item)
    {
        await LauncherBackgroundService.EnsureVideoAsync(key, item.Id);
        if (key != _selectedKey) return;
        var cached = LauncherBackgroundService.GetCached(key);
        if (cached != null) _bgItems = cached.Items;
        PushState();
    }

    private void SaveCurrentBackground()
    {
        var item = _bgIndex >= 0 && _bgIndex < _bgItems.Count ? _bgItems[_bgIndex] : null;
        var source = item?.VideoPath ?? item?.ImagePath ??
                     LauncherBackgroundService.FallbackImage(_selectedKey);
        if (source == null || !File.Exists(source))
        {
            Toast("当前壁纸还没有下载完成，无法保存");
            return;
        }

        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                "MikoMiko 壁纸");
            Directory.CreateDirectory(dir);
            var gameName = MikoNestBridge.Games.FirstOrDefault(g => g.Key == _selectedKey)?.Name ?? _selectedKey;
            File.Copy(source, Path.Combine(dir, gameName + "_" + Path.GetFileName(source)), true);
            Toast("壁纸已保存到 图片\\MikoMiko 壁纸");
        }
        catch (Exception ex)
        {
            Toast("保存失败：" + ex.Message);
        }
    }

    // ---------- 定位与启动 ----------

    private async void PickGame()
    {
        var game = MikoNestBridge.Games.FirstOrDefault(g => g.Key == _selectedKey);
        if (game == null) return;

        var dialog = new OpenFileDialog
        {
            Title = $"定位「{game.Name}」游戏程序",
            Filter = "游戏程序|*.exe|所有文件|*.*",
            CheckFileExists = true,
        };
        var dir = MikoNestBridge.GetGameDir(_selectedKey);
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            dialog.InitialDirectory = dir;

        var exe = MikoNestBridge.FindGameExe(_selectedKey);
        if (exe != null) dialog.FileName = Path.GetFileName(exe);

        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var selected = Path.GetDirectoryName(dialog.FileName);
        if (string.IsNullOrEmpty(selected)) return;

        MikoNestBridge.SetLocalGamePath(_selectedKey, selected);
        _updateStates.Remove(_selectedKey);
        PromoteLocatedGame(_selectedKey);
        PushState();
        GameSelectionChanged?.Invoke();
        await RefreshUpdateStatesAsync();
        Toast($"已保存「{game.Name}」的安装位置");
    }

    /// <summary>
    /// 1.3.60：刚定位好的游戏在「全部游戏」里往上移，排到上一个已定位游戏的下面，
    /// 其余游戏保持原有相对顺序，并把新顺序落盘。
    /// </summary>
    private void PromoteLocatedGame(string key)
    {
        if (string.IsNullOrEmpty(key)) return;
        var ordered = OrderedGames().Select(game => game.Key).ToList();
        if (!ordered.Remove(key)) return;
        var insertAt = -1;
        for (var i = 0; i < ordered.Count; i++)
        {
            if (IsLocated(ordered[i])) insertAt = i;
        }
        ordered.Insert(insertAt + 1 > ordered.Count ? ordered.Count : insertAt + 1, key);
        _gameOrder = ordered;
        LauncherBackgroundService.SaveGameOrder(ordered);
    }

    private void OpenGameDir()
    {
        var dir = MikoNestBridge.GetGameDir(_selectedKey);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            Toast("尚未定位到安装目录，请先点「重新定位游戏」");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{dir}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Toast("打开目录失败：" + ex.Message);
        }
    }

    /// <summary>MikoMiko 直接安装的游戏自行删除并清理；官方启动器安装的游戏仍走官方卸载入口。</summary>
    private void UninstallGame()
    {
        if (_installJobs.ContainsKey(_selectedKey))
        {
            CancelInstall(_selectedKey);
            return;
        }

        var game = MikoNestBridge.Games.FirstOrDefault(g => g.Key == _selectedKey);
        var dir = MikoNestBridge.GetGameDir(_selectedKey);
        if (game == null || string.IsNullOrWhiteSpace(dir))
        {
            Toast("尚未定位到游戏目录，无法卸载");
            return;
        }

        var installedByApp = LoadInstalledByApp();
        var appPath = installedByApp.GetValueOrDefault(_selectedKey);
        if (!string.IsNullOrWhiteSpace(appPath) && Directory.Exists(appPath) && SamePath(appPath, dir))
        {
            var answer = DialogService.Confirm(
                "卸载并清理",
                $"将删除由 MikoMiko 安装的「{game.Name}」全部文件：\n{dir}\n\n此操作不可撤销，确定卸载并清理吗？",
                "卸载并清理", "取消", MikoIcon.Warning);
            if (!answer) return;
            try
            {
                if (_runningGames.Contains(_selectedKey))
                {
                    Toast("游戏仍在运行，请先退出游戏再卸载");
                    return;
                }
                var full = Path.GetFullPath(appPath).TrimEnd(Path.DirectorySeparatorChar);
                var root = Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar);
                if (string.IsNullOrWhiteSpace(root) || string.Equals(root, full, StringComparison.OrdinalIgnoreCase))
                {
                    Toast("安装目录异常，已停止删除");
                    return;
                }
                Directory.Delete(full, true);
                RemoveInstalledByApp(_selectedKey);
                MikoNestBridge.SetLocalGamePath(_selectedKey, string.Empty);
                _updateStates.Remove(_selectedKey);
                PushState();
                Toast($"「{game.Name}」已卸载，安装文件已清理");
            }
            catch (Exception ex)
            {
                Toast("卸载清理失败：" + ex.Message);
            }
            return;
        }

        var officialAnswer = DialogService.Confirm(
            "卸载游戏",
            $"将通过米哈游启动器卸载「{game.Name}」。\n这会关闭游戏并删除游戏文件，确定继续吗？",
            "继续卸载", "取消", MikoIcon.Warning);
        if (!officialAnswer) return;

        var launcher = FindLauncher(dir);
        if (launcher is null)
        {
            DialogService.ShowInfo("没有找到米哈游启动器，请打开米哈游启动器手动卸载。", "MikoMiko");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = launcher,
                Arguments = "--uninstall_game=" + UninstallBiz[_selectedKey],
                WorkingDirectory = Path.GetDirectoryName(launcher) ?? "",
                UseShellExecute = true,
            });
            Toast("已打开米哈游官方卸载流程");
        }
        catch (Exception ex)
        {
            Toast("打开卸载程序失败：" + ex.Message);
        }
    }

    private static string? FindLauncher(string dir)
    {
        try
        {
            var current = new DirectoryInfo(dir);
            for (var i = 0; i < 4 && current != null; i++, current = current.Parent)
            {
                var candidate = Path.Combine(current.FullName, "launcher.exe");
                if (File.Exists(candidate)) return candidate;
            }
        }
        catch
        {
            // 目录不可访问时走失败提示
        }
        return null;
    }

    private void InstallGame()
    {
        var key = _selectedKey;
        var game = MikoNestBridge.Games.FirstOrDefault(g => g.Key == key);
        if (game == null) return;
        if (_installJobs.ContainsKey(key))
        {
            ToggleInstallPause(key);
            return;
        }

        var dialog = new InstallGameDialog(key, game.Name)
        {
            Owner = Window.GetWindow(this),
        };
        if (dialog.ShowDialog() != true) return;
        if (string.IsNullOrWhiteSpace(dialog.TargetDirectory)) return;

        // 配置页已经关闭；实际安装转到启动页按钮的进度状态里继续执行。
        _ = RunInstallAsync(key, game.Name, dialog.TargetDirectory!, dialog.InstallLanguage);
    }

    /// <summary>0.1.80：游戏有新版本时，直接沿用增量安装流程更新现有目录。</summary>
    private void UpdateGame()
    {
        var key = _selectedKey;
        var game = MikoNestBridge.Games.FirstOrDefault(g => g.Key == key);
        if (game == null) return;
        if (_installJobs.ContainsKey(key))
        {
            ToggleInstallPause(key);
            return;
        }
        if (_runningGames.Contains(key))
        {
            Toast("游戏正在运行，请先退出游戏再更新");
            return;
        }

        var dir = MikoNestBridge.GetGameDir(key);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            Toast("尚未定位到游戏安装目录，请先点「定位游戏」");
            return;
        }
        if (!_updateStates.TryGetValue(key, out var state) || !state.HasUpdate)
        {
            Toast("当前已是最新版本");
            PushState();
            return;
        }

        _ = RunInstallAsync(key, game.Name, dir, "zh-cn", isUpdate: true);
    }

    private void OpenOfficialLauncher(string biz)
    {
        var launcher = FindLauncher(MikoNestBridge.GetGameDir(_selectedKey) ?? "");
        if (launcher is null)
        {
            var common = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "miHoYo", "miHoYo Launcher", "launcher.exe");
            if (File.Exists(common)) launcher = common;
        }
        if (launcher is null)
        {
            OpenUrl("https://mhyy.mihoyo.com/");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = launcher,
                WorkingDirectory = Path.GetDirectoryName(launcher) ?? "",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Toast("打开官方启动器失败：" + ex.Message);
        }
    }

    private static string Dx12PreferencePath =>
        Path.Combine(SettingsService.DataDirectory, "launch", "dx12.json");

    private bool IsDx12Enabled(string key) => _dx12Prefs.TryGetValue(key, out var value) && value;

    private void LoadDx12Preferences()
    {
        _dx12Prefs.Clear();
        try
        {
            var file = Dx12PreferencePath;
            if (!File.Exists(file)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    _dx12Prefs[property.Name] = property.Value.GetBoolean();
            }
        }
        catch
        {
            // 配置损坏时按 DX11 启动，不影响启动页。
        }
    }

    private void SaveDx12Preferences()
    {
        try
        {
            var file = Dx12PreferencePath;
            Directory.CreateDirectory(Path.GetDirectoryName(file) ?? SettingsService.DataDirectory);
            File.WriteAllText(file, JsonSerializer.Serialize(_dx12Prefs), new System.Text.UTF8Encoding(false));
        }
        catch
        {
            // 写盘失败时本次勾选仍生效，下次启动回退默认。
        }
    }

    private async Task RefreshUpdateStatesAsync()
    {
        try
        {
            _updateStates = await GameUpdateService.GetStatesAsync();
            // 对已有更新的游戏提前后台预取 chunk 清单并解析增量计划（含待下载/待安装总量），
            // 点击「更新游戏」时直接进入下载，不再等待清单请求与逐文件预检。
            foreach (var state in _updateStates)
            {
                if (state.Value.HasUpdate)
                {
                    // 上次未完成的更新任务：用状态文件里记录的上次目标目录预检，点击更新时直接续传。
                    var dir = MikoNestBridge.GetGameDir(state.Key)
                              ?? GameDownloadState.GetUnfinishedTask(state.Key)?.TargetDir;
                    _ = GameInstallService.PrefetchChunkBuildAsync(state.Key, "zh-cn", dir);
                }
            }
            if (_webReady) PushState();
        }
        catch
        {
            // 官方接口不可用时保持无预下载角标
        }
    }

    private async Task StartGameAsync()
    {
        var exe = MikoNestBridge.FindGameExe(_selectedKey);
        if (exe == null)
        {
            InstallGame();
            return;
        }
        if (_runningGames.Contains(_selectedKey)) return;

        var key = _selectedKey;
        _runningGames.Add(key);
        PushState();

        try
        {
            Process.Start(new ProcessStartInfo(exe)
            {
                Arguments = key == "zzz" && IsDx12Enabled(key) ? "-use-d3d12" : "",
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _runningGames.Remove(key);
            PushState();
            Toast("启动失败：" + ex.Message);
            return;
        }

        await Task.Delay(3000);
        if (Window.GetWindow(this) is { } owner) owner.WindowState = WindowState.Minimized;

        _ = TrackGameExitAsync(key, Path.GetFileNameWithoutExtension(exe));
    }

    private async Task TrackGameExitAsync(string key, string processName)
    {
        var appeared = false;
        var missingChecks = 0;

        for (var i = 0; i < 30 && !appeared; i++)
        {
            await Task.Delay(500);
            if (Process.GetProcessesByName(processName).Length > 0) appeared = true;
        }

        while (true)
        {
            await Task.Delay(2000);
            if (Process.GetProcessesByName(processName).Length > 0)
            {
                missingChecks = 0;
                continue;
            }
            missingChecks++;
            if (missingChecks < 3) continue;
            _runningGames.Remove(key);
            PushState();
            return;
        }
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // 打不开浏览器时不影响本页
        }
    }
}
