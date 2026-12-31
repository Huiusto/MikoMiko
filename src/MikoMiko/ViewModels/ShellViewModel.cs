using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MikoMiko.Localization;
using MikoMiko.Models;
using MikoMiko.Services;
using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using System.Windows.Threading;

namespace MikoMiko.ViewModels;

/// <summary>主窗口外壳：导航、页头、页面切换。</summary>
public sealed partial class ShellViewModel : ObservableObject
{
    private readonly ContentService _content;
    private readonly AppSettings _settings;
    private readonly SettingsService _settingsService;

    private readonly HomeViewModel _home;
    private readonly VideoViewModel _video;
    private readonly AnimeViewModel _anime;
    private readonly AnimeStreamService _animeStreams = new();
    private readonly BilibiliAnimeService _bilibiliAnime = new();
    private readonly AnimeFollowService _animeFollows;
    private readonly AnimeDanmakuService _animeDanmaku;
    private Views.LaunchView? _launchView;

    /// <summary>视频页 ViewModel（截图工具与外部调用用）。</summary>
    public VideoViewModel Video => _video;
    private readonly MomentViewModel _moment;
    private readonly MineViewModel _mine;
    private readonly SettingsViewModel _settingsVm;
    private readonly UploadViewModel _upload;

    private readonly Dictionary<string, object> _views = new();
    private readonly Stack<string> _history = new();
    private string _currentKey = string.Empty;
    private readonly DispatcherTimer _placeholderTimer;
    private static readonly string[] SearchPlaceholders =
    {
        "搜索你感兴趣的内容", "搜一搜", "MikoMiko", "崩坏学园2", "崩坏3", "未定事件簿", "原神",
        "崩坏：星穹铁道", "绝区零", "星布谷地", "崩坏：因缘精灵", "雨之城", "源初之结",
        "FlyMe2theMoon", "崩坏学园1", "林离", "鹿鸣", "陆离", "米游社", "人工桌面", "AnuNeko",
        "Whispers from the Star",
    };

    [ObservableProperty] private string _searchPlaceholder = "搜索你感兴趣的内容";

    public ShellViewModel(SettingsService settingsService, ContentService content)
    {
        _settingsService = settingsService;
        _settings = settingsService.Current;
        _content = content;
        // 正文中的链接统一交给软件内浏览器 / 阅读器处理，绝不打开系统浏览器
        Controls.LinkTextBlock.LinkRequested = OpenLink;

        _home = new HomeViewModel(content, OpenItem, user => OpenUserProfile(user.Uid));
        _video = new VideoViewModel(content, OpenUserProfile, _settings);
        _animeFollows = new AnimeFollowService();
        _animeDanmaku = new AnimeDanmakuService();
        _anime = new AnimeViewModel(new AnimeModuleService(), new AnimeCatalogService(), new AnimeStreamService(),
            _animeFollows, ShowAnimePlayer, _bilibiliAnime, new AnimeCustomRuleService());
        _moment = new MomentViewModel(content, OpenMoment, OpenUserProfile);
        _mine = new MineViewModel(content, _settings, OpenItem, OpenCollection, url => OpenWeb(url));
        _settingsVm = new SettingsViewModel(settingsService, content);
        _upload = new UploadViewModel(OpenUploadUrl);
        _upload.CloseRequested = CloseUpload;

        SearchPlaceholder = PickSearchPlaceholder();
        _placeholderTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _placeholderTimer.Tick += (_, _) => SearchPlaceholder = PickSearchPlaceholder();
        _placeholderTimer.Start();

        Navigation.Add(new NavItem("Home", "Nav.Home", "home"));
        Navigation.Add(new NavItem("Launch", "Nav.Launch", "launch"));
        Navigation.Add(new NavItem("Video", "Nav.Video", "video"));
        Navigation.Add(new NavItem("Moment", "Nav.Moment", "following"));
        Navigation.Add(new NavItem("Gacha", "Nav.Gacha", "gacha"));
        Navigation.Add(new NavItem("Daily", "Nav.Daily", "daily"));
        Navigation.Add(new NavItem("Mine", "Nav.Mine", "mine"));
        FooterNavigation.Add(new NavItem("Upload", "Nav.Upload", "upload"));
        FooterNavigation.Add(new NavItem("Settings", "Nav.Settings", "settings"));

        HomeTabs.Add(new TabOption("Recommend", "Home.Recommend"));
        HomeTabs.Add(new TabOption("Posts", "Home.Posts"));
        HomeTabs.Add(new TabOption("Web", "Home.Web"));
        HomeTabs.Add(new TabOption("Anime", "Home.Anime"));
        HomeTabs[0].IsSelected = true;

        Brand = Loc.Instance["Header.Brand"];
    }

    public ObservableCollection<NavItem> Navigation { get; } = new();
    public ObservableCollection<NavItem> FooterNavigation { get; } = new();
    public ObservableCollection<TabOption> HomeTabs { get; } = new();

    [ObservableProperty] private NavItem? _selectedNav;
    [ObservableProperty] private object? _currentView;
    [ObservableProperty] private bool _canGoBack;
    [ObservableProperty] private bool _isHome = true;
    /// <summary>1.1.20：当前是否在「启动」页面——左上角游戏图标条只在这个页面显示。</summary>
    [ObservableProperty] private bool _isLaunch;
    [ObservableProperty] private string _brand = string.Empty;
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private bool _showGlobalSearch = true;

    [ObservableProperty] private Views.AnimeView? _animePage;
    [ObservableProperty] private bool _isAnimePageOpen;

    /// <summary>软件内阅读器（帖子 / 视频帖都在这里打开，不跳页、不弹独立窗口）。</summary>
    [ObservableProperty] private Views.PostReaderView? _readerView;
    [ObservableProperty] private bool _isReaderOpen;
    [ObservableProperty] private Views.VideoView? _videoPage;

    /// <summary>软件内合集阅读器（合集页不跳网页）。</summary>
    [ObservableProperty] private Views.CollectionReaderView? _collectionReaderView;
    [ObservableProperty] private bool _isCollectionReaderOpen;

    /// <summary>其他用户的「我的」主页覆盖面（不新开窗口）。</summary>
    [ObservableProperty] private Views.UserProfileView? _profileView;
    [ObservableProperty] private bool _isProfileOpen;

    /// <summary>他人主页 → 某游戏账号详情覆盖层（只读他人公开战绩，独立 VM，缓存与本人隔离）。</summary>
    private GameRoleCenterViewModel? _otherRoleCenter;
    [ObservableProperty] private Views.GameRoleCenterView? _otherRoleCenterView;
    [ObservableProperty] private bool _isOtherRoleOpen;

    /// <summary>软件内网页视图（正文里的外部链接），不打开系统浏览器。</summary>
    [ObservableProperty] private Views.BrowserView? _browserView;
    [ObservableProperty] private bool _isBrowserOpen;

