using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MikoMiko.Models;
using MikoMiko.Services;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace MikoMiko.ViewModels;

/// <summary>追番/影视独立模块：下载门控、影视首页、侧栏分类、站内搜索与站内播放。</summary>
public sealed partial class AnimeViewModel : ObservableObject
{
    private readonly AnimeModuleService _module;
    private readonly AnimeCatalogService _catalog;
    private readonly AnimeStreamService _streams;
    private readonly AnimeFollowService _follows;
    private readonly AnimeCustomRuleService _customRules;
    private readonly BilibiliAnimeService _bilibili;
    private readonly AnimeAvailabilityService _availability = new();
    private readonly Action<AnimePlayback> _openPlayer;
    private CancellationTokenSource? _availabilityCts;
    private List<AnimeItem> _homeItems = new();
    private List<AnimeItem> _baseItems = new();
    private List<AnimeProvider> _customProviders = new();
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _searchDebounceCts;
    private bool _isOpening;
    private bool _suppressSearch;

    public AnimeViewModel(AnimeModuleService module, AnimeCatalogService catalog, AnimeStreamService streams,
        AnimeFollowService follows, Action<AnimePlayback> openPlayer, BilibiliAnimeService? bilibili = null,
        AnimeCustomRuleService? customRules = null)
    {
        _module = module;
        _catalog = catalog;
        _streams = streams;
        _follows = follows;
        _openPlayer = openPlayer;
        _bilibili = bilibili ?? new BilibiliAnimeService();
        _customRules = customRules ?? new AnimeCustomRuleService();
        _customRules.Changed += RefreshCustomRules;
        RefreshCustomRules();
        BuildRecommendations();

        Categories.Add(new ChoiceOption("home", "首页", "⌂"));
        Categories.Add(new ChoiceOption("cn", "国产", "◈"));
        Categories.Add(new ChoiceOption("jp", "日韩", "❀"));
        Categories.Add(new ChoiceOption("us", "欧美", "◍"));
        Categories.Add(new ChoiceOption("anime", "动画", "▣"));
        Categories.Add(new ChoiceOption("hk", "港台", "◇"));
        Categories.Add(new ChoiceOption("oversea", "海外", "◎"));
        Categories.Add(new ChoiceOption("all", "综合", "⊕"));
        Categories.Add(new ChoiceOption("update", "今日更新", "↻"));
        Categories.Add(new ChoiceOption("hot", "热榜", "♨"));
        Categories.Add(new ChoiceOption("doc", "纪录片", "▤"));
        Categories[0].IsSelected = true;
        InitFilters();
        _follows.Changed += RefreshWatchlist;
        RefreshWatchlist();
    }

    private void InitFilters()
    {
        foreach (var option in new[]
                 {
                     new ChoiceOption("all", "全部"),
                     new ChoiceOption("anime", "动漫"),
                     new ChoiceOption("movie", "电影"),
                     new ChoiceOption("tv", "电视剧"),
                     new ChoiceOption("short", "短剧"),
                     new ChoiceOption("doc", "纪录片"),
                     new ChoiceOption("variety", "综艺"),
                 })
            TypeFilters.Add(option);
        TypeFilters[0].IsSelected = true;

        foreach (var option in new[]
                 {
                     new ChoiceOption("default", "综合排序"),
                     new ChoiceOption("follow", "最多收藏"),
                     new ChoiceOption("play", "最多播放"),
                     new ChoiceOption("update", "最近更新"),
                     new ChoiceOption("rating", "最高评分"),
                 })
            SortFilters.Add(option);
        SortFilters[0].IsSelected = true;

        foreach (var option in new[]
                 {
                     new ChoiceOption("all", "全部地区"),
                     new ChoiceOption("cn", "国产"),
                     new ChoiceOption("jp", "日本"),
                     new ChoiceOption("us", "美国"),
                     new ChoiceOption("other", "其他"),
                 })
            RegionFilters.Add(option);
        RegionFilters[0].IsSelected = true;

        foreach (var option in new[]
                 {
                     new ChoiceOption("all", "全部风格"),
                     new ChoiceOption("hot", "热血"),
                     new ChoiceOption("love", "恋爱"),
                     new ChoiceOption("fantasy", "奇幻"),
                     new ChoiceOption("mystery", "悬疑"),
                     new ChoiceOption("heal", "治愈"),
                     new ChoiceOption("fun", "搞笑"),
                     new ChoiceOption("scifi", "科幻"),
                     new ChoiceOption("wuxia", "武侠"),
                     new ChoiceOption("daily", "日常"),
                     new ChoiceOption("sport", "运动"),
                     new ChoiceOption("music", "音乐"),
                     new ChoiceOption("history", "历史"),
                     new ChoiceOption("adventure", "冒险"),
                     new ChoiceOption("battle", "战斗"),
                 })
            GenreFilters.Add(option);
        GenreFilters[0].IsSelected = true;

        foreach (var option in new[]
                 {
                     new ChoiceOption("all", "全部片库"),
                     new ChoiceOption("builtin", "编辑精选"),
                     new ChoiceOption("movie", "电影"),
                     new ChoiceOption("tv", "电视剧"),
                     new ChoiceOption("short", "短剧"),
                     new ChoiceOption("anime", "动漫"),
                     new ChoiceOption("jp-anime", "日漫"),
                     new ChoiceOption("cn-anime", "国漫"),
                     new ChoiceOption("west-anime", "欧美动漫"),
                     new ChoiceOption("other-anime", "其他动漫"),
                     new ChoiceOption("anime-movie", "动漫电影"),
                     new ChoiceOption("hk-mo-tw-anime", "中国港澳台动漫"),
                     new ChoiceOption("comic", "漫剧"),
                     new ChoiceOption("variety", "综艺"),
                     new ChoiceOption("doc", "纪录片"),
                 })
            FeedFilters.Add(option);
        FeedFilters[0].IsSelected = true;
    }

    public ObservableCollection<AnimeItem> Items { get; } = new();
    public ObservableCollection<AnimeItem> Watchlist { get; } = new();
    public ObservableCollection<AnimeItem> Featured { get; } = new();
    public ObservableCollection<AnimeProvider> Providers { get; } = new();
    /// <summary>用户自定义数据源规则（持久化到 anime-custom-rules.json）。</summary>
    public ObservableCollection<AnimeCustomRule> CustomRules { get; } = new();
    public ObservableCollection<ChoiceOption> Categories { get; } = new();
    public ObservableCollection<ChoiceOption> TypeFilters { get; } = new();
    public ObservableCollection<ChoiceOption> SortFilters { get; } = new();
    public ObservableCollection<ChoiceOption> RegionFilters { get; } = new();
    public ObservableCollection<ChoiceOption> GenreFilters { get; } = new();
    public ObservableCollection<ChoiceOption> FeedFilters { get; } = new();

