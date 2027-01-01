using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MikoMiko.Models;
using MikoMiko.Services;
using System.Collections.ObjectModel;
using System.Windows.Media;

namespace MikoMiko.ViewModels;

/// <summary>
/// 角色管理 → 账号详情 / 全部角色 / 角色详情三页（原生界面）。
/// 数据只有两个来源：米游社登录态的战绩卡片，以及公开 UID 查询（Enka.Network）；都没有就如实提示。
/// </summary>
public sealed partial class GameRoleCenterViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly MiHoYoLoginService _login = new();
    private GameAccount? _game;

    // openWeb 参数保留只为兼容既有构造调用：1.2.00 起角色中心不再跳外部网页（WIKI 入口已删除）。
    public GameRoleCenterViewModel(AppSettings settings, Action<string>? openWeb = null)
    {
        _settings = settings;
        _ = openWeb;
        // 角色集合变化时（换账号 / 刷新 / 预取补齐），搜索框的空态提示要跟着变。
        Characters.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasVisibleCharacters));
            OnPropertyChanged(nameof(FilterEmptyText));
            OnPropertyChanged(nameof(ShowReloginHint));
        };
    }

    public ObservableCollection<ShowCharacter> Characters { get; } = new();
    public ObservableCollection<ShowStat> CardStats { get; } = new();
    public ObservableCollection<ShowStat> Facts { get; } = new();
    /// <summary>账号页统计分区：前 4 条当主指标（大号数字），其余进小卡网格，避免一行六七个一样大。</summary>
    public ObservableCollection<ShowStat> FactsPrimary { get; } = new();
    public ObservableCollection<ShowStat> FactsSecondary { get; } = new();
    public bool HasFactsPrimary => FactsPrimary.Count > 0;
    public bool HasFactsSecondary => FactsSecondary.Count > 0;
    public int PrimaryColumns => FactsPrimary.Count is 1 or 2 or 3 ? FactsPrimary.Count : 4;
    public int SecondaryColumns => FactsSecondary.Count switch
    {
        <= 1 => 1,
        2 => 2,
        3 => 3,
        _ => 4
    };

    /// <summary>把统计项按「主 4 条 + 其余」拆开，主次分明。</summary>
    private void SplitFacts()
    {
        FactsPrimary.Clear();
        FactsSecondary.Clear();
        var index = 0;
        foreach (var fact in Facts)
        {
            if (index < 4) FactsPrimary.Add(fact);
            else FactsSecondary.Add(fact);
            index++;
        }

        OnPropertyChanged(nameof(HasFactsPrimary));
        OnPropertyChanged(nameof(HasFactsSecondary));
        OnPropertyChanged(nameof(PrimaryColumns));
        OnPropertyChanged(nameof(SecondaryColumns));
    }
    /// <summary>角色详情页左侧竖排命座圆点（亮 = 已解锁，锁 = 未解锁）。</summary>
    public ObservableCollection<ShowConstellationDot> Constellations { get; } = new();
    /// <summary>只有原神 / 星铁的详情页有命座（星魂）解锁位，其它游戏不显示这一栏。</summary>
    public bool HasConstellations => Constellations.Count > 0;

    // ================= 角色详情页：参考版式的两列属性 / 天赋瓦片 / 武器精炼角标 =================
    /// <summary>属性分两列：前 5 条进左列、其余进右列（版式对齐参考图的两列 KV）。</summary>
    public ObservableCollection<ShowStat> StatsLeft { get; } = new();
    public ObservableCollection<ShowStat> StatsRight { get; } = new();
    public bool HasStats => StatsLeft.Count + StatsRight.Count > 0;

    /// <summary>两列渲染用：按行交错排（1,6 / 2,7 …），视觉上就是左列从上到下、右列从上到下。</summary>
    public ObservableCollection<ShowStat> StatsGrid { get; } = new();
    public bool HasStatsRight => StatsRight.Count > 0;

    /// <summary>面板属性两列（照官方角色详情页：基础值 + 绿色加成 + 大号最终值），原神有、其它游戏为空。</summary>
    public ObservableCollection<PanelRow> PanelItems { get; } = new();
    public bool HasPanel => PanelItems.Count > 0;

    /// <summary>天赋瓦片：圆角方底 + 右下角等级；接口不给图标的游戏只放等级，不放占位图。</summary>
    public ObservableCollection<TalentTile> TalentTiles { get; } = new();
    public bool HasTalentTiles => TalentTiles.Count > 0;

    /// <summary>武器精炼角标：从「★★★★★ 精炼 1」里取数字，取不到就不画角标。</summary>
    public string WeaponAffixBadge
    {
        get
        {
            var text = SelectedCharacter?.WeaponRankText ?? string.Empty;
            var digits = new string(text.Where(char.IsDigit).ToArray());
            return digits;
        }
    }

    public bool HasWeaponAffixBadge => WeaponAffixBadge.Length > 0;
    public bool HasFavor => SelectedCharacter is { Favor: > 0 };

    /// <summary>元素徽记里显示的字：接口给的是英文元素名就换成中文单字，已经是中文就取首字。</summary>
    public string ElementBadgeText
    {
        get
        {
            var raw = SelectedCharacter?.Element ?? string.Empty;
            if (raw.Length == 0) return string.Empty;
            var text = raw switch
            {
                "Pyro" => "火",
                "Hydro" => "水",
                "Anemo" => "风",
                "Electro" => "雷",
                "Cryo" => "冰",
                "Geo" => "岩",
                "Dendro" => "草",
                // 绝区零战绩接口的 element 是数字码（200 物理 / 201 火 / 202 冰 / 204 电 / 205 以太 / 300 物理衍生）
                "200" => "物",
                "201" => "火",
                "202" => "冰",
                "203" => "雷",
                "204" => "电",
                "205" => "以",
                "300" => "物",
                _ => raw
            };
            // 纯数字码不认识就不画徽记，不拿数字冒充元素。
            if (text.Length > 0 && text.All(char.IsDigit)) return string.Empty;
            return text.Substring(0, 1);
        }
    }

    public bool HasElementBadge => ElementBadgeText.Length > 0;

    /// <summary>属性区为空时的一句如实说明（不是留白卡片）。</summary>
    public string StatsEmptyNote => _gameKey switch
    {
        "genshin" => "米游社这次没有给出这位角色的角色详情（1034 风控或 5003 服区限制，限制在米游社一侧）。面板属性、天赋等级、圣遗物都没取到，所以这里没有数值，也不拿占位凑数；点下面的「重试读取」或换个时间再来通常就能取到。",
        "bh2" or "hys" or "yyjl" => "该游戏的战绩接口不提供角色面板属性，这里没有可展示的数值。",
        _ => "该游戏的战绩接口不返回角色面板属性，这里没有可展示的数值。"
    };

    /// <summary>最近一次角色详情取数失败的原因（成功时清空），详情页据此显示「重试读取」。</summary>
    [ObservableProperty] private string _detailErrorNote = string.Empty;
    public bool HasDetailError => !string.IsNullOrWhiteSpace(DetailErrorNote);
    partial void OnDetailErrorNoteChanged(string value) => OnPropertyChanged(nameof(HasDetailError));

    // ================= 角色详情页：官方百科资料（按角色名匹配官方词条，字段不够的从这里补） =================
    [ObservableProperty] private List<WikiBlock> _wikiRoleBlocks = new();
    [ObservableProperty] private string _wikiRoleTitle = string.Empty;
    [ObservableProperty] private string _wikiRoleState = string.Empty;

    public bool HasWikiRole => WikiRoleBlocks.Count > 0;
    public bool WikiRoleEmpty => !HasWikiRole;

    /// <summary>这款游戏官方确实没有的字段（实测结论），在详情页如实标注，不留空白糊过去。</summary>
    public string WikiMissingNote => _gameKey switch
    {
        "genshin" => "官方无此数据：面板属性（攻击力 / 防御力 / 暴击率 / 元素精通等）、天赋等级、圣遗物副属性数值——官方战绩接口与百科词条都不提供。",
        "hkrpg" => "官方无此数据：生日、身高、面板属性（攻击 / 防御 / 速度 / 暴击等）——官方角色详情与百科词条都不提供。",
        "nap" => "官方无此数据：面板属性（攻击 / 防御 / 冲击力等）、代理人技能等级——官方接口只给等级、稀有度、属性、职业、阵营与音擎 / 驱动盘。",
        "bh3" => "官方无此数据：生日、身高、面板属性——官方女武神接口与百科词条都不提供。",
        "nxx" => "官方无此数据：战斗属性（未定事件簿没有战斗数值）——官方只给收集卡牌数与好感度，其余来自百科词条的男主资料。",
        "hys" => "官方无此数据：除等级之外的角色数值——星布谷地官方只给等级，没有面板与技能接口。",
        "bh2" => "官方无此数据：全部角色资料——崩坏学园2 官方没有对外的百科与角色详情接口。",
        "yyjl" => "官方无此数据：账号角色资料——因缘精灵官方既没有账号战绩接口，也没有角色词条接口。",
        _ => string.Empty
    };


    private int _wikiRoleToken;
    /// <summary>「我的角色」为空时的后台自动重试（原神等战绩接口 1034 风控多为短时限流，隔一段时间再试常能放行）。</summary>
    private System.Threading.CancellationTokenSource? _retryCts;

    /// <summary>
    /// 用角色名去官方百科里找同名词条，把词条正文（属性 / 技能 / 天赋 / 命座 / 突破材料 / 图鉴图）
    /// 铺到角色详情页右侧，补上战绩接口不给的字段。找不到就如实说明，不编造。
    /// </summary>
    private async Task LoadWikiRoleAsync(ShowCharacter character)
    {
        var token = ++_wikiRoleToken;
        var gameKey = _gameKey;
        var name = character.Name;
        Ui(() =>
        {
            WikiRoleBlocks = new List<WikiBlock>();
            WikiRoleTitle = string.Empty;
            WikiRoleState = "正在从官方百科取这个角色的资料…";
            OnPropertyChanged(nameof(HasWikiRole));
            OnPropertyChanged(nameof(WikiRoleEmpty));
        });

        if (!WikiService.Supports(gameKey) || WikiService.NeedsWebView(gameKey))
        {
            Ui(() =>
            {
                WikiRoleState = "这款游戏官方没有可读取的百科词条接口。";
                OnPropertyChanged(nameof(WikiRoleEmpty));
            });
            return;
        }

        try
        {
            var entry = await WikiService.FindCharacterEntryAsync(gameKey, name).ConfigureAwait(false);
            if (entry is null)
            {
                if (token == _wikiRoleToken)
                {
                    Ui(() =>
                    {
                        WikiRoleState = $"官方百科里没有找到「{name}」的同名词条（角色类频道里没有这个条目），这一块不补。";
                        OnPropertyChanged(nameof(WikiRoleEmpty));
                    });
                }
                return;
            }

            var (title, hero, note, blocks) = await WikiService.GetEntryAsync(gameKey, entry.Id).ConfigureAwait(false);
            var list = new List<WikiBlock>();
            var head = string.IsNullOrWhiteSpace(title) ? entry.Title : title;
            foreach (var b in blocks)
            {
                if (b.IsTitle && string.Equals(b.Text?.Trim(), head.Trim(), StringComparison.Ordinal)) continue;
                if (b.IsImage && string.IsNullOrWhiteSpace(b.ImageUrl)) continue;
                if (!b.IsImage && string.IsNullOrWhiteSpace(b.Text) && string.IsNullOrWhiteSpace(b.Value)) continue;
                list.Add(b);
            }

            // 词条大图放到字段末尾：右侧这一栏「先字段、后图」，不用往下滚才能看到生日/身高这些值。
            if (!string.IsNullOrWhiteSpace(hero)) list.Add(new WikiBlock { Kind = "image", ImageUrl = hero });

            if (token != _wikiRoleToken) return;
            Ui(() =>
            {
                WikiRoleTitle = head;
                WikiRoleBlocks = list;
                WikiRoleState = list.Count == 0 ? "该词条没有可解析的正文内容。" : string.Empty;
                OnPropertyChanged(nameof(HasWikiRole));
                OnPropertyChanged(nameof(WikiRoleEmpty));
            });
        }
        catch (System.Exception ex)
        {
            if (token != _wikiRoleToken) return;
            Ui(() =>
            {
                WikiRoleState = "官方百科这次没取到：" + ex.Message;
                OnPropertyChanged(nameof(WikiRoleEmpty));
            });
        }
    }

    /// <summary>圣遗物卡片区：主词条集合（当前 5 件的部位主词条）与高频副词条。</summary>
    public ObservableCollection<string> MainChips { get; } = new();
    public ObservableCollection<string> SubChips { get; } = new();

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private bool _isBusy;
    /// <summary>账号详情页骨架屏：从点开游戏到身份卡 / 统计 / 角色第一批数据就位期间为 true。</summary>
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isDetailOpen;
    [ObservableProperty] private string _page = "account";
    [ObservableProperty] private string _gameName = string.Empty;
    [ObservableProperty] private string _gameBadge = string.Empty;
    [ObservableProperty] private string _accentHex = "#4EA4DD";
    [ObservableProperty] private string _roleName = string.Empty;
    [ObservableProperty] private string _roleLevelText = string.Empty;
    [ObservableProperty] private string _roleUidText = string.Empty;
    [ObservableProperty] private bool _isLoggedIn;
    [ObservableProperty] private bool _isSupported;
    [ObservableProperty] private string _supportHint = string.Empty;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private string _loginBadge = "未登录";
    /// <summary>数据口径 / 缺口说明（登录态读到的真实情况，含失败原因）。</summary>
    [ObservableProperty] private string _noticeText = string.Empty;
    [ObservableProperty] private string _queryHint = string.Empty;
    [ObservableProperty] private bool _queryFailed;
    [ObservableProperty] private string _sourceLabel = string.Empty;
    [ObservableProperty] private string _nickname = string.Empty;
    [ObservableProperty] private string _accountLevelText = string.Empty;
    [ObservableProperty] private string _accountRegionText = string.Empty;
    [ObservableProperty] private string _signature = string.Empty;
    [ObservableProperty] private ShowCharacter? _selectedCharacter;

    /// <summary>当前账号页从「点开」到「第一次有数据」的计时（缓存直出 / 网络返回都在这里记）。</summary>
    private readonly System.Diagnostics.Stopwatch OpenWatch = new();

    /// <summary>正在后台刷新（页面已经有内容，只在数据来源条上显示一个小标记，不挡操作）。</summary>
    [ObservableProperty] private bool _isRefreshing;
    /// <summary>本次账号页数据的网络耗时（毫秒），来自真实计时；缓存直出时为缓存里记录的那一次。</summary>
    [ObservableProperty] private double? _lastFetchMs;
    /// <summary>当前渲染数据是从哪份缓存来的（如「缓存 15:20:11」）。</summary>
    [ObservableProperty] private string _cachedAtText = string.Empty;

    public bool HasFetchMs => LastFetchMs is > 0;
    public string FetchMsText => LastFetchMs is > 0 ? $"{LastFetchMs:F0} ms" : string.Empty;

    partial void OnLastFetchMsChanged(double? value)
    {
        OnPropertyChanged(nameof(HasFetchMs));
        OnPropertyChanged(nameof(FetchMsText));
    }

    public bool HasCharacters => Characters.Count > 0;
    public bool HasFacts => Facts.Count > 0;

    // ---- 全部角色页的搜索框：按角色名 / 角色 ID 过滤，只影响展示，不改动 Characters 本身 ----
    private string _characterFilter = string.Empty;
    private System.ComponentModel.ICollectionView? _charactersView;

    public string CharacterFilter
    {
        get => _characterFilter;
        set
        {
            if (_characterFilter == value) return;
            _characterFilter = value ?? string.Empty;
            OnPropertyChanged();
            CharactersView.Refresh();
            OnPropertyChanged(nameof(HasVisibleCharacters));
            OnPropertyChanged(nameof(FilterEmptyText));
        }
    }

    public System.ComponentModel.ICollectionView CharactersView
    {
        get
        {
            if (_charactersView is null)
            {
                _charactersView = System.Windows.Data.CollectionViewSource.GetDefaultView(Characters);
                _charactersView.Filter = o => MatchesCharacterFilter(o as ShowCharacter);
            }
            return _charactersView;
        }
    }

    private bool MatchesCharacterFilter(ShowCharacter? character)
    {
        if (character is null) return false;
        var key = _characterFilter.Trim();
        if (key.Length == 0) return true;
        return (character.Name ?? string.Empty).Contains(key, StringComparison.OrdinalIgnoreCase)
               || (character.Id ?? string.Empty).Contains(key, StringComparison.OrdinalIgnoreCase);
    }

    public bool HasVisibleCharacters => ((System.Collections.IEnumerable)CharactersView).Cast<object>().Any();
    public string FilterEmptyText => $"展示栏里没有名字含「{_characterFilter.Trim()}」的角色。";

    /// <summary>账号信息条是否有真实内容（因缘精灵这类既没战绩卡片也没绑定的游戏，不显示空的账号卡）。</summary>
    public bool HasAccountHeader => Facts.Count > 0 || !string.IsNullOrWhiteSpace(Nickname) || !string.IsNullOrWhiteSpace(AccountLevelText);
    public bool HasCardStats => CardStats.Count > 0;

    /// <summary>各游戏自己的字段口径：标题、角色板块名、以及「取不到的数据」说明。</summary>
    private string _gameKey = string.Empty;

    private string _factsSource = "米游社战绩卡片";
    private string _dailyNoteText = string.Empty;

    /// <summary>查看他人战绩模式：数据按对方 uid / role_id 取，缓存隔离到他人目录，页面只读。</summary>
    private bool _isOther;
    /// <summary>被查看的对方米游社 uid（他人模式缓存目录的 key）。</summary>
    private string _otherUserUid = string.Empty;
    /// <summary>他人模式下对应的战绩卡片（含 role_id / region / region_name）。</summary>
    private MiHoYoLoginService.GameRecordCard? _sourceCard;

    /// <summary>返回角色中心覆盖层（他人主页打开的链路用；本人链路 Close 由 MineView 持有）。</summary>
    public Action? CloseRequested { get; set; }

    /// <summary>他人战绩未公开 / 无权限时为 true，页面显示明确的未公开提示，不空白、不弹错误框。</summary>
    [ObservableProperty] private bool _isPrivate;
    [ObservableProperty] private string _privateNote = string.Empty;

    /// <summary>当前缓存目录 key：本人模式用登录账号 uid，他人模式用对方 uid。</summary>
    private string CurrentCacheKey() => _isOther ? _otherUserUid : RoleAccountService.AccountUid(_settings.Cookie);
    private bool CurrentCacheIsOther() => _isOther;

    /// <summary>官方接口要的区服代码（cn_qd01 …），由战绩卡片带出来，详情类请求必须用它。</summary>
    private string _serverCode = string.Empty;

    /// <summary>原神角色详情只取一次：按角色 id 记住已经请求过的，避免来回点同一个角色反复打接口。</summary>
    private readonly HashSet<string> _detailFetched = new();
    private bool _detailPrefetchRunning;

    [ObservableProperty] private bool _isDetailBusy;

    public string FactsTitle => $"{(_game is null ? "账号" : _game.GameName)}账号数据";

    public string MyCharactersLabel => _isOther
        ? "TA 的角色"
        : _gameKey == "nap" ? "我的代理人" : "我的角色";
    public string AllCharactersLabel => _isOther
        ? "TA 的全部角色"
        : _gameKey == "nap" ? "全部代理人" : "全部角色";

    public int FactColumns => Facts.Count > 8 ? 6 : 4;

    public string AllCharactersCountText => Characters.Count > 0
        ? (_isOther ? $"共 {Characters.Count} 位（来自对方公开战绩）" : $"共 {Characters.Count} 位（来自当前登录账号）")
        : string.Empty;

    /// <summary>个性签名里的颜文字 / emoji 在 WPF 里会显示成豆腐块，这里只保留能正常显示的字符（中英文、数字与常用标点）。</summary>
    private static string CleanSignature(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (var ch in text)
        {
            var code = (int)ch;
            var keep = code is >= 0x20 and <= 0x7E
                       || code is >= 0x3000 and <= 0x303F
                       || code is >= 0x4E00 and <= 0x9FFF
                       || code is >= 0xFF00 and <= 0xFF65
                       || code == 0x2026 || code == 0x2014 || code == 0x00B7;
            if (keep) sb.Append(ch);
        }
        var cleaned = sb.ToString().Trim();
        return cleaned.Length > 40 ? cleaned[..40] + "..." : cleaned;
    }
    public string AvatarInitial => string.IsNullOrWhiteSpace(Nickname) ? "·" : Nickname.Trim().Substring(0, 1);

    public bool HasDailyNote => _gameKey is "genshin" or "hkrpg" or "nap";

    public string DailyNoteTitle => _gameKey switch
    {
        "genshin" => "实时便笺（原粹树脂）",
        "hkrpg" => "实时便笺（开拓力）",
        "nap" => "实时便笺（电量）",
        _ => "实时便笺"
    };

    /// <summary>便笺内容：官方 dailyNote 真实返回时是数字，没拿到时说明原因（不编造）。</summary>
    public string DailyNoteText => string.IsNullOrWhiteSpace(_dailyNoteText)
        ? "官方实时便笺接口这次没有返回数据（原因见上方数据来源说明）。"
        : _dailyNoteText;

    /// <summary>「我的角色」为空时的说明：解释这块数据从哪来、为什么没有更多。</summary>
    public string CharactersEmptyHint => _gameKey switch
    {
        "genshin" => "官方战绩接口这次没放行（接口回 1034 风控 / 5003 渠道服限制），不是登录态问题：软件会在后台自动重试 3 次（约 45 秒、2 分钟、4 分钟），也可以点「刷新」立刻再试；一旦取到就会缓存下来，下次打开直接显示。若一直是 1034，点下面的「重新授权登录」换一次新的登录态，通常就能放行。",
        "hkrpg" => "官方战绩接口这次没有返回角色列表（常见于该接口风控或战绩未公开）。软件会在后台自动重试，也可以点「刷新」立刻再试。",
        "nap" => "官方战绩接口这次没有返回代理人列表（常见于该接口风控或战绩未公开）。软件会在后台自动重试，也可以点「刷新」立刻再试。",
        "bh3" => "崩坏3 的装甲列表这次没有返回（接口可用，但可能被风控拦住），点「刷新」可以再试。",
        "bh2" => "崩坏学园2 的米游社战绩接口只有账号统计，没有女武神 / 使魔列表接口，这一块如实留白。",
        "hys" => "星布谷地没有对外战绩接口，这一块如实留白。",
        "yyjl" => "米游社还没有给崩坏：因缘精灵开放对外战绩接口（战绩卡片里也没有这款游戏的角色），这一块如实留白；下面的百科区可以正常翻因缘精灵的官方 wiki。",
        _ => "该游戏没有公开角色明细接口，这一块如实留白。"
    };

    /// <summary>「我的」页注入：切回「我的」页并打开扫码登录（换一次登录态用）。</summary>
    public Action? RequestRelogin { get; set; }

    /// <summary>角色列表读不到时，给一个「重新授权登录」入口：只有原生支持角色列表的三款游戏才显示。</summary>
    public bool ShowReloginHint => Characters.Count == 0
                                  && _gameKey is "genshin" or "hkrpg" or "nap"
                                  && !string.IsNullOrWhiteSpace(_settings.Cookie);

    [RelayCommand]
    private void Relogin() => RequestRelogin?.Invoke();
    /// <summary>账号数据口径：登录态直读，说明每块数据从哪来、哪块没有。</summary>
    public string DataNote => _gameKey switch
    {
        "genshin" => "活跃天数、达成成就数、深境螺旋、幻想剧诗都是战绩卡片原值，不做换算。",
        "hkrpg" => "账号统计与角色都来自官方战绩接口（活跃天数、已解锁角色、成就、战利品、宠物、等级、星魂、光锥）。",
        "nap" => "账号统计与代理人来自官方战绩接口（活跃天数、代理人数、邦布数、绳匠等级、防卫战），音擎与驱动盘明细米游社不对外提供，如实留白。",
        "bh3" => "舰长数据来自官方战绩接口（舰长等级、活跃天数、装甲 / 圣痕 / 武器数、超弦空间、往世乐土），女武神列表读同一接口的装甲列表。",
        "bh2" => "账号统计来自官方战绩接口（等级、VIP、水晶、游戏时长、成就、图鉴、使魔），接口没有角色列表，如实留白。",
        "nxx" => "账号统计与男主来自官方战绩接口（活跃天数、卡牌 / 思绪 / 图鉴收集度、主线与试炼进度）。",
        "hys" => "米游社没有给星布谷地开放对外战绩接口，本页只显示绑定角色信息，其余字段如实留白。",
        _ => "数据来自当前登录的米游社账号；该游戏没有更多公开字段，如实留白。"
    };

    /// <summary>角色详情「角色属性」区块下方的口径说明，按游戏区分。</summary>
    public string StatsNote => _gameKey switch
    {
        "genshin" => "原神面板值来自官方角色详情接口（武器主副属性与每件圣遗物主副词条都是接口原值），不做任何推测加成。",
        "hkrpg" => "官方战绩接口不返回角色面板属性（攻击 / 暴击等），这里只列接口真实返回的成长数据。",
        "nap" => "米游社不提供代理人的音擎 / 驱动盘明细，这里只列接口真实返回的字段。",
        "bh3" => "米游社战绩接口只给装甲名称、星级与图标，圣痕 / 武器面板不对外提供。",
        "nxx" => "未定事件簿没有战斗属性字段，这里展示官方接口真实返回的收集卡牌数与好感度。",
        _ => "接口未返回面板属性时这里只列真实返回的字段。"
    };

    public Brush Accent => new SolidColorBrush((Color)System.Windows.Media.ColorConverter.ConvertFromString(AccentHex));
    public bool ShowAccountPage => Page == "account";
    public bool ShowAllPage => Page == "all";

    /// <summary>顶栏返回箭头只在「游戏详情」页出现；「全部角色」页用它自己页内的「返回账号详情」，不再重复一个退回我的按钮。</summary>
    public bool ShowHeaderBack => Page != "all";

    [ObservableProperty] private System.Windows.Media.ImageSource? _gameLogo;

    public bool HasLogo => GameLogo is not null;

    partial void OnPageChanged(string value)
    {
        OnPropertyChanged(nameof(ShowAccountPage));
        OnPropertyChanged(nameof(ShowAllPage));
        OnPropertyChanged(nameof(ShowHeaderBack));
        // 搜索框只属于「全部角色」这一层页面：离开它就清空，回到账号页或下次再进来都是完整的角色列表。
        if (value != "all") CharacterFilter = string.Empty;
    }

    /// <summary>
    /// 离开「我的」后再次进入时恢复默认样子：关掉角色详情与百科词条，回到账号页并清空搜索。
    /// </summary>
    public void ResetToDefault()
    {
        // 1.2.72：离开页面时必须连角色中心本身一起关掉，否则回来还是挡在「游戏详情」页
        if (IsOpen) IsOpen = false;
        if (IsDetailOpen) IsDetailOpen = false;
        if (WikiDetailOpen) WikiDetailOpen = false;
        CharacterFilter = string.Empty;
        if (Page != "account") Page = "account";
        OnPropertyChanged(nameof(ShowHeaderBar));
    }

    partial void OnGameLogoChanged(System.Windows.Media.ImageSource? value) => OnPropertyChanged(nameof(HasLogo));

    private static string KeyOf(int gameId) => gameId switch
    {        2 => "genshin",
        6 => "hkrpg",
        8 => "nap",
        1 => "bh3",
        4 => "nxx",
        3 => "bh2",
        10 => "hys",
        _ => string.Empty
    };

    /// <summary>
    /// 从缓存恢复的游戏条目可能没有 game_id（实测星铁/绝区零为 0），
    /// 这时按游戏名兜底取 key，避免整页被判成「暂不支持 UID 查询」。
    /// </summary>
    private static string KeyOf(GameAccount? game)
    {
        if (game is null) return string.Empty;
        var byId = KeyOf(game.GameId);
        if (!string.IsNullOrWhiteSpace(byId)) return byId;

        var name = game.GameName ?? string.Empty;
        if (name.Contains("星穹铁道", StringComparison.Ordinal)) return "hkrpg";
        if (name.Contains("绝区零", StringComparison.Ordinal)) return "nap";
        if (name.Contains("原神", StringComparison.Ordinal)) return "genshin";
        if (name.Contains("崩坏3", StringComparison.Ordinal)) return "bh3";
        if (name.Contains("未定", StringComparison.Ordinal)) return "nxx";
        if (name.Contains("崩坏学园", StringComparison.Ordinal)) return "bh2";
        if (name.Contains("因缘精灵", StringComparison.Ordinal)) return "yyjl";
        if (name.Contains("星布谷地", StringComparison.Ordinal)) return "hys";
        return string.Empty;
    }

    /// <summary>
    /// 打开某个游戏的角色管理页：直接用「当前登录的米游社账号」读该游戏数据（仿 BetterGI 用法），
    /// 页面不再提供 UID 输入或服务器选择。
    /// </summary>
    public async Task OpenAsync(GameAccount game, string cookie, bool skipQuery = false)
    {
        OpenWatch.Restart();
        _retryCts?.Cancel();
        _isOther = false;
        _otherUserUid = string.Empty;
        _sourceCard = null;
        IsPrivate = false;
        PrivateNote = string.Empty;
        _game = game;
        _gameKey = KeyOf(game);
        IsOpen = true;
        Page = "account";
        IsDetailOpen = false;
        SelectedCharacter = null;
        GameName = game.GameName;
        GameBadge = game.Badge;
        GameLogo = game.Logo;
        AccentHex = string.IsNullOrWhiteSpace(game.AccentHex) ? "#4EA4DD" : game.AccentHex;
        RoleName = game.RoleName;
        RoleLevelText = game.Level;
        RoleUidText = string.IsNullOrWhiteSpace(game.Uid) || game.Uid == "0" ? "未绑定角色" : $"UID {game.Uid} · {game.Server}";
        IsLoggedIn = !string.IsNullOrWhiteSpace(cookie);
        LoginBadge = IsLoggedIn ? "米游社登录态" : "未登录";
        VmTrace($"open game={game.GameName} gameId={game.GameId} key={KeyOf(game.GameId)} loggedIn={IsLoggedIn}");

        SupportHint = IsLoggedIn
            ? "本页只读当前登录的米游社账号：登录哪个号，就看哪个号在该游戏的战绩、角色与便笺，不需要手输 UID。"
            : "还没有登录米游社账号，请先到「我的」页登录（扫码 / 手机号 / Cookie 均可），登录后回来即可看到自己的数据。";

        Characters.Clear();
        CardStats.Clear();
        Facts.Clear();
        SplitFacts();
        Nickname = string.Empty;
        AccountLevelText = string.Empty;
        AccountRegionText = string.Empty;
        Signature = string.Empty;
        SourceLabel = string.Empty;
        QueryHint = string.Empty;
        QueryFailed = false;
        StatusText = string.Empty;
        CachedAtText = string.Empty;
        LastFetchMs = null;
        OnPropertyChanged(nameof(HasCharacters));
        OnPropertyChanged(nameof(AllCharactersCountText));
        OnPropertyChanged(nameof(HasFacts));
        OnPropertyChanged(nameof(HasAccountHeader));
        OnPropertyChanged(nameof(HasCardStats));
        OnPropertyChanged(nameof(CharactersEmptyHint));
        OnPropertyChanged(nameof(ShowReloginHint));
        OnPropertyChanged(nameof(FactsTitle));
        OnPropertyChanged(nameof(MyCharactersLabel));
        OnPropertyChanged(nameof(AllCharactersLabel));
        OnPropertyChanged(nameof(DataNote));
        OnPropertyChanged(nameof(StatsNote));
        OnPropertyChanged(nameof(DailyNoteTitle));
        OnPropertyChanged(nameof(DailyNoteText));

        ResetWiki();
        IsLoading = !skipQuery;
        if (!skipQuery) await LoadAsync(force: false);

        // 百科区单独异步加载，不拖慢账号数据（截图/验收时也不需要等它）。
        _ = LoadWikiAsync();
    }

    /// <summary>
    /// 查看他人：打开被查看用户在某款游戏的公开战绩。数据按对方 uid / role_id 取，
    /// 缓存隔离到「他人」目录，页面只读，不出现同步 / 下载 / 修改资料等本人操作。
    /// </summary>
    public async Task OpenOtherAsync(string otherUid, GameAccount game,
        MiHoYoLoginService.GameRecordCard? card, string cookie, bool skipQuery = false)
    {
        OpenWatch.Restart();
        _isOther = true;
        _otherUserUid = otherUid;
        _sourceCard = card;
        IsPrivate = false;
        PrivateNote = string.Empty;
        _game = game;
        _gameKey = card is not null ? RoleAccountService.GameKeyOf(card) : KeyOf(game);
        IsOpen = true;
        Page = "account";
        IsDetailOpen = false;
        SelectedCharacter = null;
        GameName = game.GameName;
        GameBadge = game.Badge;
        GameLogo = game.Logo;
        AccentHex = string.IsNullOrWhiteSpace(game.AccentHex) ? "#4EA4DD" : game.AccentHex;
        RoleName = game.RoleName;
        RoleLevelText = game.Level;
        RoleUidText = string.IsNullOrWhiteSpace(game.Uid) || game.Uid == "0" ? "未绑定角色" : $"UID {game.Uid} · {game.Server}";
        IsLoggedIn = !string.IsNullOrWhiteSpace(cookie);
        LoginBadge = IsLoggedIn ? "查看他人公开战绩" : "未登录";
        VmTrace($"open other uid={otherUid} game={game.GameName} key={_gameKey}");

        SupportHint = "本页只读对方公开的战绩数据，不提供同步、下载或修改资料等本人操作。";

        Characters.Clear();
        CardStats.Clear();
        Facts.Clear();
        SplitFacts();
        Nickname = string.Empty;
        AccountLevelText = string.Empty;
        AccountRegionText = string.Empty;
        Signature = string.Empty;
        SourceLabel = string.Empty;
        QueryHint = string.Empty;
        QueryFailed = false;
        StatusText = string.Empty;
        CachedAtText = string.Empty;
        LastFetchMs = null;
        OnPropertyChanged(nameof(HasCharacters));
        OnPropertyChanged(nameof(AllCharactersCountText));
        OnPropertyChanged(nameof(HasFacts));
        OnPropertyChanged(nameof(HasAccountHeader));
        OnPropertyChanged(nameof(HasCardStats));
        OnPropertyChanged(nameof(CharactersEmptyHint));
        OnPropertyChanged(nameof(ShowReloginHint));
        OnPropertyChanged(nameof(FactsTitle));
        OnPropertyChanged(nameof(MyCharactersLabel));
        OnPropertyChanged(nameof(AllCharactersLabel));
        OnPropertyChanged(nameof(DataNote));
        OnPropertyChanged(nameof(StatsNote));
        OnPropertyChanged(nameof(DailyNoteTitle));
        OnPropertyChanged(nameof(DailyNoteText));

        ResetWiki();
        IsLoading = !skipQuery;
        if (!skipQuery) await LoadAsync(force: false);

        _ = LoadWikiAsync();
    }

    /// <summary>拉取当前登录账号在该游戏的数据：getGameRecordCard → 官方战绩接口（遇 1034 走极验重试）→ 同一账号的展示栏兜底。</summary>
    private async Task LoadAsync(bool force)
    {
        if (_game is null) return;
        if (IsBusy)
        {
            QueryHint = "正在读取中，请稍候…";
            return;
        }

        var accountUid = CurrentCacheKey();
        var other = CurrentCacheIsOther();

        if (!IsLoggedIn && !other)
        {
            QueryFailed = true;
            QueryHint = "未登录：请到「我的」页登录米游社账号后再查看角色数据";
            IsLoading = false;
            return;
        }

        // ① 缓存直出：有本地缓存就先渲染它，0 等待；网络那一轮随后在后台静默替换，
        //    替换完成才更新界面，中间不闪白、不清空。他人缓存走独立根目录，不碰自己的账号缓存。
        var hasCache = false;
        //    注意：缓存里角色数为 0 的那份不算「可用缓存」，否则会挡住后续真实取数（被判成已加载）。
        if (!force && RoleCenterCache.TryLoadProfile(accountUid, _gameKey, out var cachedEntry, out var cacheAge, other)
            && cachedEntry.Profile is { Characters.Count: > 0 })
        {
            hasCache = true;
            ApplyProfile(cachedEntry.Profile);
            LastFetchMs = cachedEntry.FetchMs > 0 ? Math.Round(cachedEntry.FetchMs) : (double?)null;
            CachedAtText = $"缓存 {cachedEntry.SavedUtc.ToLocalTime():HH:mm:ss}";
            SourceLabel = $"数据来源：本地缓存 · {cachedEntry.SavedUtc.ToLocalTime():HH:mm}";
            VmTrace($"cache render {OpenWatch.ElapsedMilliseconds}ms {_gameKey} age={cacheAge.TotalMinutes:F1}min chars={cachedEntry.Profile.Characters.Count}");
        }

        IsBusy = true;
        IsRefreshing = true;
        if (!hasCache) StatusText = "正在读取账号数据…";
        QueryHint = string.Empty;
        QueryFailed = false;

        ShowcaseProfile? profile = null;
        var error = string.Empty;
        var privateResult = false;
        var fetchWatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            VmTrace($"load start {_gameKey} cache={hasCache} other={other}");
            if (other)
            {
                var otherResult = await RoleAccountService
                    .FetchOtherAsync(_sourceCard, _settings.Cookie, SolveAigisAsync).ConfigureAwait(false);
                fetchWatch.Stop();
                profile = otherResult.Profile;
                privateResult = otherResult.IsPrivate;
                error = otherResult.Message;
                VmTrace($"load done other profile={(profile is null ? "null" : profile.Characters.Count + "人")} rc={otherResult.Retcode} private={privateResult} {fetchWatch.ElapsedMilliseconds}ms");
                if (profile is not null && accountUid.Length > 0)
                {
                    // 他人缓存落盘到独立根目录，key 为对方 uid，不会写进自己账号的缓存目录。
                    RoleCenterCache.SaveProfile(accountUid, _gameKey, profile, fetchWatch.ElapsedMilliseconds, other);
                }
            }
            else
            {
                (profile, error) = await RoleAccountService.FetchAsync(_gameKey, _settings.Cookie, SolveAigisAsync, force).ConfigureAwait(false);
                fetchWatch.Stop();
                VmTrace($"load done profile={(profile is null ? "null" : profile.Characters.Count + "人")} path={profile?.Source} err={error} {fetchWatch.ElapsedMilliseconds}ms");
                if (profile is not null && accountUid.Length > 0)
                {
                    // 落盘缓存：下次点开这款游戏就能先出这一份，再由后台刷新替换。
                    RoleCenterCache.SaveProfile(accountUid, _gameKey, profile, fetchWatch.ElapsedMilliseconds);
                }
            }
        }
        catch (Exception ex)
        {
            fetchWatch.Stop();
            error = "读取失败，请稍后点「重试」再试一次";
            VmTrace($"load ex {ex.GetType().Name}: {ex.Message}");
        }

        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                if (profile is null)
                {
                    if (hasCache)
                    {
                        // 有缓存时网络失败不清屏：继续显示旧数据，只在状态行说明刷新失败。
                        QueryFailed = false;
                        QueryHint = string.Empty;
                        StatusText = string.IsNullOrWhiteSpace(error) ? "后台刷新失败，当前显示本地缓存" : $"后台刷新失败：{error}";
                        return;
                    }

                    QueryFailed = true;
                    QueryHint = string.IsNullOrWhiteSpace(error) ? "读取失败，请稍后重试" : error;
                    StatusText = string.Empty;
                    SourceLabel = string.Empty;
                    return;
                }

                ApplyProfile(profile);
                IsPrivate = other && privateResult;
                PrivateNote = IsPrivate ? profile.Note : string.Empty;
                LastFetchMs = Math.Round(fetchWatch.Elapsed.TotalMilliseconds);
                VmTrace($"net render {OpenWatch.ElapsedMilliseconds}ms cache={hasCache} chars={Characters.Count}");
                ScheduleCharacterRetry();
                QueryFailed = IsPrivate;
                QueryHint = IsPrivate
                    ? PrivateNote
                    : (profile.Characters.Count == 0
                        ? (string.IsNullOrWhiteSpace(profile.Note) ? "该账号在这款游戏没有可读取的角色数据" : profile.Note)
                        : $"已读取 {Characters.Count} 位角色（{profile.Source}）");
                StatusText = string.Empty;
            }
            finally
            {
                IsBusy = false;
                IsRefreshing = false;
                IsLoading = false;
                VmTrace("load finally busy=0");
            }
        });

        // 页面已出数据，腾出网络给「逐角色补齐详情」，让同一账号下不止一两位角色有完整数据。
        _ = PrefetchCharacterDetailsAsync();
    }

    /// <summary>
    /// 账号页加载完后台补齐每位角色的官方详情（属性 / 武器 / 圣遗物 / 天赋 / 立绘）。
    /// 官方 character/detail 是逐角色一个请求，以前只有点开哪位才取哪位，于是同一账号里
    /// 常常只有一两位有完整数据、其余只有列表字段。这里在页面空闲时按顺序补一遍并落缓存，
    /// 遇到连续失败（5003 服区限制 / 1034 风控）就停下，不反复撞接口。
    /// </summary>
    private async Task PrefetchCharacterDetailsAsync()
    {
        if (_detailPrefetchRunning) return;
        if (_gameKey != "genshin") return;
        if (!IsLoggedIn && !CurrentCacheIsOther()) return;

        var role = _game?.Uid ?? string.Empty;
        var server = !string.IsNullOrWhiteSpace(_serverCode)
            ? _serverCode
            : RoleAccountService.ServerCodeOf(_game?.Server, _game?.Server);
        if (string.IsNullOrWhiteSpace(role) || string.IsNullOrWhiteSpace(server)) return;

        var pending = Characters.Where(c => c.Artifacts.Count == 0).ToList();
        if (pending.Count == 0) return;

        var accountKey = CurrentCacheKey();
        var other = CurrentCacheIsOther();
        _detailPrefetchRunning = true;
        try
        {
            var failures = 0;
            for (var i = 0; i < pending.Count; i++)
            {
                var character = pending[i];
                if (!_detailFetched.Add(character.Id)) continue;
                if (!ReferenceEquals(Characters.FirstOrDefault(c => c.Id == character.Id), character)) break;

                ShowCharacter? detail = null;
                string error = string.Empty;
                // 1034 是间歇性的，同一位角色再要一次往往就过了；每位最多试 2 次，中间隔 4 秒。
                for (var attempt = 0; attempt < 2 && detail is null; attempt++)
                {
                    if (attempt > 0)
                    {
                        try { await Task.Delay(7000).ConfigureAwait(false); } catch { }
                    }
                    try
                    {
                        (detail, error) = await RoleAccountService
                            .FetchGenshinDetailAsync(role, server, _settings.Cookie, character.Id, SolveAigisAsync)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        detail = null;
                        error = ex.Message;
                    }
                }

                if (detail is null)
                {
                    _detailFetched.Remove(character.Id);
                    VmTrace($"prefetch detail fail id={character.Id} err={error}");
                    failures++;
                    // 不因连败就整轮放弃：那会让排在后面的角色永远空白。整轮放慢、继续往下补。
                    StatusText = $"补齐角色明细（还剩 {pending.Count - i} 位）…";
                    try { await Task.Delay(20000).ConfigureAwait(false); } catch { }
                    continue;
                }

                failures = 0;
                var merged = detail;
                await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    MergeDetail(character, merged);
                    RoleCenterCache.SaveCharacter(accountKey, _gameKey, merged, other);
                    VmTrace($"prefetch detail ok id={character.Id} relics={character.Artifacts.Count}");
                    if (ReferenceEquals(SelectedCharacter, character))
                    {
                        SelectedCharacter = null;
                        SelectedCharacter = character;
                        BuildDetailExtras(character);
                        OnPropertyChanged(nameof(ArtifactChipNote));
                        OnPropertyChanged(nameof(ArtifactColumns));
                        OnPropertyChanged(nameof(HasDetailRightPanel));
                        OnPropertyChanged(nameof(DetailCanvasHeight));
                    }
                });
                // 成功也留 6 秒间隔：连续请求正是 1034 的诱因。
                try { await Task.Delay(6000).ConfigureAwait(false); } catch { }
            }
        }
        finally
        {
            _detailPrefetchRunning = false;
        }
    }

    /// <summary>风控极验：弹出软件内极验 WebView2 窗口，返回 x-rpc-aigis 请求头值（用户关闭窗口时 Header 为空）。</summary>
    private async Task<(string? Header, string? Message)> SolveAigisAsync(string aigisJson)
    {
        StatusText = "检测到米哈游人机验证，请在弹出的极验窗口中完成验证…";
        var owner = System.Windows.Application.Current?.Windows.OfType<System.Windows.Window>().FirstOrDefault(w => w.IsActive)
                    ?? System.Windows.Application.Current?.MainWindow;
        return await Views.VerifyDialog.ShowAigisAsync(owner, aigisJson);
    }

    private static string CookieValue(string cookie, string key)
    {
        foreach (var part in cookie.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2 && string.Equals(kv[0].Trim(), key, StringComparison.OrdinalIgnoreCase)) return kv[1].Trim();
        }

        return string.Empty;
    }

    private static void VmTrace(string message)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("MIKOMIKO_TRACE"), "1", StringComparison.Ordinal)) return;
        try
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vm-trace.txt"),
                $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    private void ApplyProfile(ShowcaseProfile profile)
    {
        Nickname = profile.Nickname;
        RoleUidText = string.IsNullOrWhiteSpace(profile.Uid)
            ? "该账号未绑定角色"
            : $"UID {profile.Uid} · {profile.RegionName}";
        AccountLevelText = profile.Level > 0 ? $"Lv.{profile.Level}" : string.Empty;
        AccountRegionText = string.IsNullOrWhiteSpace(profile.RegionName) ? string.Empty : profile.RegionName;
        Signature = CleanSignature(profile.Signature);
        _factsSource = profile.Source;
        _serverCode = profile.ServerCode;
        _dailyNoteText = profile.DailyNote;
        NoticeText = profile.Note;
        SourceLabel = $"数据来源：{profile.Source} · 更新于 {profile.FetchedUtc.ToLocalTime():HH:mm}";

        Characters.Clear();
        foreach (var character in profile.Characters) Characters.Add(character);

        Facts.Clear();
        foreach (var fact in profile.Facts) Facts.Add(fact);
        SplitFacts();

        OnPropertyChanged(nameof(HasCharacters));
        OnPropertyChanged(nameof(AllCharactersCountText));
        OnPropertyChanged(nameof(AvatarInitial));
        OnPropertyChanged(nameof(FactColumns));
        OnPropertyChanged(nameof(HasFacts));
        OnPropertyChanged(nameof(HasAccountHeader));
        OnPropertyChanged(nameof(FactsTitle));
        OnPropertyChanged(nameof(DailyNoteText));
        IsLoading = false;
    }

    /// <summary>账号页 UID 一键复制：只复制数字，不复制区服文字。</summary>
    [RelayCommand]
    private void CopyUid()
    {
        var digits = new string((RoleUidText ?? string.Empty).Where(char.IsDigit).ToArray());
        if (digits.Length == 0) return;
        try
        {
            System.Windows.Clipboard.SetText(digits);
            StatusText = $"已复制 UID {digits}";
        }
        catch
        {
            StatusText = "复制失败，请手动选中";
        }
    }

    [RelayCommand]
    private void ShowAll()
    {        Page = "all";
        IsDetailOpen = false;
    }

    /// <summary>顶栏返回：逐级退——「全部角色」先回「游戏详情」，详情页以外才退到「我的」。
    /// 以前不管在哪一页都直接 Close()，等于从「全部角色」一步跳回「我的」，把「游戏详情」跳过去了。</summary>
    [RelayCommand]
    private void GoBack()
    {
        if (Page == "all")
        {
            Page = "account";
            return;
        }
        Close();
    }

    /// <summary>开发期截图辅助：直接用当前登录账号打开角色中心，并切到账号详情 / 全部角色 / 角色详情（uid 参数仅为兼容旧截图脚本，已不再用于查询）。</summary>
    public async Task DebugOpenAsync(GameAccount game, string uid, string view)
    {
        await OpenAsync(game, _settings.Cookie, skipQuery: true);
        await DebugShowAsync(uid, view);
    }

    /// <summary>开发期截图辅助：按 gameKey 直接打开某游戏的账号详情（不依赖「我的」页的游戏列表）。</summary>
    public async Task DebugOpenKeyAsync(string key, string uid, string view)
    {
        var game = new MikoMiko.Models.GameAccount
        {
            GameId = key switch { "genshin" => 2, "hkrpg" => 6, "nap" => 8, "bh3" => 1, "nxx" => 4, "bh2" => 3, "hys" => 10, _ => 0 },
            GameName = key switch
            {
                "genshin" => "原神",
                "hkrpg" => "崩坏：星穹铁道",
                "nap" => "绝区零",
                "bh3" => "崩坏3",
                "nxx" => "未定事件簿",
                "bh2" => "崩坏学园2",
                "hys" => "星布谷地",
                "yyjl" => "崩坏：因缘精灵",
                _ => string.Empty,
            },
            Uid = uid,
        };
        await OpenAsync(game, _settings.Cookie, skipQuery: true);
        await DebugShowAsync(uid, view);
    }

    /// <summary>开发期截图辅助：强制刷新当前登录账号的数据后渲染指定页。</summary>
    public async Task DebugShowAsync(string uid, string view)
    {
        if (_game is not null && !IsOpen) await OpenAsync(_game, _settings.Cookie, skipQuery: true);
        _ = uid;
        // 验收脚本可选「走用户真实路径」（缓存直出 + 后台刷新）而不是强制刷新：
        // MIKOMIKO_SHOT_CACHE=1 时按 force:false 加载，和「我的 → 角色管理 → 某游戏」点开的路径一致。
        var force = !string.Equals(Environment.GetEnvironmentVariable("MIKOMIKO_SHOT_CACHE"), "1", StringComparison.Ordinal);
        await LoadAsync(force: force);
        if (string.Equals(view, "all", StringComparison.OrdinalIgnoreCase))
        {
            ShowAll();
        }
        else if (string.Equals(view, "detail", StringComparison.OrdinalIgnoreCase) && Characters.Count > 0)
        {
            await OpenCharacter(Characters[0]);
        }
    }

    [RelayCommand]
    private void GoAccountPage()
    {
        Page = "account";
        IsDetailOpen = false;
    }

    /// <summary>截图辅助：打开第一位角色的详情（他人链路用）。不属于界面绑定的命令，故不再挂 RelayCommand。</summary>
    public async Task DebugOpenCharacterAsync(ShowCharacter? character)
    {
        if (character is not null) await OpenCharacter(character);
    }

    /// <summary>
    /// 角色卡点击 → 角色详情。1.2.00 回归修复：这里必须挂 [RelayCommand] 生成 OpenCharacterCommand，
    /// 否则 XAML 里 Command="{Binding DataContext.OpenCharacterCommand}" 解析为空，点卡片完全没有反应。
    /// </summary>
    /// <summary>详情页「重试读取」：把这位角色从「已尝试」名单里放出来，再走一次官方接口。</summary>
    [RelayCommand]
    private async Task RetryDetail()
    {
        var character = SelectedCharacter;
        if (character is null) return;
        _detailFetched.Remove(character.Id);
        DetailErrorNote = string.Empty;
        StatusText = string.Empty;
        await OpenCharacter(character);
    }

    [RelayCommand]
    private async Task OpenCharacter(ShowCharacter? character)
    {
        if (character is null) return;
        SelectedCharacter = character;
        // 换角色先清掉上一位的失败提示，避免「重试读取」浮在别人的属性面板上。
        DetailErrorNote = string.Empty;
        BuildDetailExtras(character);
        OnPropertyChanged(nameof(ArtifactChipNote));
        OnPropertyChanged(nameof(ArtifactColumns));
        OnPropertyChanged(nameof(HasDetailRightPanel));
        OnPropertyChanged(nameof(DetailCanvasHeight));
        OnPropertyChanged(nameof(ArtifactSectionTitle));
        OnPropertyChanged(nameof(WeaponSectionTitle));
        IsDetailOpen = true;

        // 角色详情同样先吃缓存：预取/上次看过的角色，武器、圣遗物、立绘当场就有，不再空一屏等网络。
        var detailAccount = CurrentCacheKey();
        var detailIsOther = CurrentCacheIsOther();
        var detailCacheFresh = false;
        if (RoleCenterCache.TryLoadCharacter(detailAccount, _gameKey, character.Id, out var cachedDetail, out var detailAge, detailIsOther)
            && cachedDetail.Character is not null)
        {
            MergeDetail(character, cachedDetail.Character);
            SelectedCharacter = null;
            SelectedCharacter = character;
            BuildDetailExtras(character);
            detailCacheFresh = detailAge <= RoleCenterCache.FreshFor;
            // 缓存命中时也要重算圣遗物说明：否则会留下「已穿戴 0 件」这种与下方卡片自相矛盾的旧文案。
            OnPropertyChanged(nameof(ArtifactChipNote));
            OnPropertyChanged(nameof(ArtifactColumns));
            OnPropertyChanged(nameof(HasDetailRightPanel));
            OnPropertyChanged(nameof(DetailCanvasHeight));
            VmTrace($"detail cache hit id={character.Id} age={detailAge.TotalMinutes:F1}min relics={character.Artifacts.Count} fresh={detailCacheFresh}");
        }

        // 没有官方立绘的角色（绝区零只有方形 bust、未定/崩3 只有小图）：用同名官方百科词条的头图当大立绘。
        // 原神例外：官方 character 数据里的整身立绘本身是透明底（750×600），比百科词条那张带浅色底纹的
        // avatar_m 更适合直接铺在页面背景上（深色主题不会出现一块亮白方形），只有缺失时才退回百科大图。
        if (_gameKey is "nap" or "hsr" || string.IsNullOrWhiteSpace(character.SplashUrl))
        {
            var name = character.Name;
            var target = character;
            _ = Task.Run(async () =>
            {
                var art = await WikiService.FindCharacterArtAsync(_gameKey, name).ConfigureAwait(false);
                VmTrace($"art {name}: {(string.IsNullOrWhiteSpace(art) ? "EMPTY" : art)}");
                if (string.IsNullOrWhiteSpace(art)) return;

                // 立绘插队：词条正文几十张原图会把下载并发位占满，大立绘排队就迟迟不上屏。
                try
                {
                    await ImageLoader.LoadPriorityAsync(art).ConfigureAwait(false);
                }
                catch
                {
                }

                VmTrace($"art ready {name}");
                await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    target.SplashUrl = art;
                    if (ReferenceEquals(SelectedCharacter, target))
                    {
                        SelectedCharacter = null;
                        SelectedCharacter = target;
                    }
                });
            });
        }
        else
        {
            // 已经有官方透明底大立绘（原神）：直接把这张图插队预载并重新绑定，图片就位后立刻上屏，
            // 不依赖异步图片队列的排队顺序（否则首次打开会短暂空栏）。
            var art = character.SplashUrl;
            var target = character;
            _ = Task.Run(async () =>
            {
                try
                {
                    await ImageLoader.LoadPriorityAsync(art).ConfigureAwait(false);
                }
                catch
                {
                }

                await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    if (!ReferenceEquals(SelectedCharacter, target)) return;
                    SelectedCharacter = null;
                    SelectedCharacter = target;
                });
            });
        }

        // 百科正文最后再拉：它一次要下几十张原图，放在立绘之后，避免把立绘的图位挤掉。
        _ = LoadWikiRoleAsync(character);

        // 原神的角色详情（立绘 / 武器主副属性 / 圣遗物主副词条）按需向官方 character/detail 取一次；
        // 刚出锅的缓存（30 分钟内）不重复请求，超过就静默再核一遍。
        if (_gameKey != "genshin") return;
        if (detailCacheFresh) return;
        if (character.HasArtifacts && !string.IsNullOrWhiteSpace(character.SplashUrl) && string.IsNullOrWhiteSpace(cachedDetail.Character?.Id)) return;
        var role = _game?.Uid ?? string.Empty;
        var server = !string.IsNullOrWhiteSpace(_serverCode)
            ? _serverCode
            : RoleAccountService.ServerCodeOf(_game?.Server, _game?.Server);
        if (string.IsNullOrWhiteSpace(role) || string.IsNullOrWhiteSpace(server)) return;
        if (!_detailFetched.Add(character.Id)) return;

        IsDetailBusy = true;
        try
        {
            ShowCharacter? detail;
            string error;
            // 验收用：MIKOMIKO_DETAIL_SEED 指向一份已抓到的官方 character/detail 响应时，直接回放这份真实数据，
            // 用于「接口被 1034 风控、暂时取不到」的时段核对版式（数据仍是官方原值，不是编造）。
            var seedPath = Environment.GetEnvironmentVariable("MIKOMIKO_DETAIL_SEED");
            if (!string.IsNullOrWhiteSpace(seedPath) && System.IO.File.Exists(seedPath))
            {
                try
                {
                    using var seedDoc = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(seedPath));
                    detail = seedDoc.RootElement.TryGetProperty("data", out var seedData)
                        && seedData.TryGetProperty("list", out var seedList)
                        && seedList.ValueKind == System.Text.Json.JsonValueKind.Array
                        && seedList.GetArrayLength() > 0
                        ? RoleAccountService.ParseGenshinDetail(seedList[0])
                        : null;
                    error = detail is null ? "回放文件里没有角色数据" : string.Empty;
                }
                catch (Exception seedEx)
                {
                    detail = null;
                    error = "回放文件解析失败：" + seedEx.Message;
                }
            }
            else
            {
                (detail, error) = await RoleAccountService
                    .FetchGenshinDetailAsync(role, server, _settings.Cookie, character.Id, SolveAigisAsync)
                    .ConfigureAwait(false);
            }

            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (detail is null)
                {
                    VmTrace($"detail fail id={character.Id} err={error}");
                    StatusText = error;
                    // 失败不锁死：从「已尝试」里退出来，用户点「重试读取」或重新打开这位角色时会再向官方要一次
                    // （风控 1034 是间歇性的，过一会儿往往就能取到，不能一次失败就永远留空）。
                    _detailFetched.Remove(character.Id);
                    DetailErrorNote = error;
                    OnPropertyChanged(nameof(HasDetailError));
                    return;
                }

                DetailErrorNote = string.Empty;
                OnPropertyChanged(nameof(HasDetailError));

                // 直接补到同一个对象上，列表里那张卡不用重新加载头像。
                MergeDetail(character, detail);
                RoleCenterCache.SaveCharacter(detailAccount, _gameKey, detail, detailIsOther);
                VmTrace($"detail ok id={character.Id} relics={character.Artifacts.Count}");

                SelectedCharacter = null;
                SelectedCharacter = character;
                BuildDetailExtras(character);
                OnPropertyChanged(nameof(ArtifactChipNote));
                OnPropertyChanged(nameof(ArtifactColumns));
        OnPropertyChanged(nameof(HasDetailRightPanel));
        OnPropertyChanged(nameof(DetailCanvasHeight));
            });
        }
        finally
        {
            IsDetailBusy = false;
        }
    }

    /// <summary>把官方 character/detail（或缓存里同一份）补到列表里的同一个角色对象上，只覆盖有值字段。</summary>
    private static void MergeDetail(ShowCharacter target, ShowCharacter detail)
    {
        if (!string.IsNullOrWhiteSpace(detail.SplashUrl)) target.SplashUrl = detail.SplashUrl;
        if (!string.IsNullOrWhiteSpace(detail.WeaponName)) target.WeaponName = detail.WeaponName;
        if (!string.IsNullOrWhiteSpace(detail.WeaponIconUrl)) target.WeaponIconUrl = detail.WeaponIconUrl;
        if (!string.IsNullOrWhiteSpace(detail.WeaponLevelText)) target.WeaponLevelText = detail.WeaponLevelText;
        if (!string.IsNullOrWhiteSpace(detail.WeaponRankText)) target.WeaponRankText = detail.WeaponRankText;
        if (detail.WeaponStats.Count > 0) target.WeaponStats = detail.WeaponStats;
        if (detail.Artifacts.Count > 0) target.Artifacts = detail.Artifacts;
        if (detail.PanelRows.Count > 0) target.PanelRows = detail.PanelRows;
        if (detail.Stats.Count > 0 && target.Stats.Count == 0) target.Stats = detail.Stats;
        if (detail.Talents.Count > 0 && target.Talents.Count == 0) target.Talents = detail.Talents;
        if (detail.Level > 0) target.Level = detail.Level;
        if (detail.Rank > 0) target.Rank = detail.Rank;
        if (detail.Rarity > 0) target.Rarity = detail.Rarity;
        if (!string.IsNullOrWhiteSpace(detail.SubType)) target.SubType = detail.SubType;
        if (!string.IsNullOrWhiteSpace(detail.Element)) target.Element = detail.Element;
        if (!string.IsNullOrWhiteSpace(detail.AccentHex)) target.AccentHex = detail.AccentHex;
        if (detail.Favor > 0) target.Favor = detail.Favor;
    }

    /// <summary>详情页附加数据：命座圆点（6 个，未解锁显示锁）与圣遗物主/副词条标签。</summary>
    private void BuildDetailExtras(ShowCharacter character)
    {
        Constellations.Clear();
        // 只有原神（命座）与星铁（星魂）有 6 个解锁位；其它游戏不虚构这一栏。
        if (_gameKey is "genshin" or "hkrpg")
        {
            var unlocked = Math.Clamp(character.Rank, 0, 6);
            for (var i = 0; i < 6; i++)
            {
                Constellations.Add(new ShowConstellationDot
                {
                    Index = i + 1,
                    Unlocked = i < unlocked,
                    Glyph = i < unlocked ? "✦" : string.Empty,
                });
            }
        }

        OnPropertyChanged(nameof(HasConstellations));

        // 属性两列：接口给了几条就排几条，不给就整块收起。
        StatsLeft.Clear();
        StatsRight.Clear();
        var stats = character.Stats.Where(s => !string.IsNullOrWhiteSpace(s.Label)).ToList();
        for (var i = 0; i < stats.Count && i < 10; i++)
        {
            (i < 5 ? StatsLeft : StatsRight).Add(stats[i]);
        }

        OnPropertyChanged(nameof(HasStats));

        // 两列渲染顺序：按行交错（左列第 1 条、右列第 1 条、左列第 2 条…），视觉上等于两列各自从上到下。
        StatsGrid.Clear();
        var rows = Math.Max(StatsLeft.Count, StatsRight.Count);
        for (var r = 0; r < rows; r++)
        {
            if (r < StatsLeft.Count) StatsGrid.Add(StatsLeft[r]);
            if (r < StatsRight.Count) StatsGrid.Add(StatsRight[r]);
        }

        OnPropertyChanged(nameof(HasStatsRight));

        // 面板两列：优先用官方 selected_properties 的「基础 / 加成 / 最终」三列，没有就退回单值属性行。
        PanelItems.Clear();
        foreach (var row in character.PanelRows)
        {
            PanelItems.Add(row);
        }

        OnPropertyChanged(nameof(HasPanel));

        // 天赋瓦片：最多 6 个，标签 + 等级原样展示。
        TalentTiles.Clear();
        foreach (var talent in character.Talents.Take(6))
        {
            TalentTiles.Add(new TalentTile { Label = talent.Label, Level = talent.Value });
        }

        OnPropertyChanged(nameof(HasTalentTiles));
        OnPropertyChanged(nameof(WeaponAffixBadge));
        OnPropertyChanged(nameof(HasWeaponAffixBadge));
        OnPropertyChanged(nameof(HasFavor));
        OnPropertyChanged(nameof(ElementBadgeText));
        OnPropertyChanged(nameof(HasElementBadge));
        OnPropertyChanged(nameof(StatsEmptyNote));

        MainChips.Clear();
        SubChips.Clear();
        foreach (var artifact in character.Artifacts)
        {
            foreach (var main in artifact.Main)
            {
                if (!string.IsNullOrWhiteSpace(main.Label) && !MainChips.Contains(main.Label)) MainChips.Add(main.Label);
            }
        }

        // 高频副词条：按出现次数排序取前 4 个词条名（不做任何推测性推荐）。
        var freq = new Dictionary<string, int>();
        foreach (var artifact in character.Artifacts)
        {
            foreach (var sub in artifact.Sub)
            {
                if (string.IsNullOrWhiteSpace(sub.Label)) continue;
                freq[sub.Label] = freq.TryGetValue(sub.Label, out var n) ? n + 1 : 1;
            }
        }

        foreach (var pair in freq.OrderByDescending(p => p.Value).ThenBy(p => p.Key).Take(4))
        {
            SubChips.Add(pair.Key);
        }

        OnPropertyChanged(nameof(HasMainChips));
        OnPropertyChanged(nameof(HasSubChips));
        OnPropertyChanged(nameof(ArtifactColumns));
        OnPropertyChanged(nameof(HasDetailRightPanel));
        OnPropertyChanged(nameof(DetailCanvasHeight));

        // 武器和圣遗物图标是详情页的「实物图」，首页信息流几千张图会把普通加载位占满，
        // 这里统一插队预载，保证详情页一打开图标就位（图片本身仍是官方 ItemIcon 原图）。
        var icons = new List<string>();
        if (!string.IsNullOrWhiteSpace(character.WeaponIconUrl)) icons.Add(character.WeaponIconUrl);
        foreach (var artifact in character.Artifacts)
        {
            if (!string.IsNullOrWhiteSpace(artifact.IconUrl)) icons.Add(artifact.IconUrl);
        }

        if (icons.Count == 0) return;
        _ = Task.Run(async () =>
        {
            foreach (var url in icons)
            {
                try
                {
                    await ImageLoader.LoadPriorityAsync(url).ConfigureAwait(false);
                }
                catch
                {
                }
            }

            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(SelectedCharacter, character)) return;
                SelectedCharacter = null;
                SelectedCharacter = character;
            });
        });
    }

    /// <summary>
    /// 详情页立绘的最大显示尺寸：原神 / 星铁 / 崩坏3 的官方图是整张立绘或官方卡面，可以放大铺满；
    /// 绝区零、未定、崩学2 官方公开渠道只给方形头像/胸像（≤300px），放大只会变糊，按原尺寸上限显示。
    /// </summary>
    public double HeroArtMaxWidth => _gameKey is "genshin" or "hkrpg" or "bh3" ? 4000 : 300;
    public double HeroArtMaxHeight => _gameKey is "genshin" or "hkrpg" or "bh3" ? 4000 : 420;

    /// <summary>立绘容器的高度上限：小图游戏不把卡片拉成一整块空白。</summary>
    public double HeroArtPanelMaxHeight => _gameKey is "genshin" or "hkrpg" or "bh3" ? 4000 : 340;

    public string WeaponSectionTitle => "武器";

    public string ArtifactSectionTitle => _gameKey switch
    {
        "hkrpg" => "遗器",
        "nap" => "驱动盘",
        _ => "圣遗物"
    };

    public string ArtifactChipNote
    {
        get
        {
            var count = SelectedCharacter?.Artifacts.Count ?? 0;
            var what = ArtifactSectionTitle;
            // 一件都没有：如实说接口没返回，不要写成「已穿戴 0 件」这种像是有数据的样子。
            if (count <= 0)
                return $"接口没有返回这件角色已穿戴的{what}明细（官方公开战绩接口不提供）。";
            // 崩3 圣痕这类接口不带词条：说清已穿戴几件，不假装有词条标签。
            if (!HasMainChips && !HasSubChips)
                return $"已穿戴 {count} 件{what}（接口只给名称、等级与星级，{what}词条不对公开战绩接口开放）。";
            return $"标签取自这 {count} 件已穿戴{what}的真实词条，不含推测推荐。";
        }
    }
    /// <summary>底部圣遗物横排的列数：星铁是 6 件（头/手/躯干/脚/位面球/连结绳），原神与绝区零是 5 件。</summary>
    public int ArtifactColumns => SelectedCharacter is { } c && c.Artifacts.Count > 5 ? 6 : 5;

    /// <summary>右侧「武器 + 圣遗物词条」栏是否有真实内容；没有就把这一栏整列收起，让属性/百科栏吃满。</summary>
    public bool HasDetailRightPanel => SelectedCharacter is { HasWeapon: true } || SelectedCharacter is { HasArtifacts: true };

    /// <summary>详情页画布高度：没有武器/圣遗物的游戏不需要给底部圣遗物留高度，画布跟着收短，避免大片空白。</summary>
    public double DetailCanvasHeight => HasDetailRightPanel ? 752 : 606;


    public bool HasMainChips => MainChips.Count > 0;
    public bool HasSubChips => SubChips.Count > 0;

    [RelayCommand]
    private void CloseCharacter() => IsDetailOpen = false;

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (_game is null) return;
        await LoadAsync(force: true);
    }

    [RelayCommand]
    private void Close()
    {
        IsOpen = false;
        IsDetailOpen = false;
        Page = "account";
        CloseRequested?.Invoke();
    }

    // ================= 详情页往下滑的「百科 / WIKI」区（第二个区域，允许滚动） =================

    public List<WikiChannel> WikiChannels { get; private set; } = new();
    public List<WikiEntry> WikiEntries { get; private set; } = new();
    public List<WikiBlock> WikiBlocks { get; private set; } = new();

    [ObservableProperty] private WikiChannel? _wikiChannel;
    [ObservableProperty] private string _wikiState = string.Empty;
    [ObservableProperty] private string _wikiTitle = string.Empty;
    [ObservableProperty] private string _wikiDetailNote = string.Empty;
    [ObservableProperty] private bool _wikiDetailOpen;
    [ObservableProperty] private bool _wikiBusy;
    [ObservableProperty] private string _wikiSiteName = string.Empty;

    public bool HasWikiChannels => WikiChannels.Count > 0;
    public bool HasWikiEntries => WikiEntries.Count > 0;
    public bool HasWikiBlocks => WikiBlocks.Count > 0;
    public bool ShowWikiEntries => HasWikiEntries && !WikiDetailOpen;
    /// <summary>展开后按钮变成「关闭全部词条」，点它收回成 14 个。</summary>
    public bool ShowWikiMore => !WikiDetailOpen && (_wikiExpanded || _allEntries.Count > WikiPreviewCap);
    public bool HasMoreWikiEntries => _allEntries.Count > WikiEntries.Count;
    public string WikiMoreText => _wikiExpanded ? "关闭全部词条" : "查看全部词条";

    /// <summary>详情页的百科词条每次先只铺 14 个，「查看全部词条」才展开剩下的。</summary>
    private const int WikiPreviewCap = 14;

    /// <summary>当前频道的全部词条（未过滤）。</summary>
    private List<WikiEntry> _channelEntries = new();
    /// <summary>当前搜索词匹配出的全部词条（未截断）。</summary>
    private List<WikiEntry> _allEntries = new();
    private bool _wikiExpanded;

    /// <summary>百科词条搜索框：输入即时过滤当前频道的词条标题。</summary>
    [ObservableProperty] private string _wikiSearchText = string.Empty;

    public bool HasWikiSearch => !string.IsNullOrWhiteSpace(WikiSearchText);

    /// <summary>搜索框自己也要在「一个都没匹配上」时继续显示，否则用户没法清掉搜索词。</summary>
    public bool ShowWikiTools => !WikiDetailOpen && (HasWikiEntries || HasWikiSearch);

    public string WikiSearchEmptyText => HasWikiSearch && !HasWikiEntries
        ? $"没有找到匹配「{WikiSearchText.Trim()}」的词条"
        : string.Empty;

    partial void OnWikiSearchTextChanged(string value)
    {
        // 边输边过滤：搜索时总是从头铺前 14 个匹配项，清空即恢复当前频道。
        _wikiExpanded = false;
        RenderWikiEntries();
    }

    partial void OnWikiDetailOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowWikiEntries));
        OnPropertyChanged(nameof(ShowWikiMore));
        OnPropertyChanged(nameof(ShowWikiTools));
        OnPropertyChanged(nameof(ShowHeaderBar));
    }

    partial void OnIsDetailOpenChanged(bool value) => OnPropertyChanged(nameof(ShowHeaderBar));

    /// <summary>顶栏（原神/等级/UID/缓存/刷新/✕）只在账号页与全部角色页出现；角色详情页、百科词条页都不显示。</summary>
    public bool ShowHeaderBar => !IsDetailOpen && !WikiDetailOpen;
    public bool WikiNativeMode => !WikiService.NeedsWebView(_gameKey);
    public bool WikiWebMode => WikiService.NeedsWebView(_gameKey);
    public string WikiWebUrl => WikiService.SiteUrlOf(_gameKey);
    public string WikiHint => WikiNativeMode
        ? "数据来自米哈游官方 wiki 只读接口，按频道翻词条。"
        : "崩坏学园2 官方没有开放的百科数据接口，下面内嵌的是米游社崩坏学园2 社区页面（软件内浏览，不跳浏览器）；该页面前端在软件内不渲染时这一块会如实留白，不伪造任何百科内容。";

    /// <summary>百科区的界面线程调度器：优先用视图所属的 Dispatcher（截图进程里有多个 Dispatcher，不能用 Application.Current 盲取）。</summary>
    private static System.Windows.Threading.Dispatcher? UiDispatcher =>
        Views.GameRoleCenterView.UiDispatcher ?? System.Windows.Application.Current?.Dispatcher;

    private static void Ui(Action action)
    {
        var dispatcher = UiDispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) { action(); return; }
        dispatcher.Invoke(action);
    }

    private void SetChannels(List<WikiChannel> list) => Ui(() =>
    {
        WikiChannels = list;
        OnPropertyChanged(nameof(WikiChannels));
        OnPropertyChanged(nameof(HasWikiChannels));
    });

    private void SetEntries(List<WikiEntry> list, int cap = 0) => Ui(() =>
    {
        _channelEntries = list;
        _wikiExpanded = cap <= 0;
        RenderWikiEntries();
    });

    /// <summary>按搜索词过滤当前频道词条；没展开时只铺前 14 个。</summary>
    private void RenderWikiEntries()
    {
        var query = (WikiSearchText ?? string.Empty).Trim();
        var matched = query.Length == 0
            ? _channelEntries.ToList()
            : _channelEntries.Where(e => (e.Title ?? string.Empty)
                .Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        _allEntries = matched;
        WikiEntries = !_wikiExpanded && matched.Count > WikiPreviewCap
            ? matched.Take(WikiPreviewCap).ToList()
            : matched;

        OnPropertyChanged(nameof(WikiEntries));
        OnPropertyChanged(nameof(HasWikiEntries));
        OnPropertyChanged(nameof(ShowWikiEntries));
        OnPropertyChanged(nameof(HasMoreWikiEntries));
        OnPropertyChanged(nameof(WikiMoreText));
        OnPropertyChanged(nameof(ShowWikiMore));
        OnPropertyChanged(nameof(HasWikiSearch));
        OnPropertyChanged(nameof(ShowWikiTools));
        OnPropertyChanged(nameof(WikiSearchEmptyText));
    }

    /// <summary>词条多的时候先铺前 14 个，点「查看全部词条」展开其余、再点「关闭全部词条」收回成 14 个。</summary>
    [RelayCommand]
    private void ShowAllWikiEntries() => Ui(() =>
    {
        _wikiExpanded = !_wikiExpanded;
        RenderWikiEntries();
    });

    private void SetBlocks(List<WikiBlock> list) => Ui(() =>
    {
        // 空图片块（没有 URL）和空文本块会把正文顶出一大片空白，这里直接剔掉。
        WikiBlocks = list.Where(b => !(b.IsImage && string.IsNullOrWhiteSpace(b.ImageUrl))
                                     && !(string.IsNullOrWhiteSpace(b.Text) && string.IsNullOrWhiteSpace(b.Value)
                                          && string.IsNullOrWhiteSpace(b.ImageUrl))).ToList();
        OnPropertyChanged(nameof(WikiBlocks));
        OnPropertyChanged(nameof(HasWikiBlocks));
    });

    private void ResetWiki()
    {
        SetChannels(new List<WikiChannel>());
        SetEntries(new List<WikiEntry>());
        SetBlocks(new List<WikiBlock>());
        Ui(() =>
        {
            WikiChannel = null;
            WikiSearchText = string.Empty;
            WikiTitle = string.Empty;
            WikiDetailNote = string.Empty;
            WikiDetailOpen = false;
            WikiState = string.Empty;
            WikiSiteName = WikiService.SiteNameOf(_gameKey);
            OnPropertyChanged(nameof(WikiNativeMode));
            OnPropertyChanged(nameof(WikiWebMode));
            OnPropertyChanged(nameof(WikiWebUrl));
            OnPropertyChanged(nameof(WikiHint));
        });
    }

    [RelayCommand]
    private async Task LoadWikiAsync()
    {
        if (_game is null) return;
        if (WikiWebMode)
        {
            Ui(() => WikiState = "崩坏学园2 使用内嵌官方社区页面（下方区域）。");
            return;
        }

        Ui(() => WikiState = "正在读取官方百科…");
        try
        {
            var channels = await WikiService.GetChannelsAsync(_gameKey).ConfigureAwait(false);
            VmTrace($"wiki channels n={channels.Count}");
            SetChannels(channels);
            if (channels.Count == 0)
            {
                Ui(() => WikiState = "这款游戏的官方百科这次没有返回频道（接口无响应或被网络拦截），可以点「重新读取百科」再试。");
                return;
            }

            await SelectChannelCoreAsync(channels[0]).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            VmTrace($"wiki ex {ex.GetType().Name}: {ex.Message}");
            Ui(() => WikiState = $"百科读取失败，点「重新读取百科」再试一次（{ex.GetType().Name}）。");
        }
    }

    [RelayCommand]
    private Task SelectWikiChannelAsync(WikiChannel? channel) => SelectChannelCoreAsync(channel);

    private async Task SelectChannelCoreAsync(WikiChannel? channel)
    {
        if (channel is null || _game is null) return;
        Ui(() =>
        {
            WikiChannel = channel;
            WikiDetailOpen = false;
            WikiSearchText = string.Empty;
            WikiState = $"正在读取「{channel.Name}」词条…";
        });
        SetBlocks(new List<WikiBlock>());

        var entries = await WikiService.GetEntriesAsync(_gameKey, channel.Id).ConfigureAwait(false);
        VmTrace($"wiki entries ch={channel.Id} n={entries.Count}");
        SetEntries(entries, WikiPreviewCap);
        Ui(() => WikiState = entries.Count == 0
            ? $"「{channel.Name}」这次没有返回词条，换个频道或点「重新读取百科」试试。"
            : $"「{channel.Name}」共 {entries.Count} 个词条，点词条直接看正文。");
    }

    [RelayCommand]
    private async Task OpenWikiEntryAsync(WikiEntry? entry)
    {
        if (entry is null || _game is null) return;
        Ui(() => WikiDetailNote = "正在读取词条正文…");
        try
        {
            var (title, hero, note, blocks) = await WikiService.GetEntryAsync(_gameKey, entry.Id).ConfigureAwait(false);
            var list = new List<WikiBlock>();
            if (!string.IsNullOrWhiteSpace(hero)) list.Add(new WikiBlock { Kind = "image", ImageUrl = hero });
            list.AddRange(blocks);
            // 正文里如果又出现一次与词条同名的一级标题，卡片头已经显示过，去掉重复的那一块。
            var head = string.IsNullOrWhiteSpace(title) ? entry.Title : title;
            list.RemoveAll(b => b.IsTitle && string.Equals(b.Text?.Trim(), head.Trim(), StringComparison.Ordinal));

            VmTrace($"wiki entry {entry.Id} blocks={list.Count} note={note}");
            SetBlocks(list);
            Ui(() =>
            {
                WikiTitle = head;
                WikiDetailNote = list.Count == 0
                    ? (string.IsNullOrWhiteSpace(note) ? "这个词条正文这次没有解析出内容。" : note)
                    : note;
                WikiDetailOpen = true;
            });
        }
        catch (Exception ex)
        {
            VmTrace($"wiki entry ex {ex.GetType().Name}: {ex.Message}");
            Ui(() =>
            {
                WikiDetailNote = "词条正文读取失败，可以再点一次这个词条。";
                WikiDetailOpen = true;
            });
        }
    }

    [RelayCommand]
    private void CloseWikiEntry()
    {
        Ui(() =>
        {
            WikiDetailOpen = false;
            WikiDetailNote = string.Empty;
        });
        SetBlocks(new List<WikiBlock>());
    }

    /// <summary>开发期截图辅助：等百科首屏就绪后打开第一个词条（用于验收截图，不影响正常使用）。</summary>
    public async Task DebugOpenWikiEntryAsync()
    {
        VmTrace("wiki debug entry start");
        for (var i = 0; i < 90 && WikiEntries.Count == 0; i++) await Task.Delay(300);
        VmTrace($"wiki debug entry ready n={WikiEntries.Count}");
        if (WikiEntries.Count > 0) await OpenWikiEntryAsync(WikiEntries[0]);
    }

    /// <summary>
    /// 「我的角色」为空时在后台自动重试：官方战绩接口（原神 / 星铁 / 绝区零）对第三方的 1034 风控多为短时限流，
    /// 隔几十秒到几分钟再试常能放行。取到就静默替换并落盘缓存，取不到保持现有说明，不影响其它内容。
    /// </summary>
    private void ScheduleCharacterRetry()
    {
        if (_isOther || !IsLoggedIn) return;
        if (_gameKey is not ("genshin" or "hkrpg" or "nap")) return;
        if (Characters.Count > 0) return;

        _retryCts?.Cancel();
        var cts = new System.Threading.CancellationTokenSource();
        _retryCts = cts;
        var delays = new[] { TimeSpan.FromSeconds(45), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4) };
        _ = RetryCharactersAsync(delays, cts.Token);
    }

    private async Task RetryCharactersAsync(TimeSpan[] delays, System.Threading.CancellationToken token)
    {
        var app = System.Windows.Application.Current;
        if (app is null) return;

        foreach (var delay in delays)
        {
            try { await Task.Delay(delay, token).ConfigureAwait(false); }
            catch { return; }
            if (token.IsCancellationRequested) return;

            var stillEmpty = await app.Dispatcher.InvokeAsync(
                () => IsOpen && !_isOther && Characters.Count == 0).Task.ConfigureAwait(false);
            if (!stillEmpty) return;

            VmTrace("background retry characters");
            try
            {
                await app.Dispatcher.InvokeAsync(async () => await LoadAsync(force: true)).Task.Unwrap()
                    .ConfigureAwait(false);
            }
            catch
            {
                // 重试失败保持原样，等下一轮。
            }

            if (token.IsCancellationRequested) return;
            var filled = await app.Dispatcher.InvokeAsync(() => Characters.Count > 0).Task.ConfigureAwait(false);
            if (filled)
            {
                VmTrace($"background retry ok chars={Characters.Count}");
                return;
            }
        }
    }
}