    /// <summary>1.0.60：每日任务「积分兑换」的右侧轻抽屉（点外部可关闭）。</summary>
    [ObservableProperty] private Views.RedeemDrawer? _redeemDrawer;
    [ObservableProperty] private bool _isRedeemDrawerOpen;

    /// <summary>启动页预约卡片的软件内预约页（官方启动器同款版式）。</summary>
    [ObservableProperty] private Views.ReservationView? _reservationView;
    [ObservableProperty] private bool _isReservationOpen;

    /// <summary>首页「网页」页签：内置浏览器默认打开米游社，并提供推荐网页入口。</summary>
    [ObservableProperty] private Views.WebHubView? _webHubPage;
    [ObservableProperty] private bool _isWebHubOpen;

    /// <summary>追番/影视的软件内视频播放器，只加载解析出的流地址。</summary>
    [ObservableProperty] private Views.AnimePlayerView? _animePlayerView;
    [ObservableProperty] private bool _isAnimePlayerOpen;

    /// <summary>站点网页播放兜底：直接打开播放页，交给站点自己的播放器。</summary>
    [ObservableProperty] private Views.AnimeSitePlayerView? _animeSitePlayerView;
    [ObservableProperty] private bool _isAnimeSitePlayerOpen;

    /// <summary>上传内容弹层（不新开窗口，先选板块再选发布类型）。</summary>
    [ObservableProperty] private Views.UploadView? _uploadView;
    [ObservableProperty] private bool _isUploadOpen;

    public SettingsViewModel SettingsViewModel => _settingsVm;
    public UploadViewModel Upload => _upload;
    public MineViewModel MineViewModel => _mine;
    public HomeViewModel Home => _home;
    public AnimeViewModel Anime => _anime;

    private string PickSearchPlaceholder()
    {
        // 非简体中文时不做中文随机占位轮播，避免英文/日文界面里跳出中文搜索词。
        if (Loc.Instance.Language != "zh-CN") return Loc.Instance["Header.Search"];
        var index = Random.Shared.Next(SearchPlaceholders.Length);
        if (SearchPlaceholders[index] == SearchPlaceholder)
            index = (index + 1) % SearchPlaceholders.Length;
        return SearchPlaceholders[index];
    }

    // ---------------------------------------------------------------- 导航

    [RelayCommand]
    private void NavigateTo(NavItem? item)
    {
        if (item is null) return;
        PauseAllPlayback();
        if (item.Key == "Upload")
        {
            OpenUpload();
            return;
        }
        Navigate(item.Key);
    }

    /// <summary>最小化 / 切页 / 打开弹层时，把所有正在播放的视频统一暂停。</summary>
    public void PauseAllPlayback()
    {
        VideoPage?.PausePlayback();
        AnimePlayerView?.PausePlayback();
        AnimeSitePlayerView?.PausePlayback();
    }

    [RelayCommand]
    private void GoBack()
    {
        if (_history.Count == 0) return;
        var previous = _history.Pop();
        Navigate(previous, pushHistory: false);
        CanGoBack = _history.Count > 0;
    }

    [RelayCommand]
    private async Task SelectTab(TabOption? tab)
    {
        if (tab is null) return;
        // 在推荐 / 帖子 / 网页之间切换时，任何已打开的帖子阅读器都先自动关闭。
        if (IsReaderOpen) CloseReader();
        CloseProfile();
        foreach (var option in HomeTabs) option.IsSelected = option == tab;

        if (tab.Key == "Web")
        {
            _home.DeactivatePosts();
            if (_currentKey != "Home")
            {
                Navigate("Home");
                return;
            }
            ShowWebHub();
            return;
        }

        if (tab.Key == "Anime")
        {
            _home.DeactivatePosts();
            CloseWebHub();
            if (_currentKey != "Home")
            {
                Navigate("Home");
                return;
            }
            ShowAnimePage();
            return;
        }

        CloseWebHub();
        CloseAnimePage();
        if (tab.Key == "Posts")
        {
            _home.IsPostsTab = true;
            if (_currentKey == "Home") await _home.ActivatePostsAsync();
            else Navigate("Home");
        }
        else
        {
            _home.DeactivatePosts();
            if (_currentKey == "Home") await _home.LoadAsync(false);
            else Navigate("Home");
        }
    }

    private void ShowWebHub()
    {
        CloseAnimePage();
        WebHubPage ??= new Views.WebHubView();
        // 1.1.40：切回「网页」页签时直接落在默认页 hoyoarc.miyoushe.com（前进 / 后退仍可用）
        WebHubPage.EnsureDefaultPage();
        // 1.1.40：进入「网页」板块默认展开一次「推荐网页」面板
        WebHubPage.OpenRecommendedOnce();
        IsWebHubOpen = true;
        ShowGlobalSearch = false;
    }

    private void CloseWebHub()
    {
        if (WebHubPage is not null) WebHubPage.PauseMedia();
        IsWebHubOpen = false;
        ShowGlobalSearch = true;
    }

    private void ShowAnimePage()
    {
        // 追剧页是覆盖层。先摘掉底下的页面，避免启动页 / 网页页的 WebView2
        // 这类原生子窗口盖在 WPF 覆盖层上面，造成页面被透明化。
        CurrentView = null;
        // 0.1.91：首页「追番/影视」改为可选下载/卸载的独立模块页。
        // 未下载 → 显示下载页；已下载 → 显示模块内容页（AnimeViewModel 统一驱动）。
        AnimePage ??= new Views.AnimeView(_anime);
        IsAnimePageOpen = true;
        ShowGlobalSearch = false;
        // 进入页签时重新读一次模块状态（持久化在 modules\anime\manifest.json），已装则拉取片库。
        _ = EnsureAnimeInitializedAsync();
    }

    private void CloseAnimePage()
    {
        // 离开追番页时连带关闭播放器与 Flutter 宿主，停止 WebView2 中的请求。
        CloseAnimePlayer();
        CloseAnimeSitePlayer();
        AnimePage?.Shutdown();
        AnimePage = null;
        IsAnimePageOpen = false;
        ShowGlobalSearch = true;
        // 追剧页作为首页页签时，关闭覆盖层后把首页内容恢复出来。
        if (IsHome && _views.TryGetValue("Home", out var homeView)) CurrentView = homeView;
    }