    [ObservableProperty] private bool _isInstalled;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isDownloading;
    [ObservableProperty] private bool _isMorePage;
    [ObservableProperty] private bool _isHomeMode = true;
    [ObservableProperty] private bool _isWatchlistPage;
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private bool _isWatchlistEmpty;
    [ObservableProperty] private bool _isSearching;
    [ObservableProperty] private bool _isLoadingMore;
    [ObservableProperty] private bool _hasMore = true;
    [ObservableProperty] private AnimeItem? _hero;
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private string _sectionTitle = "猜你喜欢";
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private string _countText = string.Empty;
    [ObservableProperty] private string _watchlistCountText = string.Empty;
    [ObservableProperty] private double _downloadProgress;
    [ObservableProperty] private string _downloadPercentText = string.Empty;
    [ObservableProperty] private string _downloadStageText = string.Empty;
    /// <summary>进度条里蓝色填充的宽度（按 1672×941 画布里的内槽 1248px 等比换算）。</summary>
    [ObservableProperty] private double _downloadFillWidth;
    /// <summary>进度太低时把填充条里的白色百分比藏起来，免得被裁成半截字 (｡•̀ᴗ-)✧</summary>
    [ObservableProperty] private bool _showBarPercent;
    [ObservableProperty] private bool _isUninstallConfirmOpen;
    [ObservableProperty] private bool _isUninstalling;
    [ObservableProperty] private string _uninstallStatusText = "正在卸载追番/影视模块…";

    // ---- 点开视频时的加载提示（浅蓝白风格，非系统 MessageBox）----
    [ObservableProperty] private bool _isOpeningVideo;
    [ObservableProperty] private string? _openingVideoText;

    // ---- 自定义规则面板：编辑表单与校验提示 ----
    [ObservableProperty] private bool _isRulePanelOpen;
    [ObservableProperty] private string _ruleEditingId = string.Empty;
    [ObservableProperty] private string _ruleName = string.Empty;
    [ObservableProperty] private string _ruleUrl = string.Empty;
    [ObservableProperty] private string _ruleCategory = string.Empty;
    [ObservableProperty] private string _ruleParameter = string.Empty;
    [ObservableProperty] private string _ruleRegex = string.Empty;
    [ObservableProperty] private string _ruleMessage = string.Empty;
    [ObservableProperty] private bool _ruleMessageIsOk;
    [ObservableProperty] private bool _isProbingRule;
    [ObservableProperty] private ChoiceOption? _selectedRuleType;

    public ObservableCollection<ChoiceOption> RuleTypes { get; } = new()
    {
        new ChoiceOption(AnimeCustomRuleTypes.Maccms, "CMS 采集"),
        new ChoiceOption(AnimeCustomRuleTypes.Html, "网页解析"),
        new ChoiceOption(AnimeCustomRuleTypes.Json, "JSON 接口"),
    };
    [ObservableProperty] private string _heroTitle = "追番 / 影视";
    [ObservableProperty] private string _heroMeta = "23 个 MacCMS 公开采集源 + 樱花TV、电影先生、漫漫看等站点，片源逐条真实校验，全部在软件内播放";
    [ObservableProperty] private bool _showRecommendations;

    /// <summary>首页「推荐」区：7 条固定的 B 站番剧 / 概念 PV，封面为随包资源，点击进入软件内播放。</summary>
    public ObservableCollection<AnimeItem> Recommendations { get; } = new();

    private void BuildRecommendations()
    {
        Recommendations.Clear();
        void Add(string title, string poster, string url, string note, string kind)
        {
            Recommendations.Add(new AnimeItem
            {
                Title = title,
                Poster = poster,
                Url = url,
                PlayUrl = url,
                Source = "哔哩哔哩",
                Note = note,
                Kind = kind,
                Region = "国产",
                IsRecommended = true,
            });
        }
        // 顺序按需求固定：人偶学园 → 女武神的餐桌 → 第二季 → 黄金庭院 → 旅途危机 → 原神概念PV → 星铁概念PV
        Add("人偶学园", "/Assets/Anime/doll-academy.png", "https://www.bilibili.com/bangumi/media/md28234658", "B站番剧", "动漫");
        Add("女武神的餐桌", "/Assets/Anime/valkyrie-table-s1.jpg", "https://www.bilibili.com/bangumi/media/md28221384", "崩坏3", "动漫");
        Add("女武神的餐桌 第二季", "/Assets/Anime/valkyrie-table-s2.jpg", "https://www.bilibili.com/bangumi/media/md28229117", "崩坏3", "动漫");
        Add("黄金庭院：冬日里的新年愿望", "/Assets/Anime/golden-courtyard.jpg", "https://www.bilibili.com/bangumi/media/md28351532", "崩坏3", "动漫");
        Add("旅途危机！圣芙蕾雅号特别事件", "/Assets/Anime/travel-crisis.jpg", "https://www.bilibili.com/bangumi/media/md21176968", "崩坏3", "动漫");
        Add("《原神》长期项目启动·概念PV", "/Assets/Anime/genshin-concept-pv.jpg", "https://www.bilibili.com/video/BV15B4y1n7dg/", "原神", "动漫");
        Add("《崩坏：星穹铁道》原创动画•概念PV——「死于午后」", "/Assets/Anime/starrail-concept-pv.jpg", "https://www.bilibili.com/video/BV1YXDfBUETP/", "星穹铁道", "动漫");
    }

    private string _categoryKey = "home";
    private string _typeKey = "all";
    private string _sortKey = "default";
    private string _regionKey = "all";
    private string _genreKey = "all";
    private string _feedKey = "all";

    /// <summary>当前视图待分页的候选池（已去重），首页「猜你喜欢」与「全部内容」共用同一套追加加载逻辑。</summary>
    private List<AnimeItem> _visiblePool = new();
    private const int PageSize = 14;

    public string ModuleVersion => _module.Manifest?.Version ?? "1.0.0";
    public int ProviderCount => Providers.Count;

    public async Task InitializeAsync(bool refresh = false)
    {
        RefreshWatchlist();
        IsInstalled = _module.TryLoad();
        if (!IsInstalled)
        {
            IsUninstallConfirmOpen = false;
            return;
        }

        // 软件升级后随包模块包版本更高（如 1.6.0 → 1.7.0）：直接用随包的新模块替换旧模块，让新数据源与片单生效。
        if (_module.HasBundledUpdate())
        {
            try
            {
                if (await _module.InstallAsync(null, default, preferBundled: true))
                {
                    IsInstalled = true;
                    Providers.Clear();
                }
            }
            catch
            {
                // 随包模块更新失败时继续用旧模块，不影响浏览。
            }
        }

        if (Providers.Count == 0) LoadProviders();
        if (refresh || Items.Count == 0) await LoadCatalogAsync();
        else if (!IsMorePage && !IsSearching && !IsWatchlistPage) ApplyFilter();
    }

    /// <summary>
    /// 装载数据源，并把模块 rules/*.json（Kazumi 式规则源）里的 baseURL / searchURL
    /// 覆盖到同名或同域名的数据源上：改规则文件就能调整首页与搜索模板，不必重新发版。
    /// </summary>
    private void LoadProviders()
    {
        Providers.Clear();
        var rules = _module.Rules;
        foreach (var provider in _module.Providers)
        {
            if (string.IsNullOrWhiteSpace(provider.Name)) continue;
            var rule = rules.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.Name) &&
                           string.Equals(r.Name.Trim(), provider.Name.Trim(), StringComparison.OrdinalIgnoreCase))
                       ?? rules.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.BaseUrl) &&
                           SameHost(r.BaseUrl, provider.Home));
            if (rule is not null)
            {
                if (!string.IsNullOrWhiteSpace(rule.SearchUrl)) provider.Search = rule.SearchUrl.Trim();
                if (!string.IsNullOrWhiteSpace(rule.BaseUrl)) provider.Home = rule.BaseUrl.Trim();
            }
            Providers.Add(provider);
        }

        // 启用中的自定义规则并入现有数据源，参与首页聚合、站内搜索与回退解析。
        _customProviders = _customRules.ToProviders();
        foreach (var provider in _customProviders) Providers.Add(provider);
    }

    /// <summary>模块内置数据源 + 启用中的自定义规则，供首页聚合 / 搜索 / 回退链路统一使用。</summary>
    private List<AnimeProvider> GetAllProviders()
    {
        var all = new List<AnimeProvider>(_module.Providers);
        // 与模块内置源同站点（同 host）的自定义规则不再重复入列，避免来源芯片重复。
        var moduleHosts = _module.Providers
            .Where(p => !string.IsNullOrWhiteSpace(p.Home))
            .Select(p => HostOf(p.Home))
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in _customProviders)
        {
            var host = HostOf(provider.Home);
            if (moduleHosts.Contains(host, StringComparer.OrdinalIgnoreCase)) continue;
            all.Add(provider);
        }
        return all;
    }

    private static string HostOf(string url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) ? uri.Host : string.Empty;

    private void RefreshCustomRules()
    {
        CustomRules.Clear();
        foreach (var rule in _customRules.Rules) CustomRules.Add(rule);
    }

    private static bool SameHost(string a, string b)
    {
        return Uri.TryCreate(a, UriKind.Absolute, out var ua) && Uri.TryCreate(b, UriKind.Absolute, out var ub)
               && string.Equals(ua.Host, ub.Host, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 模块 catalog/builtin.json 里的内置片单：封面用随包下发的 covers/*.png（本地文件），
    /// 条目本身指向站点公开详情页，点开依旧走站内解析播放 (๑•̀ㅂ•́)و✧
    /// </summary>
    private List<AnimeItem> BuildBuiltinItems()
    {
        var list = new List<AnimeItem>();
        foreach (var entry in _module.Builtin)
        {
            var poster = string.Empty;
            if (!string.IsNullOrWhiteSpace(entry.Cover))
            {
                var coverPath = Path.Combine(_module.Root, entry.Cover.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(coverPath)) poster = new Uri(coverPath).AbsoluteUri;
            }
            var apiBase = entry.Api;
            var vodId = entry.VodId;
            if (string.IsNullOrWhiteSpace(apiBase) || string.IsNullOrWhiteSpace(vodId))
            {
                if (AnimeCatalogService.TryParseMaccmsUrl(entry.Url, out var parsedApi, out var parsedId))
                {
                    apiBase = parsedApi;
                    vodId = parsedId;
                }
            }
            list.Add(new AnimeItem
            {
                Title = entry.Title,
                Poster = poster,
                Url = entry.Url,
                PlayUrl = string.IsNullOrWhiteSpace(entry.PlayUrl) ? entry.Url : entry.PlayUrl,
                Source = entry.Source,
                Note = entry.Note,
                Kind = string.IsNullOrWhiteSpace(entry.Kind) ? "动漫" : entry.Kind,
                Region = string.IsNullOrWhiteSpace(entry.Region) ? "其他" : entry.Region,
                ApiBase = apiBase,
                VodId = vodId,
                Genre = entry.Genre,
            });
        }
        return list;
    }

    public async Task LoadCatalogAsync(bool resetView = true)
    {
        if (!IsInstalled) return;

        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        IsLoading = true;
        StatusText = "正在连接数据源…";
        try
        {
            var items = await _catalog.LoadHomeAsync(GetAllProviders(), cts.Token);
            if (cts.IsCancellationRequested) return;
            var usedBuiltin = false;
            if (items.Count == 0)
            {
                // 站点都没回内容（断网/站点抽风）时，用模块包里随赠的内置片单兜底。
                items = BuildBuiltinItems();
                usedBuiltin = items.Count > 0;
            }
            // 不同来源链接但同一部作品只保留一条，避免首页/片单重复铺卡。
            items = Dedupe(items);
            _homeItems = items;
            _baseItems = items;
            if (resetView)
            {
                IsSearching = false;
                IsMorePage = false;
                IsWatchlistPage = false;
                IsHomeMode = true;
                _categoryKey = "home";
                SelectCategoryItem("home");
                SectionTitle = "猜你喜欢";
            }
            ApplyFilter();
            StatusText = usedBuiltin
                ? "站点暂时没有返回内容，已先切换到模块内置片单。"
                : items.Count == 0
                    ? "数据源暂时没有返回内容，请稍后点击右下角刷新。"
                    : string.Empty;
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            if (cts.IsCancellationRequested) return;
            if (resetView) _homeItems = BuildBuiltinItems();
            _baseItems = _homeItems;
            ApplyFilter();
            StatusText = _homeItems.Count > 0
                ? "数据源暂时连不上，已先切换到模块内置片单。"
                : "数据源连接失败，请稍后重试。";
        }
        finally
        {
            if (!cts.IsCancellationRequested) IsLoading = false;
        }
    }

    private void BuildFeatured(IEnumerable<AnimeItem> source)
    {
        Featured.Clear();
        var mixed = source
            .GroupBy(i => i.Source, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Take(7)
            .ToList();
        foreach (var item in mixed) Featured.Add(item);
    }

    private void ApplyFilter()
    {
        if (IsWatchlistPage) return;
        if (!IsMorePage && !IsSearching)
        {
            // 首页“猜你喜欢”每次进入都从聚合池里换一批，保持内容新鲜感；同一部作品只留一条。
            _visiblePool = Dedupe(_homeItems)
                .OrderBy(_ => Random.Shared.Next())
                .ToList();
            Items.Clear();
            AppendNextBatch();
            IsEmpty = _visiblePool.Count == 0;
            CountText = string.Empty;
            BuildFeatured(Items);
            QueueAvailabilityCheck();
            return;
        }

        IEnumerable<AnimeItem> query = _baseItems;

        // 侧栏分类：真正按地区 / 类型 / 更新状态 / 评分筛选，而不是只换标题。
        query = _categoryKey switch
        {
            "cn" => query.Where(i => i.Region is "国产" or "中国大陆"),
            "jp" => query.Where(i => i.Region is "日本" or "日韩"),
            "us" => query.Where(i => i.Region is "欧美" or "美国"),
            "hk" => query.Where(i => i.Region is "港台"),
            "oversea" => query.Where(i => i.Region is "海外" or "其他"),
            "anime" => query.Where(i => i.Kind is "动漫" or "动画"),
            "doc" => query.Where(i => i.Kind == "纪录片"),
            "update" => query.Where(i => LooksRecentlyUpdated(i.Note)),
            _ => query,
        };

        if (_typeKey == "anime") query = query.Where(i => i.Kind is "动漫" or "动画");
        else if (_typeKey == "movie") query = query.Where(i => i.Kind is "电影" or "影视");
        else if (_typeKey == "tv") query = query.Where(i => i.Kind is "电视剧" or "剧集");
        else if (_typeKey == "short") query = query.Where(i => i.Kind == "短剧");
        else if (_typeKey == "doc") query = query.Where(i => i.Kind == "纪录片");
        else if (_typeKey == "variety") query = query.Where(i => i.Kind == "综艺");

        if (_regionKey == "cn") query = query.Where(i => i.Region is "国产" or "中国大陆");
        else if (_regionKey == "jp") query = query.Where(i => i.Region is "日本" or "日韩");
        else if (_regionKey == "us") query = query.Where(i => i.Region is "美国" or "欧美");
        else if (_regionKey == "other") query = query.Where(i => i.Region is "其他" or "海外");

        if (_genreKey != "all")
        {
            var keyword = GenreKeyword(_genreKey);
            if (keyword.Length > 0)
                query = query.Where(i => (i.Title + " " + i.Note + " " + i.Genre).Contains(keyword, StringComparison.OrdinalIgnoreCase));
        }

        query = _sortKey switch
        {
            "update" => query.OrderByDescending(i => LooksRecentlyUpdated(i.Note)).ThenByDescending(i => EpisodeNumber(i.Note)),
            "play" => query.OrderByDescending(i => EpisodeNumber(i.Note)),
            "follow" => query.OrderByDescending(i => i.Note.Length).ThenByDescending(i => EpisodeNumber(i.Note)),
            "rating" => query.OrderByDescending(i => i.Score).ThenByDescending(i => StableScore(i.Title)),
            // 热榜：接口给了评分的按评分排，没评分的按集数热度兜底。
            _ => _categoryKey == "hot"
                ? query.OrderByDescending(i => i.Score).ThenByDescending(i => EpisodeNumber(i.Note))
                : query.OrderBy(_ => Random.Shared.Next()),
        };

        var list = Dedupe(query).Take(240).ToList();
        _visiblePool = list;
        Items.Clear();
        AppendNextBatch();
        IsEmpty = list.Count == 0;
        CountText = $"共 {list.Count} 部";
        QueueAvailabilityCheck();
    }

    /// <summary>从候选池追加下一批（分页加载）；重复触发由 <see cref="IsLoadingMore"/> / <see cref="HasMore"/> 守卫。</summary>
    private void AppendNextBatch()
    {
        var existing = Items.Select(i => i.Source + "|" + i.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var next = _visiblePool.Where(i => !existing.Contains(i.Source + "|" + i.Url)).Take(PageSize).ToList();
        foreach (var item in next) Items.Add(item);
        HasMore = Items.Count < _visiblePool.Count;
    }

    /// <summary>
    /// 查询结果出来后，后台逐条真实探测资源可用性：播不了的条目标红 ✕（卡片、搜索、详情、播放源列表统一生效）。
    /// 先用缓存/列表元数据即时标红，再并发探测剩余条目的首集直链。
    /// </summary>
    private void QueueAvailabilityCheck()
    {
        _availabilityCts?.Cancel();
        var cts = new CancellationTokenSource();
        _availabilityCts = cts;
        var snapshot = Items.Where(i => !i.IsRecommended).ToList();
        if (snapshot.Count == 0) return;

        var pending = new List<AnimeItem>();
        foreach (var item in snapshot)
        {
            var cached = AnimeAvailabilityService.GetCached(AnimeAvailabilityService.KeyOf(item));
            if (cached is bool ok) item.IsUnavailable = !ok;
            else if (item.IsUnavailable) { /* 列表元数据已判定没有 m3u8/mp4 直链，保持标红 */ }
            else pending.Add(item);
        }
        if (pending.Count == 0) return;

        var service = _availability;
        _ = Task.Run(async () =>
        {
            try
            {
                using var gate = new SemaphoreSlim(4);
                var tasks = pending.Select(async item =>
                {
                    await gate.WaitAsync(cts.Token).ConfigureAwait(false);
                    try
                    {
                        if (cts.IsCancellationRequested) return;
                        item.IsChecking = true;
                        var result = await service.CheckAsync(item, TimeSpan.FromSeconds(9), cts.Token).ConfigureAwait(false);
                        if (result is bool playable && !cts.IsCancellationRequested)
                            ApplyAvailability(item, !playable);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch
                    {
                    }
                    finally
                    {
                        item.IsChecking = false;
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

    private static void ApplyAvailability(AnimeItem item, bool unavailable)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            item.IsUnavailable = unavailable;
            return;
        }
        dispatcher.BeginInvoke(new Action(() => item.IsUnavailable = unavailable));
    }

    private static string GenreKeyword(string key) => key switch
    {
        "hot" => "热血",
        "love" => "恋爱",
        "fantasy" => "奇幻",
        "mystery" => "悬疑",
        "heal" => "治愈",
        "fun" => "搞笑",
        "scifi" => "科幻",
        "wuxia" => "武侠",
        "daily" => "日常",
        "sport" => "运动",
        "music" => "音乐",
        "history" => "历史",
        "adventure" => "冒险",
        "battle" => "战斗",
        _ => string.Empty,
    };

    private static int StableScore(string title)
    {
        unchecked
        {
            var hash = 17;
            foreach (var ch in title ?? string.Empty) hash = hash * 31 + ch;
            return Math.Abs(hash);
        }
    }

    private static bool LooksRecentlyUpdated(string note)
        => note.Contains("更新", StringComparison.Ordinal) || note.Contains("连载", StringComparison.Ordinal);

    private static int EpisodeNumber(string note)
    {
        var match = Regex.Match(note ?? string.Empty, @"(\d+)");
        return match.Success && int.TryParse(match.Groups[1].Value, out var value) ? value : 0;
    }

    /// <summary>
    /// 页面右下角刷新的入口：不改变当前所在页面，只重新拉取并刷新内容。
    /// 首页换一批猜你喜欢；查看全部保留当前类型/风格等筛选；搜索页重新执行搜索。
    /// </summary>
    [RelayCommand]
    private async Task RefreshCurrentAsync()
    {
        if (!IsInstalled || IsLoading) return;
        if (IsWatchlistPage)
        {
            RefreshWatchlist();
            WatchlistCountText = $"共 {Watchlist.Count} 部";
            return;
        }
        if (IsSearching)
        {
            if (!string.IsNullOrWhiteSpace(SearchText)) await SearchInternalAsync(SearchText.Trim());
            else ShowHome();
            return;
        }

        if (_feedKey != "all")
        {
            var feed = FeedFilters.FirstOrDefault(f => f.Key == _feedKey);
            if (feed is not null)
            {
                await LoadFeedAsync(feed, resetFilters: false);
                return;
            }
        }

        await LoadCatalogAsync(resetView: false);
        if (IsMorePage) SectionTitle = "全部内容";
    }

    /// <summary>首页「猜你喜欢」与「全部内容」列表滚到底部时追加下一批；加载中、到底后不再触发。</summary>
    public bool LoadMore()
    {
        if (!IsInstalled || IsLoading || IsLoadingMore || IsWatchlistPage) return false;
        if (!HasMore || Items.Count >= _visiblePool.Count) { HasMore = false; return false; }
        IsLoadingMore = true;
        try
        {
            AppendNextBatch();
            QueueAvailabilityCheck();
            return Items.Count < _visiblePool.Count;
        }
        finally
        {
            IsLoadingMore = false;
        }
    }

    [RelayCommand]
    private void ShowWatchlist()
    {
        if (!IsInstalled) return;
        _searchDebounceCts?.Cancel();
        _loadCts?.Cancel();
        IsLoading = false;
        SetSearchTextSilently(string.Empty);
        IsSearching = false;
        IsMorePage = false;
        IsHomeMode = false;
        IsWatchlistPage = true;
        SectionTitle = "我的收藏";
        StatusText = string.Empty;
        RefreshWatchlist();
        WatchlistCountText = $"共 {Watchlist.Count} 部";
    }

    private void RefreshWatchlist()
    {
        Watchlist.Clear();
        foreach (var follow in _follows.Items)
            Watchlist.Add(follow.ToItem());
        IsWatchlistEmpty = Watchlist.Count == 0;
        WatchlistCountText = $"共 {Watchlist.Count} 部";
    }

    // 1672×941 参考图里进度条内槽的像素宽度，蓝条按百分比等比换算。
    private const double BarTrackWidth = 1248;

    private void ApplyDownloadProgress(double value)
    {
        var percent = Math.Clamp(value * 100, 0, 100);
        DownloadProgress = percent;
        DownloadPercentText = $"{percent:0}%";
        DownloadFillWidth = Math.Round(BarTrackWidth * percent / 100.0, 1);
        ShowBarPercent = percent >= 15;
        DownloadStageText = percent >= 100 ? "马上就好，正在整理片单…"
            : percent >= 90 ? "正在校验模块资源…"
            : percent >= 68 ? "正在解压模块资源…"
            : percent >= 3 ? $"正在下载模块资源… {percent:0}%"
            : "正在连接模块仓库…";
    }

    [RelayCommand]
    private async Task DownloadModuleAsync()
    {
        if (IsDownloading || IsInstalled) return;
        IsDownloading = true;
        ApplyDownloadProgress(0);
        StatusText = string.Empty;
        try
        {
            var progress = new Progress<double>(ApplyDownloadProgress);
            var ok = await _module.InstallAsync(progress);
            if (!ok) throw new InvalidOperationException("模块安装未完成。");
            // 先把进度条走满停一下，再切到内容页，不然 100% 还没画出来页面就跳走了 (￣▽￣)"
            ApplyDownloadProgress(1.0);
            await Task.Delay(200);
            IsInstalled = true;
            IsUninstallConfirmOpen = false;
            LoadProviders();
            await LoadCatalogAsync();
        }
        catch
        {
            StatusText = "模块下载没成功，请检查网络后再试一次。";
            DownloadStageText = string.Empty;
        }
        finally
        {
            IsDownloading = false;
        }
    }

    /// <summary>点「卸载追番/影视」先弹确认框，确认后才真的删模块目录。</summary>
    [RelayCommand]
    private void RequestUninstall()
    {
        if (!IsInstalled || IsDownloading) return;
        IsUninstallConfirmOpen = true;
    }

    [RelayCommand]
    private void CancelUninstall() => IsUninstallConfirmOpen = false;

    [RelayCommand]
    private async Task ConfirmUninstall()
    {
        IsUninstallConfirmOpen = false;
        IsUninstalling = true;
        UninstallStatusText = "正在卸载追番/影视模块…";
        _loadCts?.Cancel();
        _searchDebounceCts?.Cancel();
        await Task.Run(() => _module.Uninstall());
        UninstallStatusText = "已卸载";
        await Task.Delay(600);
        IsUninstalling = false;

        ResetAfterUninstall();
    }

    private void ResetAfterUninstall()
    {
        IsInstalled = false;
        IsMorePage = false;
        IsHomeMode = true;
        IsWatchlistPage = false;
        IsLoading = false;
        IsSearching = false;
        _homeItems = new List<AnimeItem>();
        _baseItems = new List<AnimeItem>();
        Items.Clear();
        Featured.Clear();
        Providers.Clear();
        Hero = null;
        SetSearchTextSilently(string.Empty);
        StatusText = string.Empty;
        DownloadProgress = 0;
        DownloadFillWidth = 0;
        DownloadPercentText = string.Empty;
        DownloadStageText = string.Empty;
        ShowBarPercent = false;
    }

    // ==================== 自定义规则面板 ====================

    [RelayCommand]
    private void OpenRulePanel()
    {
        if (!IsInstalled) return;
        ResetEditor();
        IsRulePanelOpen = true;
    }

    [RelayCommand]
    private void CloseRulePanel() => IsRulePanelOpen = false;

    private void ResetEditor()
    {
        RuleEditingId = string.Empty;
        RuleName = string.Empty;
        RuleUrl = string.Empty;
        RuleCategory = string.Empty;
        RuleParameter = string.Empty;
        RuleRegex = string.Empty;
        RuleMessage = string.Empty;
        RuleMessageIsOk = false;
        SelectedRuleType = RuleTypes.FirstOrDefault(t => t.Key == AnimeCustomRuleTypes.Maccms);
    }

    [RelayCommand]
    private void EditRule(AnimeCustomRule? rule)
    {
        if (rule is null) return;
        RuleEditingId = rule.Id;
        RuleName = rule.Name;
        RuleUrl = rule.Url;
        RuleCategory = rule.Category;
        RuleParameter = rule.Parameter;
        RuleRegex = rule.Regex;
        SelectedRuleType = RuleTypes.FirstOrDefault(t => t.Key == rule.Type);
        RuleMessage = string.Empty;
        RuleMessageIsOk = false;
        IsRulePanelOpen = true;
    }

    private AnimeCustomRule BuildEditingRule() => new()
    {
        Id = RuleEditingId,
        Name = RuleName,
        Type = SelectedRuleType?.Key ?? AnimeCustomRuleTypes.Maccms,
        Url = RuleUrl,
        Category = RuleCategory,
        Parameter = RuleParameter,
        Regex = RuleRegex,
        Enabled = true,
    };

    [RelayCommand]
    private async Task SaveRuleAsync()
    {
        var rule = BuildEditingRule();
        var (ok, message) = _customRules.Save(rule);
        if (!ok)
        {
            RuleMessageIsOk = false;
            RuleMessage = message;
            return;
        }

        RuleEditingId = rule.Id;
        RefreshCustomRules();
        LoadProviders();

        IsProbingRule = true;
        RuleMessageIsOk = true;
        RuleMessage = "校验通过，正在探测地址…";
        try
        {
            var probe = await _customRules.ProbeAsync(rule);
            RuleMessageIsOk = probe.StartsWith("探测通过", StringComparison.Ordinal);
            RuleMessage = probe;
        }
        catch
        {
            RuleMessageIsOk = true;
            RuleMessage = "校验通过；地址探测未完成，可稍后再试。";
        }
        finally
        {
            IsProbingRule = false;
        }
    }

    [RelayCommand]
    private void DeleteRule(AnimeCustomRule? rule)
    {
        if (rule is null) return;
        _customRules.Remove(rule.Id);
        RefreshCustomRules();
        LoadProviders();
        if (RuleEditingId == rule.Id) ResetEditor();
    }

    [RelayCommand]
    private void ToggleRuleEnabled(AnimeCustomRule? rule)
    {
        if (rule is null) return;
        _customRules.SetEnabled(rule.Id, !rule.Enabled);
        RefreshCustomRules();
        LoadProviders();
    }

    [RelayCommand]
    private void RestoreDefaultRules()
    {
        _customRules.RestoreDefaults();
        RefreshCustomRules();
        LoadProviders();
        ResetEditor();
        RuleMessage = "已恢复全部内置默认采集源。";
        RuleMessageIsOk = true;
    }

    [RelayCommand]
    private void FillExampleRule()
    {
        RuleName = "示例：魔都资源（MacCMS）";
        RuleUrl = "https://www.mdzyapi.com/api.php/provide/vod/";
        RuleCategory = "影视";
        RuleParameter = string.Empty;
        RuleRegex = string.Empty;
        SelectedRuleType = RuleTypes.FirstOrDefault(t => t.Key == AnimeCustomRuleTypes.Maccms);
        RuleMessage = "已填入示例公开采集源，点「保存规则」即可校验并探测。";
        RuleMessageIsOk = true;
    }

    [RelayCommand]
    private async Task ProbeRuleAsync()
    {
        var rule = BuildEditingRule();
        IsProbingRule = true;
        RuleMessage = "正在探测地址…";
        try
        {
            var probe = await _customRules.ProbeAsync(rule);
            RuleMessageIsOk = probe.StartsWith("探测通过", StringComparison.Ordinal);
            RuleMessage = probe;
        }
        catch
        {
            RuleMessage = "探测失败，请检查网络后重试。";
            RuleMessageIsOk = false;
        }
        finally
        {
            IsProbingRule = false;
        }
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        _searchDebounceCts?.Cancel();
        var keyword = SearchText.Trim();
        if (!IsInstalled) return;
        if (keyword.Length == 0)
        {
            ShowHome();
            return;
        }
        await SearchInternalAsync(keyword);
    }

    /// <summary>输入即搜索：短暂防抖后直接显示结果，不再先展示全部内容。</summary>
    partial void OnSearchTextChanged(string value)
    {
        if (_suppressSearch || !IsInstalled) return;
        _searchDebounceCts?.Cancel();

        var keyword = value.Trim();
        if (keyword.Length == 0)
        {
            ShowHome();
            return;
        }

        var cts = new CancellationTokenSource();
        _searchDebounceCts = cts;
        _ = DebounceSearchAsync(keyword, cts.Token);
    }

    private async Task DebounceSearchAsync(string keyword, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(550, cancellationToken);
            if (cancellationToken.IsCancellationRequested) return;
            await SearchInternalAsync(keyword);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task SearchInternalAsync(string keyword)
    {
        if (!IsInstalled) return;
        keyword = keyword.Trim();
        if (keyword.Length == 0)
        {
            ShowHome();
            return;
        }

        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        IsLoading = true;
        IsSearching = true;
        IsMorePage = true;
        IsHomeMode = false;
        IsWatchlistPage = false;
        SectionTitle = $"“{keyword}” 的搜索结果";
        StatusText = "正在搜索…";
        Items.Clear();
        IsEmpty = false;
        CountText = string.Empty;
        try
        {
            var remote = await _catalog.SearchAsync(GetAllProviders(), keyword, cts.Token);
            if (cts.IsCancellationRequested) return;
            var merged = Dedupe(remote
                .GroupBy(i => i.Source + "|" + i.Url, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First()));
            _baseItems = merged;
            _categoryKey = "all";
            ResetFilters();
            ResetFeedSelection();
            ApplyFilter();
            StatusText = merged.Count == 0
                ? "各站点都没有搜到相关作品，换个关键词试试。"
                : $"已从站点同步 {merged.Count} 部作品";
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            if (cts.IsCancellationRequested) return;
            _baseItems = new List<AnimeItem>();
            ApplyFilter();
            StatusText = "站点搜索失败，请稍后重试。";
        }
        finally
        {
            if (!cts.IsCancellationRequested) IsLoading = false;
        }
    }

    [RelayCommand]
    private void ClearSearch()
    {
        _searchDebounceCts?.Cancel();
        SetSearchTextSilently(string.Empty);
        ShowHome();
    }

    private void SetSearchTextSilently(string value)
    {
        _suppressSearch = true;
        SearchText = value;
        _suppressSearch = false;
    }

    [RelayCommand]
    private void ShowMore()
    {
        if (!IsInstalled) return;
        SetSearchTextSilently(string.Empty);
        IsSearching = false;
        IsMorePage = true;
        IsHomeMode = false;
        IsWatchlistPage = false;
        _baseItems = _homeItems;
        _categoryKey = "all";
        SelectCategoryItem("all");
        ResetFilters();
        ResetFeedSelection();
        SectionTitle = "全部内容";
        ApplyFilter();
        StatusText = string.Empty;
    }

    [RelayCommand]
    private void ShowHome()
    {
        if (!IsInstalled) return;
        _searchDebounceCts?.Cancel();
        SetSearchTextSilently(string.Empty);
        IsSearching = false;
        IsMorePage = false;
        IsHomeMode = true;
        IsWatchlistPage = false;
        _baseItems = _homeItems;
        _categoryKey = "home";
        SelectCategoryItem("home");
        ResetFilters();
        ResetFeedSelection();
        SectionTitle = "猜你喜欢";
        ApplyFilter();
        StatusText = string.Empty;
    }

    [RelayCommand]
    private void SelectCategory(ChoiceOption? option)
    {
        if (option is null || !IsInstalled) return;
        _categoryKey = option.Key;
        foreach (var item in Categories) item.IsSelected = item == option;
        IsSearching = false;
        IsWatchlistPage = false;
        IsHomeMode = option.Key == "home";
        SectionTitle = option.Key switch
        {
            "home" => "猜你喜欢",
            "update" => "今日更新",
            "hot" => "热榜",
            "news" => "影视资讯",
            "doc" => "纪录片精选",
            "cn" => "国产精选",
            "jp" => "日韩精选",
            "us" => "欧美精选",
            "anime" => "动画精选",
            "hk" => "港台精选",
            "oversea" => "海外精选",
            _ => "全部内容",
        };
        IsMorePage = option.Key != "home";
        _baseItems = _homeItems;
        ApplyFilter();
    }

    [RelayCommand]
    private async Task SelectFeedAsync(ChoiceOption? option)
    {
        if (option is null) return;
        await LoadFeedAsync(option, resetFilters: true);
    }

    private async Task LoadFeedAsync(ChoiceOption option, bool resetFilters)
    {
        if (!IsInstalled) return;
        _feedKey = option.Key;
        MarkSelected(FeedFilters, option);
        if (option.Key == "all")
        {
            _baseItems = _homeItems;
            ApplyFilter();
            if (IsMorePage && !IsSearching) SectionTitle = "全部内容";
            return;
        }

        if (option.Key == "builtin")
        {
            // 模块包里随赠的内置片单（catalog/builtin.json + covers/*.png），离线也能翻 (｡･ω･｡)ﾉ♡
            _searchDebounceCts?.Cancel();
            _loadCts?.Cancel();
            IsLoading = false;
            IsSearching = false;
            IsMorePage = true;
            IsHomeMode = false;
            IsWatchlistPage = false;
            SectionTitle = "编辑精选 · 内置片单";
            if (resetFilters) ResetFilters();
            _baseItems = Dedupe(BuildBuiltinItems());
            ApplyFilter();
            StatusText = _baseItems.Count == 0
                ? "模块里还没有内置片单，请稍后刷新重试。"
                : $"内置片单共 {_baseItems.Count} 部，离线也可以浏览。";
            return;
        }

        _searchDebounceCts?.Cancel();
        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        IsLoading = true;
        IsSearching = false;
        IsMorePage = true;
        IsHomeMode = false;
        IsWatchlistPage = false;
        SectionTitle = option.Label + " 片库";
        StatusText = $"正在从 {option.Label} 的站点列表同步…";
        CountText = string.Empty;
        Items.Clear();
        if (resetFilters) ResetFilters();
        try
        {
            var category = _module.Manifest?.Categories.FirstOrDefault(c => c.Key == option.Key);
            if (category is null)
            {
                StatusText = "这个分类暂时没有可用的公开列表。";
                _baseItems = new List<AnimeItem>();
            }
            else
            {
                var items = await _catalog.LoadCategoryAsync(category, cts.Token);
                if (cts.IsCancellationRequested) return;
                _baseItems = Dedupe(items);
                StatusText = items.Count == 0
                    ? "站点列表暂未返回可解析内容，稍后刷新重试。"
                    : $"已同步 {items.Count} 部 {option.Label} 作品";
            }
            ApplyFilter();
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            if (!cts.IsCancellationRequested) StatusText = "片库同步失败，请检查网络后重试。";
        }
        finally
        {
            if (!cts.IsCancellationRequested) IsLoading = false;
        }
    }

    [RelayCommand]
    private async Task SelectTypeAsync(ChoiceOption? option)
    {
        if (option is null) return;
        _typeKey = option.Key;
        MarkSelected(TypeFilters, option);
        ApplyFilter();
        if (IsMorePage && !IsSearching && _feedKey == "all") await ReloadFilteredPoolAsync();
    }

    [RelayCommand]
    private void SelectSort(ChoiceOption? option)
    {
        if (option is null) return;
        _sortKey = option.Key;
        MarkSelected(SortFilters, option);
        ApplyFilter();
    }

    [RelayCommand]
    private void SelectRegion(ChoiceOption? option)
    {
        if (option is null) return;
        _regionKey = option.Key;
        MarkSelected(RegionFilters, option);
        ApplyFilter();
    }

    [RelayCommand]
    private async Task SelectGenreAsync(ChoiceOption? option)
    {
        if (option is null) return;
        _genreKey = option.Key;
        MarkSelected(GenreFilters, option);
        ApplyFilter();
        if (IsMorePage && !IsSearching && _feedKey == "all") await ReloadFilteredPoolAsync();
    }

    /// <summary>选中类型 / 风格时重新访问一次数据源，而不是只在旧缓存里筛选。</summary>
    private async Task ReloadFilteredPoolAsync()
    {
        if (IsLoading) return;
        await LoadCatalogAsync(resetView: false);
        if (IsMorePage && string.IsNullOrWhiteSpace(SearchText)) SectionTitle = "全部内容";
    }

    private void ResetFilters()
    {
        _typeKey = "all";
        _sortKey = "default";
        _regionKey = "all";
        _genreKey = "all";
        foreach (var item in TypeFilters) item.IsSelected = item.Key == "all";
        foreach (var item in SortFilters) item.IsSelected = item.Key == "default";
        foreach (var item in RegionFilters) item.IsSelected = item.Key == "all";
        foreach (var item in GenreFilters) item.IsSelected = item.Key == "all";
    }

    private void ResetFeedSelection()
    {
        _feedKey = "all";
        foreach (var item in FeedFilters) item.IsSelected = item.Key == "all";
    }

    private static void MarkSelected(IEnumerable<ChoiceOption> options, ChoiceOption selected)
    {
        foreach (var option in options) option.IsSelected = option == selected;
    }

    [RelayCommand]
    private async Task OpenItem(AnimeItem? item)
    {
        if (item is null || _isOpening) return;
        _isOpening = true;
        IsOpeningVideo = true;
        OpeningVideoText = $"正在加载《{item.Title}》…";
        StatusText = string.Empty;
        try
        {
            AnimePlayback? playback;
            if (item.Url.Contains("bilibili.com", StringComparison.OrdinalIgnoreCase) || item.IsRecommended)
            {
                // 推荐区的 B 站番剧 / 概念 PV：走官方接口解析直连流，在软件内播放。
                OpeningVideoText = $"正在缓冲《{item.Title}》…";
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(14));
                playback = await _bilibili.ResolveAsync(item.Url, item.Title, timeout.Token);
            }
            else
            {
                playback = await ResolveWithFallbackAsync(item);
            }
            if (playback is null || string.IsNullOrWhiteSpace(playback.StreamUrl))
            {
                item.IsUnavailable = true;
                if (!item.IsRecommended)
                    AnimeAvailabilityService.Remember(AnimeAvailabilityService.KeyOf(item), false);
                IsOpeningVideo = false;
                StatusText = string.Empty;
                return;
            }

            item.IsUnavailable = false;
            if (!item.IsRecommended)
                AnimeAvailabilityService.Remember(AnimeAvailabilityService.KeyOf(item), true);
            IsOpeningVideo = false;
            StatusText = string.Empty;
            _openPlayer(playback);
        }
        catch
        {
            IsOpeningVideo = false;
            StatusText = string.Empty;
        }
        finally
        {
            _isOpening = false;
        }
    }

    /// <summary>
    /// 先解析当前站点；若当前站点无法提取，则按标题到其他可播放站点检索，
    /// 找到第一条能出画的来源后自动切站播放。分类片库里的 B 站 / 腾讯入口也会走这条回退链路。
    /// </summary>
    private async Task<AnimePlayback?> ResolveWithFallbackAsync(AnimeItem item)
    {
        // 整轮回退带总取消：切换视频 / 退出页面时可被打断，不会无限等待。
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
        cts.CancelAfter(TimeSpan.FromSeconds(30));

        var playback = await _streams.ResolveAsync(item, cts.Token).ConfigureAwait(false);
        if (playback is not null && !string.IsNullOrWhiteSpace(playback.StreamUrl)) return playback;

        var playable = GetAllProviders()
            .Where(provider => !string.Equals(provider.Name, item.Source, StringComparison.Ordinal))
            .Where(provider => provider.Parser is "maccms" or "module-poster" or "stui" or "manmankan" or "generic" or "mhys" or "silidm" or "custom-json")
            .Where(provider => !string.IsNullOrWhiteSpace(provider.Search))
            .ToList();
        if (playable.Count == 0) return null;

        OpeningVideoText = $"当前来源「{item.Source}」无法提取，正在自动检索其他站点…";
        List<AnimeItem> candidates;
        try
        {
            candidates = await _catalog.SearchAsync(playable, item.Title, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        var normalized = NormalizeTitle(item.Title);
        // 候选排序：先取缓存标记为可播的源，再按标题精确 / 包含匹配，最后其余；同一源去重。
        static bool? CachedAvailable(AnimeItem c) => AnimeAvailabilityService.GetCached(AnimeAvailabilityService.KeyOf(c));
        var ranked = candidates
            .Where(candidate => !string.Equals(candidate.Source, item.Source, StringComparison.Ordinal))
            .Where(candidate => !string.Equals(candidate.Source, "哔哩哔哩", StringComparison.Ordinal))
            .DistinctBy(candidate => candidate.Source + "|" + candidate.Url)
            .OrderByDescending(candidate => CachedAvailable(candidate) == true)
            .ThenBy(candidate => NormalizeTitle(candidate.Title) == normalized ? 0 :
                NormalizeTitle(candidate.Title).Contains(normalized, StringComparison.Ordinal) ? 1 : 2)
            .Take(4)
            .ToList();

        foreach (var candidate in ranked)
        {
            if (cts.IsCancellationRequested) return null;
            OpeningVideoText = $"正在自动切换到「{candidate.Source}」…";
            // 每个站点单独超时，单站卡死不会拖垮整轮回退。
            using var perSource = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            perSource.CancelAfter(TimeSpan.FromSeconds(10));
            AnimePlayback? fallback;
            try
            {
                fallback = await _streams.ResolveAsync(candidate, perSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                fallback = null;
            }
            catch
            {
                fallback = null;
            }
            if (fallback is not null && !string.IsNullOrWhiteSpace(fallback.StreamUrl))
                return fallback;
        }

        return null;
    }

    private static string NormalizeTitle(string title)
        => Regex.Replace(title ?? string.Empty, @"[\s\p{P}\p{S}]+", string.Empty).ToLowerInvariant();

    /// <summary>
    /// 作品去重键：NFKC 归一全/半角，去空白与标点符号，小写；再把季 / 部数写法归一
    /// （「第二季」=「第2季」=「S2」= 季2）。季数本身保留——不同季仍是不同作品，
    /// 不能因为写法不同就把第一季和第二季并成同一张卡片。
    /// </summary>
    private static string TitleKey(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        var s = title.Normalize(NormalizationForm.FormKC);
        s = Regex.Replace(s, @"[\s\p{P}\p{S}]+", string.Empty).ToLowerInvariant();

        var season = string.Empty;
        var m = Regex.Match(s, @"第[0-9一二三四五六七八九十百]+季");
        if (m.Success)
        {
            season = "季" + SeasonDigit(m.Value);
            s = s.Remove(m.Index, m.Length);
        }
        else if ((m = Regex.Match(s, @"第[0-9一二三四五六七八九十百]+部")).Success)
        {
            season = "部" + SeasonDigit(m.Value);
            s = s.Remove(m.Index, m.Length);
        }
        else if ((m = Regex.Match(s, @"s\d+")).Success)
        {
            season = "季" + Regex.Replace(m.Value, @"^s", string.Empty);
            s = s.Remove(m.Index, m.Length);
        }

        return season.Length == 0 ? s : s + "|" + season;
    }

    /// <summary>把「第二季 / 第2季」这类写法里的季数转成阿拉伯数字。</summary>
    private static string SeasonDigit(string token)
    {
        var m = Regex.Match(token, @"[0-9一二三四五六七八九十百]+");
        if (!m.Success) return string.Empty;
        var raw = m.Value;
        if (int.TryParse(raw, out var arabic)) return arabic.ToString();
        var map = new Dictionary<char, int>
        {
            ['一'] = 1, ['二'] = 2, ['三'] = 3, ['四'] = 4, ['五'] = 5,
            ['六'] = 6, ['七'] = 7, ['八'] = 8, ['九'] = 9, ['十'] = 10,
        };
        if (raw.Length == 1) return map[raw[0]].ToString();
        if (raw.StartsWith("十")) return (10 + map[raw[1]]).ToString();
        if (raw.EndsWith("十")) return (map[raw[0]] * 10).ToString();
        var idx = raw.IndexOf("十", StringComparison.Ordinal);
        return (map[raw[0]] * 10 + map[raw[idx + 1]]).ToString();
    }

    /// <summary>按规范化作品标题去重：不同链接但同一部作品只保留第一条展示。</summary>
    private static List<AnimeItem> Dedupe(IEnumerable<AnimeItem> items)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<AnimeItem>();
        foreach (var item in items)
        {
            var key = TitleKey(item.Title);
            if (key.Length == 0)
            {
                result.Add(item);
                continue;
            }
            if (!seen.Add(key)) continue;
            result.Add(item);
        }
        return result;
    }

    private void SelectCategoryItem(string key)
    {
        foreach (var item in Categories) item.IsSelected = item.Key == key;
    }

    /// <summary>开发期截图前复位筛选，避免把鼠标操作带进验收图。</summary>
    public void PrepareForCapture(bool showMore)
    {
        SetSearchTextSilently(string.Empty);
        IsSearching = false;
        IsMorePage = showMore;
        IsHomeMode = !showMore;
        IsWatchlistPage = false;
        _categoryKey = showMore ? "all" : "home";
        SelectCategoryItem(_categoryKey);
        ResetFilters();
        ResetFeedSelection();
        SectionTitle = showMore ? "全部内容" : "猜你喜欢";
        _baseItems = _homeItems;
        ApplyFilter();
    }
}