    /// <summary>Flutter 模块点击选集后尝试提取直连流；失败时直接提示，不跳网页。</summary>
    private async void OpenAnimeFromRule(AnimeItem item, bool anime4K)
    {
        if (item is null) return;
        var pageUrl = string.IsNullOrWhiteSpace(item.PlayUrl) ? item.Url : item.PlayUrl;
        if (string.IsNullOrWhiteSpace(pageUrl)) return;

        AnimePage?.ShowToast($"正在打开《{item.Title}》…");
        AnimePlayback? playback = null;
        using var timeoutSource = new CancellationTokenSource();
        try
        {
            var resolve = _animeStreams.ResolveAsync(item, timeoutSource.Token);
            var first = await Task.WhenAny(resolve, Task.Delay(TimeSpan.FromSeconds(6)));
            if (first == resolve)
            {
                playback = await resolve;
            }
            else
            {
                timeoutSource.Cancel();
            }
        }
        catch
        {
            playback = null;
        }

        if (playback is not null && !string.IsNullOrWhiteSpace(playback.StreamUrl))
        {
            ShowAnimePlayer(playback, anime4K);
            return;
        }

        AnimePage?.ShowToast($"播放失败：《{item.Title}》暂时无法获取视频流");
    }

    /// <summary>哔哩哔哩番剧/视频：解析官方直连流后在软件内播放，选集、弹幕与评论一并载入。</summary>
    private async void OpenBilibiliInApp(string url, string title)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        AnimePage?.ShowToast($"正在缓冲《{title}》…");
        AnimePlayback? playback = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(14));
            playback = await _bilibiliAnime.ResolveAsync(url, title, timeout.Token);
        }
        catch
        {
            playback = null;
        }

        if (playback is null || string.IsNullOrWhiteSpace(playback.StreamUrl))
        {
            // 版权/地区限制或直连流不可用时直接提示失败，不再打开网页播放器。
            AnimePage?.ShowToast($"播放失败：《{title}》暂时无法获取视频流");
            return;
        }
        ShowAnimePlayer(playback);
        AnimePage?.ShowToast($"已在软件内缓冲《{playback.Title}》");
    }

    /// <summary>追番目录里的指定作品：在软件内解析直连流并交给内置播放器；失败只提示，不打开任何外部网页。</summary>
    private async void OpenAnimeCatalogInApp(string url, string title)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (url.Contains("bilibili.com", StringComparison.OrdinalIgnoreCase))
        {
            OpenBilibiliInApp(url, title);
            return;
        }
        AnimePage?.ShowToast($"正在缓冲《{title}》…");
        AnimePlayback? playback = null;
        try
        {
            var item = new AnimeItem
            {
                Title = title,
                Url = url,
                PlayUrl = url,
                Source = "樱花动漫",
                Note = "推荐",
            };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(14));
            playback = await _animeStreams.ResolveAsync(item, timeout.Token);
        }
        catch
        {
            playback = null;
        }

        if (playback is not null && !string.IsNullOrWhiteSpace(playback.StreamUrl))
        {
            ShowAnimePlayer(playback);
            AnimePage?.ShowToast($"已在软件内缓冲《{playback.Title}》");
            return;
        }

        AnimePage?.ShowToast($"播放失败：《{title}》暂时无法获取视频流，请换一个来源或线路");
    }

    public void Navigate(string key, bool pushHistory = true)
    {
        PauseAllPlayback();

        // 追剧 / 影视已回到首页页签，位于「网页」右侧；旧入口"Anime"统一映射到首页该页签。
        if (key == "Anime")
        {
            foreach (var option in HomeTabs) option.IsSelected = option.Key == "Anime";
            if (_currentKey == "Home")
            {
                CloseProfile();
                CloseWebHub();
                ShowAnimePage();
                _settings.LastPage = "Home";
                return;
            }
            Navigate("Home", pushHistory);
            return;
        }

        if (_currentKey == key)
        {
            CloseProfile();
            if (key == "Home")
            {
                if (IsReaderOpen) CloseReader();
                var tab = HomeTabs.FirstOrDefault(t => t.IsSelected)?.Key;
                if (tab == "Web")
                {
                    ShowWebHub();
                }
                else if (tab == "Anime")
                {
                    CloseWebHub();
                    ShowAnimePage();
                }
                else
                {
                    CloseWebHub();
                    CloseAnimePage();
                    if (_home.IsPostsTab) _ = _home.ActivatePostsAsync();
                    else _ = _home.LoadAsync(_home.IsLatest);
                }
            }
            if (key == "Video") _ = _video.RefreshAsync();
            return;
        }

        // 首页打开帖子后切到视频 / 动态等页面时，自动关闭阅读器与浏览器
        if (IsReaderOpen) CloseReader();
        if (IsBrowserOpen) CloseBrowser();
        // 1.0.60：离开当前页面时收起积分兑换抽屉（不必等滑出动画）
        if (IsRedeemDrawerOpen) CloseRedeemDrawer();
        if (IsReservationOpen) CloseReservation();
        if (IsWebHubOpen) CloseWebHub();
        if (IsUploadOpen) CloseUpload();
        CloseProfile();
        if (key != "Home") CloseAnimePage();

        // 离开视频页时暂停播放与特效，避免在别的页面继续出声
        if (_currentKey == "Video") VideoPage?.PausePlayback();

        if (!string.IsNullOrEmpty(_currentKey) && pushHistory)
        {
            _history.Push(_currentKey);
            CanGoBack = true;
        }

        // 1.2.00：离开页面时把该页面恢复成默认样子，再次进入不会停在上次的子页面
        if (_currentKey == "Mine") _mine.ResetToDefault();
        if (_currentKey == "Video") _video.ResetToDefault();

        _currentKey = key;
        IsHome = key == "Home";
        IsLaunch = key == "Launch";

        foreach (var item in Navigation.Concat(FooterNavigation))
        {
            item.IsSelected = item.Key == key;
        }
        SelectedNav = Navigation.Concat(FooterNavigation).FirstOrDefault(i => i.IsSelected);

        if (!_views.TryGetValue(key, out var view))
        {
            view = CreateView(key);
            _views[key] = view;
        }

        CurrentView = view;
        if (key == "Launch") _launchView?.SetWebHidden(IsBrowserOpen || IsReservationOpen);
        if (view is Views.VideoView videoView) VideoPage = videoView;

        if (key == "Home")
        {
            var tab = HomeTabs.FirstOrDefault(t => t.IsSelected)?.Key;
            if (tab == "Web")
            {
                ShowWebHub();
            }
            else if (tab == "Anime")
            {
                CloseWebHub();
                ShowAnimePage();
            }
            else
            {
                CloseWebHub();
                CloseAnimePage();
            }
        }

        _settings.LastPage = key;
        _ = EnsureLoadedAsync(key);
    }

    /// <summary>1.0.60：每日任务页的「积分兑换」改为右侧滑出的抽屉，不再整页替换内容区。</summary>
    private Views.DailyTaskView CreateDailyView()
    {
        var view = new Views.DailyTaskView();
        view.OpenUrlRequested += url => OpenRedeemDrawer(url);
        return view;
    }

    /// <summary>1.0.60：打开积分兑换抽屉（首次创建后复用，保留页面状态与滚动位置）。</summary>
    public void OpenRedeemDrawer(string? url = null)
    {
        url ??= Views.DailyTaskView.RedeemUrl;
        if (IsBrowserOpen) CloseBrowser();
        if (RedeemDrawer is null)
        {
            var drawer = new Views.RedeemDrawer(url);
            drawer.CloseRequested = CloseRedeemDrawer;
            drawer.Hidden = () => IsRedeemDrawerOpen = false;
            RedeemDrawer = drawer;
        }

        IsRedeemDrawerOpen = true;
        RedeemDrawer.Show();
    }

    /// <summary>1.0.60：收起抽屉（自带滑出动画，动画结束后才把 IsRedeemDrawerOpen 置回 false）。</summary>
    [RelayCommand]
    public void CloseRedeemDrawer()
    {
        if (!IsRedeemDrawerOpen) return;
        if (RedeemDrawer is null)
        {
            IsRedeemDrawerOpen = false;
            return;
        }

        RedeemDrawer.Hide();
    }

    private Views.LaunchView CreateLaunchView()
    {
        var view = new Views.LaunchView();
        _launchView = view;
        view.OpenUrlRequested += url => OpenWeb(url);
        view.ReservationRequested += (key, fallbackUrl) => OpenReservation(key, fallbackUrl);
        // 1.0.80：启动页「相关内容」用软件内阅读器打开
        view.FeedOpenRequested += url => OpenLaunchFeed(url);
        // 1.1.20：网页里切换游戏 / 重新定位到安装路径后，同步左上角图标条
        view.GameSelectionChanged += RefreshHeaderGames;
        view.Loaded += (_, _) => RefreshHeaderGames();
        RefreshHeaderGames();
        return view;
    }

    // ---------- 1.1.20：左上角游戏图标条 ----------

    /// <summary>图标条的一项：已定位到安装路径的游戏，当前页面对应的会略大并带蓝色短横线。</summary>
    public sealed partial class HeaderGameIcon : ObservableObject
    {
        public string Key { get; init; } = string.Empty;

        public string Name { get; init; } = string.Empty;

        public System.Windows.Media.ImageSource? Icon { get; init; }

        [ObservableProperty]
        private bool isSelected;

        /// <summary>1.1.20：所有图标统一大小，选中态只靠淡蓝描边 + 蓝色短横表示；拖拽时才放大。</summary>
        public double IconSize => 34;

        partial void OnIsSelectedChanged(bool value) => OnPropertyChanged(nameof(IconSize));
    }

    public ObservableCollection<HeaderGameIcon> HeaderGames { get; } = new();

    public bool HasHeaderGames => HeaderGames.Count > 0;

    /// <summary>按启动页里保存的顺序刷新图标条（只放已定位的游戏）。</summary>
    public void RefreshHeaderGames()
    {
        var entries = _launchView?.GetLocatedGames();
        var selected = _launchView?.SelectedGameKey;

        // 原地同步，避免拖动排序时整条重建导致抖动。
        if (entries is null || entries.Count == 0)
        {
            if (HeaderGames.Count > 0)
            {
                HeaderGames.Clear();
                OnPropertyChanged(nameof(HasHeaderGames));
            }
            return;
        }

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var existing = HeaderGames.FirstOrDefault(icon => icon.Key == entry.Key);
            if (existing is null)
            {
                HeaderGames.Insert(Math.Min(i, HeaderGames.Count), new HeaderGameIcon
                {
                    Key = entry.Key,
                    Name = entry.Name,
                    Icon = entry.Icon,
                    IsSelected = entry.Key == selected,
                });
            }
            else
            {
                var current = HeaderGames.IndexOf(existing);
                if (current != i) HeaderGames.Move(current, Math.Min(i, HeaderGames.Count - 1));
                existing.IsSelected = entry.Key == selected;
            }
        }

        while (HeaderGames.Count > entries.Count) HeaderGames.RemoveAt(HeaderGames.Count - 1);
        OnPropertyChanged(nameof(HasHeaderGames));
    }

    /// <summary>点左上角游戏图标：切到该游戏的启动页面。</summary>
    public void SelectHeaderGame(HeaderGameIcon icon)
    {
        if (icon is null) return;
        Navigate("Launch");
        _launchView?.SelectGame(icon.Key);
        foreach (var item in HeaderGames) item.IsSelected = item.Key == icon.Key;
    }

    /// <summary>图标条拖动结束后保存新的左右顺序（重启后保持）。</summary>
    public void SaveHeaderGameOrder()
        => _launchView?.ApplyGameOrder(HeaderGames.Select(icon => icon.Key).ToList());


    /// <summary>1.0.80：启动页「相关内容」当前选中的循环链（活动 → 公告 → 资讯）。</summary>
    private List<GameContentService.Post> _launchFeedChain = new();

    /// <summary>1.0.80：点启动页「相关内容」→ 在软件内用帖子阅读器样式打开，并接上循环「下一条」。</summary>
    public void OpenLaunchFeed(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        _launchFeedChain = BuildLaunchFeedChain(_launchView?.CurrentFeedPosts ?? Array.Empty<GameContentService.Post>());
        if (_launchFeedChain.Count == 0)
        {
            OpenWeb(url);
            return;
        }

        var index = _launchFeedChain.FindIndex(p => string.Equals(p.Url, url, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            // 不在当前游戏的相关内容里（例如外部传进来的官方链接）：单独用阅读器打开，没有「下一条」。
            _launchFeedChain = new List<GameContentService.Post> { new("info", string.Empty, string.Empty, url, string.Empty) };
            index = 0;
        }
        ShowLaunchFeed(index);
    }

    /// <summary>活动 → 公告 → 资讯 依次排开，同一条不再重复。</summary>
    private static List<GameContentService.Post> BuildLaunchFeedChain(IEnumerable<GameContentService.Post> posts)
    {
        var list = new List<GameContentService.Post>();
        foreach (var kind in new[] { "activity", "announce", "info" })
        {
            foreach (var post in posts.Where(p => string.Equals(p.Kind, kind, StringComparison.OrdinalIgnoreCase)))
            {
                if (string.IsNullOrWhiteSpace(post.Url)) continue;
                if (list.Any(x => string.Equals(x.Url, post.Url, StringComparison.OrdinalIgnoreCase))) continue;
                list.Add(post);
            }
        }
        return list;
    }

    private static string LaunchFeedKindLabel(string kind) => kind switch
    {
        "activity" => "活动",
        "announce" => "公告",
        _ => "资讯",
    };

    private void ShowLaunchFeed(int index)
    {
        var chain = _launchFeedChain;
        if (chain.Count == 0) return;
        index = ((index % chain.Count) + chain.Count) % chain.Count;

        var post = chain[index];
        var next = chain[(index + 1) % chain.Count];
        var postId = GameContentService.PostIdFromUrl(post.Url);

        VideoPage?.PausePlayback();
        WebHubPage?.PauseMedia();
        CloseReader();
        CloseBrowser();
        CloseProfile();
        // 启动页是 WebView2 子窗口，会盖住 WPF 覆盖层，打开阅读器前先隐藏。
        _launchView?.SetWebHidden(true);

        var item = new Models.FeedItem
        {
            PostId = postId > 0 ? postId.ToString() : "launch-feed-" + index,
            Id = postId > 0 ? postId.ToString() : "launch-feed-" + index,
            Title = post.Title,
            Cover = post.Cover,
            TimeText = post.Date,
            WebUrl = post.Url,
        };

        var reader = new PostReaderViewModel(_content, _settings, item)
        {
            NextFeedRequested = () => ShowLaunchFeed(index + 1),
            HasNextFeed = chain.Count > 1,
            NextFeedHint = $"下一条：{next.Title}（{LaunchFeedKindLabel(next.Kind)}）",
        };
        reader.CloseRequested = CloseReader;
        reader.OpenAuthorProfile = OpenUserProfile;
        // 米游社帖子走官方帖子详情接口；其它官方网页先抽正文，抽不到再降级软件内网页视图。
        if (postId <= 0) reader.EnableWebArticleMode();
        reader.FallbackToWebView = fallback =>
        {
            CloseReader();
            OpenWeb(fallback);
        };

        ReaderView = new Views.PostReaderView(reader);
        IsReaderOpen = true;
        CurrentReader = reader;
        _ = reader.LoadAsync();
    }

    private object CreateView(string key) => key switch
    {
        "Launch" => CreateLaunchView(),
        "Video" => new Views.VideoView(_video, _settings),
        "Moment" => new Views.MomentView(_moment),
        "Gacha" => new Views.GachaView(),
        "Daily" => CreateDailyView(),
        "Mine" => new Views.MineView(_mine),
        "Settings" => new Views.SettingsView(_settingsVm),
        _ => new Views.HomeView(_home),
    };

    private async Task EnsureLoadedAsync(string key)
    {
        switch (key)
        {
            case "Home":
                if (IsAnimePageOpen) { /* Flutter 模块自行加载内置规则 */ }
                else if (IsWebHubOpen) { /* 网页页签由 WebView2 自行加载 */ }
                else if (_home.IsPostsTab) await _home.ActivatePostsAsync();
                else if (_home.Items.Count == 0) await LoadHomeInitialAsync();
                else
                {
                    _ = _home.AutoRefreshOnceAsync();
                }
                break;
            case "Video":
                if (_video.Videos.Count == 0) await _video.LoadAsync();
                break;
            case "Moment":
                if (_moment.Moments.Count == 0) await _moment.LoadAsync();
                break;
            case "Mine":
                await _mine.LoadAsync();
                break;
            case "Settings":
                _settingsVm.SyncSelections();
                _settingsVm.RefreshAccount();
                _settingsVm.RefreshCacheSize();
                break;
        }
    }

    public async Task InitializeAsync()
    {
        var start = "Home";
        if (_settings.StartOnAnime)
        {
            // 1.0.50：启动时直接进入首页的「追番/影视」板块（首页页签默认选中「追剧/影视」）。
            foreach (var option in HomeTabs) option.IsSelected = option.Key == "Anime";
            start = "Home";
        }
        else if (_settings.StartOnLaunch) start = "Launch";
        else if (_settings.StartOnVideo) start = "Video";
        else if (_settings.StartOnHome) start = "Home";
        else if (_settings.RememberLastPage) start = _settings.LastPage;
        if (Navigation.Concat(FooterNavigation).All(i => i.Key != start)) start = "Home";
        // Navigate 内部已经触发一次 EnsureLoadedAsync(key)，这里等同一个加载任务并再兜底一次，
        // 避免首页的推荐流在冷启动时被并发拉两遍。
        Navigate(start, pushHistory: false);
        await EnsureLoadedAsync(start);
        _ = WarmUpStartupContentAsync();
    }

    private Task? _animeInitTask;
    private Task? _homeInitTask;

    /// <summary>首页首批推荐流加载去重：Navigate 与 InitializeAsync 同时触发时共用同一个任务。</summary>
    private Task LoadHomeInitialAsync()
    {
        if (_homeInitTask is { IsCompleted: false }) return _homeInitTask;
        _homeInitTask = LoadHomeInitialCoreAsync();
        return _homeInitTask;
    }

    private async Task LoadHomeInitialCoreAsync()
    {
        await _home.LoadAsync(_home.IsLatest);
        _home.MarkAutoRefreshed();
    }

    /// <summary>追番/影视初始化去重：启动预热与点击页签共用同一个任务，避免并发重复拉片库。</summary>
    private Task EnsureAnimeInitializedAsync()
    {
        if (_animeInitTask is { IsCompleted: false }) return _animeInitTask;
        _animeInitTask = _anime.InitializeAsync();
        return _animeInitTask;
    }

    /// <summary>
    /// 0.1.96：软件启动后后台自动加载一次内容，无需用户先点刷新/切换页签——
    /// 首页帖子流拉取第一批；追番/影视模块已安装时自动拉取「猜你喜欢」（未安装时保持原下载引导）。
    /// 任一处失败只留下可重试的状态文案/刷新按钮，不阻塞启动也不弹窗。
    /// </summary>
    private async Task WarmUpStartupContentAsync()
    {
        try
        {
            if (!IsAnimePageOpen && !IsWebHubOpen && !_home.IsPostsTab && !_home.IsSearchMode && _home.Items.Count == 0)
            {
                await LoadHomeInitialAsync();
            }
        }
        catch
        {
            // 首页预热失败：HomeView 会展示「内容加载失败，请稍后重试」与刷新按钮，不打断启动。
        }

        try
        {
            await EnsureAnimeInitializedAsync();
        }
        catch
        {
            // 追番/影视预热失败：AnimeViewModel 自带兜底片单/重试文案，不打断启动。
        }
    }

    // ---------------------------------------------------------------- 交互

    partial void OnSearchTextChanged(string value)
    {
        switch (_currentKey)
        {
            case "Home":
                if (string.IsNullOrWhiteSpace(value)) _home.ExitSearch();
                break;
            case "Video":
                _video.ApplySearch(value);
                break;
            case "Moment":
                _moment.ApplySearch(value);
                break;
        }
    }

    /// <summary>回车触发米游社全站搜索（首页）。</summary>
    [RelayCommand]
    public async Task SearchAsync()
    {
        var keyword = SearchText?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(keyword)) return;
        if (_currentKey != "Home") Navigate("Home");
        await _home.SearchAsync(keyword);
    }

    /// <summary>清空搜索框并回到首页随机流。</summary>
    [RelayCommand]
    public void ClearSearch()
    {
        SearchText = string.Empty;
        _home.ExitSearch();
    }

    private void OpenItem(FeedItem item)
    {
        // 从视频页点开帖子时先暂停视频
        VideoPage?.PausePlayback();
        WebHubPage?.PauseMedia();
        CloseReader();
        CloseBrowser();
        CloseProfile();

        var reader = new PostReaderViewModel(_content, _settings, item);
        reader.CloseRequested = CloseReader;
        reader.OpenAuthorProfile = OpenUserProfile;
        ReaderView = new Views.PostReaderView(reader);
        IsReaderOpen = true;
        CurrentReader = reader;
        _ = reader.LoadAsync();
    }

    /// <summary>1.0.80：当前打开的帖子 / 网页阅读器（取证与「下一条」用）。</summary>
    public PostReaderViewModel? CurrentReader { get; private set; }

    /// <summary>1.0.80：启动页当前游戏「相关内容」原始条目（活动 / 公告 / 资讯）。</summary>
    public IReadOnlyList<GameContentService.Post> LaunchFeedPosts =>
        _launchView?.CurrentFeedPosts ?? Array.Empty<GameContentService.Post>();

    /// <summary>打开其他用户主页（软件内覆盖层，不新开窗口）。</summary>
    public void OpenUserProfile(string uid)
    {
        if (string.IsNullOrWhiteSpace(uid)) return;
        VideoPage?.PausePlayback();
        CloseOtherRoleCenter();
        CloseProfile();
        var vm = new UserProfileViewModel(_content, uid, OpenItem, OpenCollection);
        vm.CloseRequested = CloseProfile;
        vm.OpenGameRequested = game => OpenOtherRoleCenter(uid, game);
        ProfileView = new Views.UserProfileView(vm);
        IsProfileOpen = true;
        _ = vm.LoadAsync();
    }

    /// <summary>从他人主页打开该用户的游戏账号详情（只读他人公开战绩）。</summary>
    public void OpenOtherRoleCenter(string otherUid, GameAccount game)
    {
        if (game is null || string.IsNullOrWhiteSpace(otherUid)) return;
        if (_otherRoleCenter is null)
        {
            _otherRoleCenter = new GameRoleCenterViewModel(_settings);
            _otherRoleCenter.CloseRequested = CloseOtherRoleCenter;
            OtherRoleCenterView = new Views.GameRoleCenterView { DataContext = _otherRoleCenter };
        }
        IsOtherRoleOpen = true;
        _ = _otherRoleCenter.OpenOtherAsync(otherUid, game, game.SourceCard, _settings.Cookie);
    }

    /// <summary>收起他人游戏账号详情覆盖层，回到用户主页。</summary>
    [RelayCommand]
    public void CloseOtherRoleCenter()
    {
        IsOtherRoleOpen = false;
    }

    /// <summary>
    /// 截图 / 取证辅助：先打开他人主页，等战绩卡片拉到后，按 gameKey 选一张卡打开他人游戏账号详情；
    /// view=detail 时再点第一位角色进角色详情。全程走他人只读链路，不读本人缓存。
    /// </summary>
    public async Task DebugOpenOtherAsync(string otherUid, string gameKey, string view)
    {
        OpenUserProfile(otherUid);
        await Task.Delay(4000);
        var pm = ProfileView?.DataContext as ViewModels.UserProfileViewModel;
        var game = pm?.Games.FirstOrDefault(g => Services.RoleAccountService.GameKeyOf(g.SourceCard) == gameKey)
                   ?? pm?.Games.FirstOrDefault();
        if (game is null)
        {
            System.Diagnostics.Debug.WriteLine($"[shot] other profile uid={otherUid} 没有可打开的游戏卡");
            return;
        }
        OpenOtherRoleCenter(otherUid, game);
        await Task.Delay(4000);
        if (string.Equals(view, "detail", StringComparison.OrdinalIgnoreCase)
            && _otherRoleCenter is not null && _otherRoleCenter.Characters.Count > 0)
        {
            await _otherRoleCenter.DebugOpenCharacterAsync(_otherRoleCenter.Characters[0]);
        }
    }

    private void OpenMoment(MomentItem moment)
    {
        if (string.IsNullOrWhiteSpace(moment.PostId)) return;
        OpenItem(new FeedItem
        {
            PostId = moment.PostId,
            Id = moment.PostId,
            Title = !string.IsNullOrWhiteSpace(moment.Title)
                ? moment.Title
                : (moment.Text.Length > 60 ? moment.Text[..60] : moment.Text),
            Summary = moment.Text,
            Cover = moment.Images.FirstOrDefault() ?? moment.VideoCover,
            Author = moment.Author,
            AuthorAvatar = moment.Avatar,
            TimeText = moment.TimeText,
            LikeText = moment.LikeText,
            ReplyText = moment.ReplyText,
            IsVideo = moment.IsVideo,
            VideoUrl = string.Empty,
            DurationText = moment.DurationText,
            Images = moment.Images.ToList(),
        });
    }

    /// <summary>从「我的合集」进入软件内合集阅读器，点击作品继续用帖子阅读器打开。</summary>
    public void OpenCollection(UserCollectionItem collection)
    {
        if (collection is null || string.IsNullOrWhiteSpace(collection.Id)) return;
        VideoPage?.PausePlayback();
        WebHubPage?.PauseMedia();
        CloseCollectionReader();
        CloseReader();
        CloseBrowser();
        CloseProfile();
        var view = new Views.CollectionReaderView(collection, OpenItem, CloseCollectionReader);
        CollectionReaderView = view;
        IsCollectionReaderOpen = true;
        _ = view.LoadAsync();
    }

    public void CloseCollectionReader()
    {
        if (CollectionReaderView is null) return;
        CollectionReaderView = null;
        IsCollectionReaderOpen = false;
    }

    /// <summary>正文链接统一入口：米游社帖子在阅读器内打开，其他网页用软件内浏览器。</summary>
    public void OpenLink(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (IsReservationOpen) CloseReservation();
        var match = Regex.Match(url, @"(?:article|post)/(\d+)", RegexOptions.IgnoreCase);
        if (url.Contains("miyoushe.com", StringComparison.OrdinalIgnoreCase) && match.Success)
        {
            OpenItem(new FeedItem
            {
                PostId = match.Groups[1].Value,
                Id = match.Groups[1].Value,
                Title = "米游社帖子",
                WebUrl = url,
            });
            return;
        }

        CloseBrowser();
        WebHubPage?.PauseMedia();
        _launchView?.SetWebHidden(true);
        BrowserView = new Views.BrowserView(url, CloseBrowser);
        IsBrowserOpen = true;
    }

    /// <summary>1.0.50：mobileLayout=true 时以手机视口宽度居中渲染（如米游社积分兑换页）。</summary>
    public void OpenWeb(string? url, bool mobileLayout = false)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            url = "https://" + url.TrimStart('/');
        if (IsReservationOpen) CloseReservation();
        CloseBrowser();
        WebHubPage?.PauseMedia();
        _launchView?.SetWebHidden(true);
        BrowserView = new Views.BrowserView(url, CloseBrowser, mobileLayout: mobileLayout);
        IsBrowserOpen = true;
    }

    [RelayCommand]
    public void CloseBrowser()
    {
        if (BrowserView is null) return;
        BrowserView = null;
        IsBrowserOpen = false;
        if (!IsReservationOpen && _currentKey == "Launch") _launchView?.SetWebHidden(false);
    }

    /// <summary>
    /// 启动页预约卡片：星布谷地 / 因缘精灵使用官方启动器同款预约内容页；
    /// 其他游戏没有对应接口时直接在内置浏览器打开官网预约页。
    /// </summary>
    public void OpenReservation(string? gameKey, string? fallbackUrl)
    {
        if (string.IsNullOrWhiteSpace(gameKey) || !GameReservationService.Supports(gameKey))
        {
            if (!string.IsNullOrWhiteSpace(fallbackUrl)) OpenLink(fallbackUrl);
            return;
        }
        CloseBrowser();
        _launchView?.SetWebHidden(true);
        ReservationView = new Views.ReservationView(gameKey, CloseReservation, url => OpenLink(url));
        IsReservationOpen = true;
    }

    [RelayCommand]
    public void CloseReservation()
    {
        if (ReservationView is null) return;
        var view = ReservationView;
        ReservationView = null;
        IsReservationOpen = false;
        view.CloseAndDispose();
        if (!IsBrowserOpen && _currentKey == "Launch") _launchView?.SetWebHidden(false);
    }

    /// <summary>追番/影视在软件内播放：先提取真实视频流，再交给内置播放器，不展示第三方网页。</summary>
    private void ShowAnimePlayer(AnimePlayback playback) => ShowAnimePlayer(playback, false);

    /// <summary>开发期截图入口：用公开测试流检查 Anime4K 播放链路。</summary>
    public void OpenAnime4KDemo()
    {
        try
        {
            System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "miko-flutter.log"),
                $"{DateTime.Now:HH:mm:ss.fff} OpenAnime4KDemo{Environment.NewLine}");
        }
        catch { }
        ShowAnimePlayer(new AnimePlayback
        {
            Title = "Anime4K 实时超分测试",
            Episode = "第 1 集",
            Source = "Miko 测试流",
            StreamUrl = "https://test-streams.mux.dev/x36xhzz/x36xhzz.m3u8",
            Referer = "https://test-streams.mux.dev/",
            Description = "用于验证 WebGL2 自适应边缘超分、播放控制与弹幕层是否正常工作。",
        }, true);
    }

    /// <summary>开发期截图入口：用离线示例数据打开追番播放器，检查播放页排版、收藏/下载按钮、查询网站滑块与展开态。</summary>
    public void OpenAnimePlayerForCapture(string state = "")
    {
        static List<AnimeEpisode> Episodes(int count)
            => Enumerable.Range(1, count)
                .Select(n => new AnimeEpisode { Name = $"第{n}集", Order = n, PageUrl = $"https://example.invalid/play/1-{n}" })
                .ToList();

        var sourceA = new AnimeSource { Name = "量子线路", Episodes = Episodes(12) };
        var sourceB = new AnimeSource { Name = "无尽线路", Episodes = Episodes(12) };
        var sourceC = new AnimeSource { Name = "最大线路", Episodes = Episodes(12) };
        var sources = new List<AnimeSource> { sourceA, sourceB, sourceC };

        var providerNames = new[]
        {
            "魔都", "360", "百度", "光速", "豪华", "红牛", "虎牙", "金鹰",
            "量子", "牛牛", "闪电", "无尽", "最大", "樱花TV", "电影先生", "漫漫看"
        };
        var hit = new HashSet<string> { "魔都", "百度", "光速", "红牛", "量子", "无尽", "樱花TV", "漫漫看" };
        var providers = providerNames
            .Select(n => new AnimeProvider { Name = n, Kind = "动漫", HasResource = hit.Contains(n) })
            .ToList();

        var title = "示例作品：星海旅程";
        var description = "这里是一段用于检查播放页排版的示例简介：作品讲述一群少年跨越星海、寻找失落家园的旅程。沿途他们会遇到不同的伙伴与考验，也在一次次选择中慢慢明白「守护」两个字的分量。";
        var meta = "2026 · 国产动漫 · 更新至第 12 集 · 9.6 分";
        var playback = new AnimePlayback
        {
            Title = title,
            Episode = "第1集",
            Source = sourceA.Name,
            StreamUrl = "https://test-streams.mux.dev/x36xhzz/x36xhzz.m3u8",
            Referer = "https://test-streams.mux.dev/",
            Description = description,
            Meta = meta,
            Details = new AnimeDetails { Title = title, Description = description, Meta = meta, Sources = sources },
            SelectedSource = sourceA,
            SelectedEpisode = sourceA.Episodes[0],
            CatalogItem = new AnimeItem { Title = title, Url = "https://example.invalid/anime/0199", Source = sourceA.Name },
            // 0.1.99 弹幕取证：模拟一条带弹幕的源（真实播放时由 B 站官方弹幕 / AnimeWebDanmakuService 填充）
            Danmaku = new List<(long TimeMs, string Text)>
            {
                (600, "来了来了！"),
                (900, "画面好舒服"),
                (1300, "前排围观"),
                (1800, "这个 OP 百听不厌"),
                (2400, "弹幕护体"),
                (3000, "星海出发！"),
                (3600, "这一帧作画很稳啊"),
                (4200, "配乐绝了"),
                (4800, "弹幕氛围感拉满"),
                (5400, "每周准时来报到"),
                (6000, "这个转场很丝滑"),
                (6600, "弹幕开关在右下角哦"),
                (7200, "细节满满"),
                (7800, "打卡第 1 集"),
                (8400, "追番的快乐回来了"),
                (9000, "这帧可以当壁纸"),
                (9600, "继续继续"),
                (10400, "星海旅程冲鸭"),
                (11200, "二刷路过"),
                (12400, "片头曲好上头"),
                (13800, "弹幕有点少，多来点"),
                (15400, "高能预警"),
                (17600, "名场面来了"),
                (20500, "主角这波稳了"),
                (24000, "期待下一集"),
                (28000, "星海旅程冲鸭！"),
            },
            Comments = new List<BilibiliComment>
            {
                new() { Nickname = "星河旅人", Message = "这一集的节奏和作画都很稳，配乐也很好听。", TimeText = "2 小时前", LikeCount = 128 },
                new() { Nickname = "小鱼干", Message = "等更新等得好辛苦，终于来了！", TimeText = "5 小时前", LikeCount = 36 },
                new() { Nickname = "夜航船", Message = "片尾那段太感人了，已经反复看了三遍。", TimeText = "昨天", LikeCount = 9 },
            },
        };
        ShowAnimePlayer(playback, false, providers);
    }

    /// <summary>
    /// 1.0.80 开发期取证：用本机测试流构造 4 集（正片 / PV / 第03话 / 未命名），
    /// 直接走真实的选集下载链路，验证原始集名、大小与落盘结果。
    /// </summary>
    public void OpenAnimePlayerForDownloadTest(string baseUrl)
    {
        static AnimeEpisode Ep(string name, string url, int order)
            => new() { Name = name, Order = order, StreamUrl = url, PageUrl = url };

        baseUrl = baseUrl.TrimEnd('/');
        var episodes = new List<AnimeEpisode>
        {
            Ep("正片", baseUrl + "/ep1/index.m3u8", 1),
            Ep("PV", baseUrl + "/ep2/master.m3u8", 2),
            Ep("第03话", baseUrl + "/ep3/index.m3u8", 3),
            Ep("", baseUrl + "/ep4/index.m3u8", 4),
        };
        var source = new AnimeSource { Name = "本机测试线路", Episodes = episodes };
        var title = "雨夜归途（下载实测）";
        var playback = new AnimePlayback
        {
            Title = title,
            Episode = "正片",
            Source = source.Name,
            StreamUrl = episodes[0].StreamUrl,
            Referer = baseUrl + "/",
            Description = "用于验证选集下载：原始集名、每集大小与文件落盘。",
            Meta = "2026 · 下载实测 · 4 集",
            Details = new AnimeDetails { Title = title, Description = "下载实测", Meta = "4 集", Sources = new List<AnimeSource> { source } },
            SelectedSource = source,
            SelectedEpisode = episodes[0],
            CatalogItem = new AnimeItem { Title = title, Url = baseUrl + "/detail", Source = source.Name },
            IsMaccms = true,
        };
        ShowAnimePlayer(playback, false, Array.Empty<AnimeProvider>());
    }

    private void ShowAnimePlayer(AnimePlayback playback, bool anime4K = false, IReadOnlyList<AnimeProvider>? providersOverride = null)
    {
        if (playback is null || string.IsNullOrWhiteSpace(playback.StreamUrl)) return;
        CloseAnimePlayer();
        CloseAnimeSitePlayer();
        var providers = providersOverride
            ?? (playback.IsBilibili || string.Equals(playback.CatalogItem?.Source, "樱花动漫", StringComparison.Ordinal)
                ? Array.Empty<AnimeProvider>()
                : _anime.Providers);
        AnimePlayerView = new Views.AnimePlayerView(playback,
            providers,
            _animeFollows, _animeDanmaku, CloseAnimePlayer, anime4K);
        // WebView2 是原生子窗口，会盖在 WPF 内容之上；播放时必须先隐藏 Flutter 宿主。
        AnimePage?.Suspend();
        IsAnimePageOpen = false;
        IsAnimePlayerOpen = true;
        try
        {
            System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "miko-flutter.log"),
                $"{DateTime.Now:HH:mm:ss.fff} player-open={IsAnimePlayerOpen} view={AnimePlayerView is not null} url={playback.StreamUrl}{Environment.NewLine}");
        }
        catch { }
    }

    [RelayCommand]
    public void CloseAnimePlayer()
    {
        if (AnimePlayerView is null)
        {
            if (IsAnimePlayerOpen) IsAnimePlayerOpen = false;
            return;
        }
        AnimePlayerView.Shutdown();
        AnimePlayerView = null;
        IsAnimePlayerOpen = false;
        // 播放器关闭后回到 Flutter 追番页。
        if (AnimePage is not null && !IsAnimeSitePlayerOpen)
        {
            AnimePage.Resume();
            IsAnimePageOpen = true;
        }
    }

    [RelayCommand]
    public void CloseAnimeSitePlayer()
    {
        if (AnimeSitePlayerView is not null)
        {
            AnimeSitePlayerView.Shutdown();
            AnimeSitePlayerView = null;
        }
        IsAnimeSitePlayerOpen = false;
        if (AnimePage is not null)
        {
            AnimePage.Resume();
            IsAnimePageOpen = true;
        }
    }

    /// <summary>打开上传内容弹层；再次打开时回到第一步。</summary>
    public void OpenUpload()
    {
        PauseAllPlayback();
        CloseBrowser();
        if (IsReservationOpen) CloseReservation();
        _launchView?.SetWebHidden(true);
        _upload.Reset();
        UploadView ??= new Views.UploadView(_upload);
        IsUploadOpen = true;
    }

    [RelayCommand]
    public void CloseUpload()
    {
        IsUploadOpen = false;
        UploadView = null;
        if (!IsBrowserOpen && !IsReservationOpen && _currentKey == "Launch") _launchView?.SetWebHidden(false);
    }

    /// <summary>上传页属于米游社编辑页，直接交给软件内浏览器，避免被帖子正则误判。</summary>
    private void OpenUploadUrl(string url)
    {
        CloseUpload();
        CloseBrowser();
        _launchView?.SetWebHidden(true);
        BrowserView = new Views.BrowserView(url, CloseBrowser);
        IsBrowserOpen = true;
    }

    /// <summary>收起阅读器，回到当前页面。</summary>
    [RelayCommand]
    public void CloseReader()
    {
        if (ReaderView is null) return;
        ReaderView = null;
        IsReaderOpen = false;
        CurrentReader = null;
        // 1.0.80：从启动页打开的「相关内容」阅读器收起后，把启动页 WebView2 放回来。
        if (_currentKey == "Launch") _launchView?.SetWebHidden(IsBrowserOpen || IsReservationOpen);
    }

    /// <summary>收起用户主页覆盖层。</summary>
    [RelayCommand]
    public void CloseProfile()
    {
        CloseOtherRoleCenter();
        if (ProfileView is null) return;
        ProfileView = null;
        IsProfileOpen = false;
    }

    /// <summary>开发期截图用：打开首页第一条内容的阅读器。</summary>
    public void OpenReaderForCapture()
    {
        var item = _home.Items.FirstOrDefault();
        if (item is not null) OpenItem(item);
    }

    private void RefreshLocalization()
    {
        Brand = Loc.Instance["Header.Brand"];
        SearchPlaceholder = PickSearchPlaceholder();
        foreach (var item in Navigation.Concat(FooterNavigation)) item.RefreshTitle();
        foreach (var tab in HomeTabs) tab.RefreshTitle();
    }
}

