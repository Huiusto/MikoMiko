using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MikoMiko.Models;

namespace MikoMiko.Services;

/// <summary>
/// 角色中心的数据链路：登录态 → getGameRecordCard 取该账号在各游戏的绑定角色
/// （role_id / server / level / nickname）→ 官方 game_record 接口（DS2 + Cookie + 设备头，
/// 遇 retcode 1034 弹极验、带 x-rpc-aigis 重试，最多 3 次）→ 同一账号的公开展示栏补角色细节。
/// 全过程不需要用户输入 UID：登录哪个米游社账号就看哪个账号的数据。
///
/// 1.2.00 修好的根因：战绩接口必须带米游社认可的 <c>x-rpc-device_fp</c>（这里用已注册的
/// 38d81cf895d43）。此前用 0000000000000 会被判定设备不合法，原神返回 5003、星穹铁道返回 10041，
/// 因此只有本来就宽松的星铁/绝区零偶尔能出数据。
/// </summary>
public static class RoleAccountService
{
    private const string RecordHost = "https://api-takumi-record.mihoyo.com";
    private const int MaxAigisRetries = 3;

    /// <summary>官方战绩接口的结果：成功时 Facts / Characters / DailyNote 为真实字段，失败时带上 retcode 与中文原因。</summary>
    public sealed class OfficialResult
    {
        public bool Ok { get; set; }
        public string GameKey { get; set; } = string.Empty;
        public List<ShowStat> Facts { get; set; } = new();
        public List<ShowCharacter> Characters { get; set; } = new();
        public string DailyNote { get; set; } = string.Empty;
        public string RoleNickname { get; set; } = string.Empty;
        public int RoleLevel { get; set; }
        public string RoleRegion { get; set; } = string.Empty;
        /// <summary>该游戏「角色明细取到什么 / 取不到什么」的一句话口径，直接展示在数据来源条下面。</summary>
        public string DetailNote { get; set; } = string.Empty;
        public int Retcode { get; set; }
        public string Message { get; set; } = string.Empty;
        public int AigisRounds { get; set; }
        public bool AigisCancelled { get; set; }
        public List<string> Log { get; set; } = new();
    }

    public static string GameKeyOf(int gameId) => gameId switch
    {
        1 => "bh3",
        2 => "genshin",
        3 => "bh2",
        4 => "nxx",
        6 => "hkrpg",
        8 => "nap",
        10 => "hys",
        _ => string.Empty
    };

    public static string GameKeyOf(MiHoYoLoginService.GameRecordCard card)
    {
        var byId = GameKeyOf(card.GameId);
        if (!string.IsNullOrWhiteSpace(byId)) return byId;
        var name = card.GameName ?? string.Empty;
        if (name.Contains("星穹铁道", StringComparison.Ordinal)) return "hkrpg";
        if (name.Contains("绝区零", StringComparison.Ordinal)) return "nap";
        if (name.Contains("原神", StringComparison.Ordinal)) return "genshin";
        if (name.Contains("崩坏3", StringComparison.Ordinal)) return "bh3";
        if (name.Contains("崩坏学园", StringComparison.Ordinal)) return "bh2";
        if (name.Contains("未定", StringComparison.Ordinal)) return "nxx";
        if (name.Contains("星布谷地", StringComparison.Ordinal)) return "hys";
        return string.Empty;
    }

    public static string LabelOf(string gameKey) => gameKey switch
    {
        "genshin" => "原神",
        "hkrpg" => "星穹铁道",
        "nap" => "绝区零",
        "bh3" => "崩坏3",
        "bh2" => "崩坏学园2",
        "nxx" => "未定事件簿",
        "hys" => "星布谷地",
        _ => "该游戏"
    };

    /// <summary>等待一个任务，超时或抛异常都返回兜底值（页面永远能出结果，不会一直转圈）。</summary>
    private static async Task<T> AwaitOrFallbackAsync<T>(Task<T> task, int timeoutMs, T fallback)
    {
        try
        {
            return await task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).ConfigureAwait(false);
        }
        catch
        {
            return fallback;
        }
    }

    /// <summary>从 Cookie 里取米游社账号 ID（ltuid_v2 → ltuid → account_id → stuid）。</summary>
    public static string AccountUid(string cookie)
    {
        foreach (var key in new[] { "ltuid_v2", "ltuid", "account_id", "stuid" })
        {
            var value = SignService.CookieValue(cookie, key);
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }

        return string.Empty;
    }

    /// <summary>
    /// 读当前登录账号在该游戏的全部可展示数据。返回 null 时 Error 是可直接展示给用户的中文原因。
    /// </summary>
    public static async Task<(ShowcaseProfile? Profile, string Error)> FetchAsync(
        string gameKey,
        string cookie,
        Func<string, Task<(string? Header, string? Message)>> solveAigis,
        bool force = false)
    {
        if (string.IsNullOrWhiteSpace(cookie))
            return (null, "未登录：请到「我的」页登录米游社账号后再查看角色数据");

        var accountUid = AccountUid(cookie);
        if (accountUid.Length == 0)
            return (null, "登录信息不完整：Cookie 里没有账号 ID（ltuid / account_id），请到「我的」页重新登录");

        var (ok, cards, cardError) = await new MiHoYoLoginService().GetRecordCardsWithStateAsync(cookie, accountUid).ConfigureAwait(false);
        if (!ok) return (null, cardError);

        if (string.IsNullOrWhiteSpace(gameKey))
            return (null, "这款游戏没有单独的米游社战绩卡片，请在对应的主游戏页查看账号数据");

        var label = LabelOf(gameKey);
        var bound = cards.Where(c => GameKeyOf(c) == gameKey).ToList();
        if (bound.Count == 0) return (null, $"该账号未绑定{label}角色");

        var card = bound.FirstOrDefault(c => c.HasRole) ?? bound[0];
        if (!card.HasRole || string.IsNullOrWhiteSpace(card.RoleUid))
            return (null, $"该账号未绑定{label}角色");

        // 官方战绩接口为主：账号页只读官方数据，不再额外等第三方公开展示栏
        // （第三方站点偶尔长时间无响应，会把整页拖在「读取中」）。
        var officialTask = FetchOfficialAsync(gameKey, card, cookie, solveAigis);
        Task<(ShowcaseProfile? Profile, string Error)> enkaTask = Task.FromResult<(ShowcaseProfile?, string)>((null, string.Empty));

        OfficialResult official;
        ShowcaseProfile? enka = null;
        var enkaError = string.Empty;
        // 两条链路各自设上限：任何一个外网接口（官方风控 / 展示栏站点）慢或挂住，
        // 都不能把整页卡在「读取中」。官方链路先等，展示栏只等一小会儿。
        Trace("fetch: card ok, 起两条链路");
        var officialFallback = new OfficialResult { GameKey = gameKey, Message = "官方战绩接口超时（长时间无响应）" };
        var enkaFallback = (Profile: (ShowcaseProfile?)null, Error: string.Empty);
        official = await AwaitOrFallbackAsync(officialTask, 22000, officialFallback).ConfigureAwait(false);
        Trace($"fetch: official 返回 chars={official.Characters.Count} rc={official.Retcode}");
        var enkaResult = await AwaitOrFallbackAsync(enkaTask, 9000, enkaFallback).ConfigureAwait(false);
        Trace("fetch: enka 返回");
        enka = enkaResult.Profile;
        enkaError = enkaResult.Error;

        var profile = enka ?? new ShowcaseProfile { GameKey = gameKey, Uid = card.RoleUid };
        profile.GameKey = gameKey;
        profile.Uid = card.RoleUid;

        // 昵称 / 等级 / 区服：战绩卡片优先，卡片没写的用官方接口的 role 兜底。
        var nickname = !string.IsNullOrWhiteSpace(card.Nickname) ? card.Nickname : official.RoleNickname;
        var level = card.Level > 0 ? card.Level : official.RoleLevel;
        var regionName = !string.IsNullOrWhiteSpace(card.RegionName) ? card.RegionName : official.RoleRegion;
        if (!string.IsNullOrWhiteSpace(nickname)) profile.Nickname = nickname;
        if (level > 0) profile.Level = level;
        if (!string.IsNullOrWhiteSpace(regionName)) profile.RegionName = regionName;
        profile.ServerCode = !string.IsNullOrWhiteSpace(regionName) ? ServerCodeOf(card.Region, regionName) : ServerCodeOf(card.Region, string.Empty);
        profile.FetchedUtc = DateTime.UtcNow;

        // 角色：原神 / 星铁 / 绝区零 / 崩坏3 / 未定都能从官方战绩接口直接读到；
        // 展示栏（Enka）能给已穿戴的圣遗物细节，但只有原神/星铁/绝区零支持，且需要该账号公开。
        var officialChars = official.Characters;
        if (gameKey == "genshin")
        {
            // 原神走官方：角色列表带武器，展示栏对国服低等级号常常是空的。
            if (officialChars.Count > 0) profile.Characters = officialChars;
            else if (enka is not null && enka.Characters.Count > 0) profile.Characters = enka.Characters;
        }
        else
        {
            var showcaseChars = enka?.Characters ?? new List<ShowCharacter>();
            if (showcaseChars.Count > 0)
            {
                profile.Characters = MergeCharacters(showcaseChars, officialChars);
            }
            else if (officialChars.Count > 0)
            {
                profile.Characters = officialChars;
            }
        }

        if (string.IsNullOrWhiteSpace(profile.Signature) && enka is not null) profile.Signature = enka.Signature;
        if (profile.WorldLevel == 0 && enka is not null) profile.WorldLevel = enka.WorldLevel;

        // 账号数据：米游社战绩卡片的官方统计优先，其后补官方接口与展示栏多出来的字段。
        var facts = new List<ShowStat>();
        void AddFact(string? factLabel, string? value)
        {
            if (string.IsNullOrWhiteSpace(factLabel) || string.IsNullOrWhiteSpace(value)) return;
            var factLabel2 = NormalizeFactLabel(factLabel!);
            if (factLabel2.Length == 0) return;
            if (facts.Any(f => string.Equals(f.Label, factLabel2, StringComparison.Ordinal))) return;
            facts.Add(new ShowStat(factLabel2, value!));
        }

        foreach (var stat in card.Stats) AddFact(stat.Label, stat.Value);
        foreach (var fact in official.Facts) AddFact(fact.Label, fact.Value);
        if (enka is not null) foreach (var fact in enka.Facts) AddFact(fact.Label, fact.Value);
        profile.Facts = facts;

        // 官方接口成功时把角色明细落盘；下次接口被风控（1034）时还能把上次读到的真实数据摆出来，
        // 而不是给用户一片空白。
        if (official.Characters.Count > 0)
        {
            SaveRoleCache(gameKey, card.RoleUid, official.Characters);
        }
        else if (profile.Characters.Count == 0)
        {
            var (cached, cachedAt) = LoadRoleCache(gameKey, card.RoleUid);
            if (cached.Count > 0)
            {
                profile.Characters = cached;
                profile.CacheNote = $"角色明细是 {cachedAt.ToLocalTime():MM-dd HH:mm} 读取成功后的本地缓存";
            }
        }

        profile.DailyNote = official.DailyNote;
        profile.Source = BuildSource(official, enka is not null);
        profile.Note = BuildNote(gameKey, label, official, enka is not null, enkaError, card);
        if (!string.IsNullOrWhiteSpace(profile.CacheNote))
        {
            profile.Note = string.IsNullOrWhiteSpace(profile.Note)
                ? profile.CacheNote + "，其余字段如实留白。"
                : profile.Note + " " + profile.CacheNote + "。";
            profile.Source = profile.Source + " + 本地缓存";
        }

        return (profile, string.Empty);
    }

    /// <summary>
    /// 读取「他人」在某款游戏的公开战绩：卡片来自按对方 uid 拉到的 getGameRecordCard，
    /// 明细走官方 game_record 公开接口（DS2 + 完整设备头，与本人链路同一套签名）。
    /// 不接入第三方展示栏（Enka）：它依赖本人登录态，给他人取数不安全也不可靠。
    /// </summary>
    public sealed class OtherFetchResult
    {
        public ShowcaseProfile? Profile { get; set; }
        public int Retcode { get; set; }
        public string Message { get; set; } = string.Empty;
        /// <summary>对方未公开该游戏战绩 / 无权限查看（10003、10041、10001、5003 或接口无任何明细）。</summary>
        public bool IsPrivate { get; set; }
    }

    public static async Task<OtherFetchResult> FetchOtherAsync(
        MiHoYoLoginService.GameRecordCard? card,
        string cookie,
        Func<string, Task<(string? Header, string? Message)>> solveAigis)
    {
        var result = new OtherFetchResult();
        if (card is null) { result.IsPrivate = true; result.Message = "对方没有绑定这款游戏"; return result; }

        var gameKey = GameKeyOf(card);
        if (string.IsNullOrWhiteSpace(gameKey))
        {
            result.IsPrivate = true;
            result.Message = "这款游戏暂不支持查看战绩";
            return result;
        }

        var label = LabelOf(gameKey);
        var official = await FetchOfficialAsync(gameKey, card, cookie, solveAigis).ConfigureAwait(false);
        result.Retcode = official.Retcode;
        result.Message = official.Message;

        var profile = new ShowcaseProfile
        {
            GameKey = gameKey,
            Uid = card.RoleUid,
            Nickname = !string.IsNullOrWhiteSpace(card.Nickname) ? card.Nickname : official.RoleNickname,
            Level = card.Level > 0 ? card.Level : official.RoleLevel,
            RegionName = !string.IsNullOrWhiteSpace(card.RegionName) ? card.RegionName : official.RoleRegion,
            ServerCode = !string.IsNullOrWhiteSpace(card.Region) ? ServerCodeOf(card.Region, card.RegionName) : string.Empty,
            FetchedUtc = DateTime.UtcNow,
        };

        var facts = new List<ShowStat>();
        void AddFact(string? factLabel, string? value)
        {
            if (string.IsNullOrWhiteSpace(factLabel) || string.IsNullOrWhiteSpace(value)) return;
            var norm = NormalizeFactLabel(factLabel!);
            if (norm.Length == 0) return;
            if (facts.Any(f => string.Equals(f.Label, norm, StringComparison.Ordinal))) return;
            facts.Add(new ShowStat(norm, value!));
        }

        foreach (var stat in card.Stats) AddFact(stat.Label, stat.Value);
        foreach (var fact in official.Facts) AddFact(fact.Label, fact.Value);
        profile.Facts = facts;

        // 他人明细只采用官方公开接口返回的角色；第三方展示栏不接入。
        profile.Characters = official.Characters;
        profile.DailyNote = official.DailyNote;
        profile.Source = official.Ok ? "官方战绩接口" : "米游社战绩卡片";

        // 隐私 / 风控判定：这些 retcode 表示对方没公开或当前无权访问，页面要明确提示，不冒充有数据。
        var privateCodes = new HashSet<int> { 10003, 10041, 10001, 5003 };
        var looksPrivate = privateCodes.Contains(official.Retcode)
            || (!official.Ok && official.Characters.Count == 0 && facts.Count == 0);
        result.IsPrivate = looksPrivate;

        if (!looksPrivate)
        {
            var notes = new List<string>();
            if (!string.IsNullOrWhiteSpace(official.DetailNote)) notes.Add(official.DetailNote);
            if (!card.IsPublic) notes.Add("该角色在米游社里没有设为公开，部分明细可能读不到。");
            profile.Note = string.Join(" ", notes);
        }
        else
        {
            profile.Note = official.Retcode switch
            {
                10003 => "对方没有公开这款游戏的详细战绩，这里只能看到绑定角色信息。",
                10041 => "米游社限制了该账号的战绩访问，详细信息不可读。",
                10001 => "读取需要有效登录态，请先在「我的」页登录米游社。",
                5003 => "该角色在渠道服（世界树），米游社对外接口不开放角色明细。",
                _ => "官方战绩接口这次没有返回可读明细，这块如实留白。"
            };
        }

        result.Profile = profile;
        return result;
    }

    // ---------- 角色明细本地缓存（接口被风控时兜底，仍是同一账号的真实数据） ----------

    private static string RoleCacheFile(string gameKey, string uid)
    {
        var dir = System.IO.Path.Combine(SettingsService.CacheDirectory, "role");
        try { System.IO.Directory.CreateDirectory(dir); } catch { }
        var safe = new string((gameKey + "-" + uid).Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_').ToArray());
        return System.IO.Path.Combine(dir, safe + ".json");
    }

    private sealed class RoleCachePayload
    {
        public DateTime SavedUtc { get; set; }
        public List<ShowCharacter> Characters { get; set; } = new();
    }

    private static void SaveRoleCache(string gameKey, string uid, List<ShowCharacter> characters)
    {
        try
        {
            var payload = new RoleCachePayload { SavedUtc = DateTime.UtcNow, Characters = characters };
            System.IO.File.WriteAllText(RoleCacheFile(gameKey, uid),
                System.Text.Json.JsonSerializer.Serialize(payload));
        }
        catch
        {
            // 缓存失败不影响主流程。
        }
    }

    private static (List<ShowCharacter> Characters, DateTime SavedUtc) LoadRoleCache(string gameKey, string uid)
    {
        try
        {
            var path = RoleCacheFile(gameKey, uid);
            if (!System.IO.File.Exists(path)) return (new List<ShowCharacter>(), default);
            var payload = System.Text.Json.JsonSerializer.Deserialize<RoleCachePayload>(System.IO.File.ReadAllText(path));
            if (payload is null || payload.Characters.Count == 0) return (new List<ShowCharacter>(), default);
            // 超过 7 天的缓存不再当作真实数据展示。
            if (DateTime.UtcNow - payload.SavedUtc > TimeSpan.FromDays(7)) return (new List<ShowCharacter>(), default);
            return (payload.Characters, payload.SavedUtc);
        }
        catch
        {
            return (new List<ShowCharacter>(), default);
        }
    }

    /// <summary>
    /// 展示栏角色与官方角色按 id 合并：展示栏有圣遗物/天赋细节，官方接口有「官方昵称 + 武器 + 命座」，
    /// 两边都有的字段以官方接口为准（更贴近游戏内当前状态），只在展示栏存在的角色保留原样。
    /// </summary>
    private static List<ShowCharacter> MergeCharacters(List<ShowCharacter> showcase, List<ShowCharacter> official)
    {
        if (official.Count == 0) return showcase;
        var result = new List<ShowCharacter>();
        foreach (var officialChar in official)
        {
            var match = showcase.FirstOrDefault(s => s.Id == officialChar.Id)
                        ?? showcase.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.Name) && s.Name == officialChar.Name);
            if (match is null)
            {
                result.Add(officialChar);
                continue;
            }

            if (string.IsNullOrWhiteSpace(match.IconUrl)) match.IconUrl = officialChar.IconUrl;
            if (string.IsNullOrWhiteSpace(match.SplashUrl)) match.SplashUrl = officialChar.SplashUrl;
            if (match.Level <= 0) match.Level = officialChar.Level;
            if (match.Rank <= 0) match.Rank = officialChar.Rank;
            if (match.Favor <= 0) match.Favor = officialChar.Favor;
            if (string.IsNullOrWhiteSpace(match.WeaponName)) match.WeaponName = officialChar.WeaponName;
            if (string.IsNullOrWhiteSpace(match.WeaponIconUrl)) match.WeaponIconUrl = officialChar.WeaponIconUrl;
            if (string.IsNullOrWhiteSpace(match.WeaponLevelText)) match.WeaponLevelText = officialChar.WeaponLevelText;
            if (string.IsNullOrWhiteSpace(match.WeaponRankText)) match.WeaponRankText = officialChar.WeaponRankText;
            if (match.WeaponStats.Count == 0) match.WeaponStats = officialChar.WeaponStats;
            if (string.IsNullOrWhiteSpace(match.Element)) match.Element = officialChar.Element;
            if (string.IsNullOrWhiteSpace(match.SubType)) match.SubType = officialChar.SubType;
            result.Add(match);
        }

        foreach (var showcaseChar in showcase)
        {
            if (!result.Contains(showcaseChar)) result.Add(showcaseChar);
        }

        return result;
    }

    /// <summary>该游戏在游戏里被叫成什么（界面标签用）。</summary>
    public static string CharacterNoun(string gameKey) => gameKey switch
    {
        "nap" => "代理人",
        "bh3" => "女武神",
        "nxx" => "男主",
        _ => "角色"
    };

    private static string SignGameOf(string gameKey) => gameKey switch
    {
        "genshin" => "hk4e",
        "hkrpg" => "hkrpg",
        "nap" => "nap",
        _ => string.Empty
    };

    /// <summary>崩坏3 的战绩接口只要「DS + Cookie + 设备头」，多带 signgame / Referer / x-requested-with 反而 -502。</summary>
    private static bool NeedsAppFlavor(string gameKey) => gameKey != "bh3";

    /// <summary>把展示栏与战绩卡片里指同一个字段的不同叫法统一，避免同一项重复出现。</summary>
    private static string NormalizeFactLabel(string label)
    {
        var trimmed = label.Trim();
        return trimmed switch
        {
            "成就达成数" or "成就达成" or "达成成就" or "获得成就数" => "达成成就数",
            "角色数量" or "角色总数" => "已解锁角色",
            "代理人总数" => "获得代理人数",
            "邦布总数" => "获得邦布数",
            "数据未知" or "未知" => string.Empty,
            _ => trimmed
        };
    }

    private static string BuildSource(OfficialResult official, bool hasEnka)
    {
        var parts = new List<string> { "米游社战绩卡片" };
        if (official.Ok) parts.Add("官方战绩接口");
        if (hasEnka) parts.Add("公开展示栏");
        return string.Join(" + ", parts);
    }

    private static string BuildNote(string gameKey, string label, OfficialResult official, bool hasEnka,
        string enkaError, MiHoYoLoginService.GameRecordCard card)
    {
        var notes = new List<string>();
        if (gameKey == "hys")
        {
            notes.Add("米游社没有给星布谷地开放对外战绩接口（game_record 各前缀实测均为 404），本页只展示战绩卡片里的绑定角色信息，其余字段如实留白。");
        }
        else if (!official.Ok && string.IsNullOrEmpty(official.Message) && official.Retcode == 0)
        {
            // indexUrl 为空：这款游戏没有可用的官方战绩查询路径
        }
        else if (!official.Ok)
        {
            if (gameKey == "genshin" && (card?.Region ?? string.Empty).StartsWith("cn_qd", StringComparison.OrdinalIgnoreCase))
            {
                notes.Add("这个原神角色在世界树（B服 / 渠道服）：米游社的对外战绩接口只对官服角色开放角色明细，接口对世界树角色只返回 5003（偶发 1034 也是同一道限制的另一种表现），所以角色列表与实时便笺都取不到——这是接口限制，不是登录态问题。上面的活跃天数 / 成就达成数 / 深境螺旋 / 幻想剧诗来自战绩卡片，是真实数据。");
            }
            else if (official.AigisCancelled)
            {
                notes.Add("官方战绩接口要求人机验证，这次没有完成验证，因此只显示战绩卡片的统计；重新打开这一页或点「刷新」可以再试。");
            }
            else if (official.Retcode == 1034)
            {
                notes.Add(official.AigisRounds > 0
                    ? $"官方战绩接口连续 {official.AigisRounds} 次人机验证后仍返回 1034，说明这条接口还要米游社客户端特有的风控签名。请在手机米游社 App 打开「我的 → 我的角色 → 原神」，或原神「实时便笺」，让官方 App 把这个账号的授信刷一次，然后回到这里点「已去 App 验证 · 重试」。下面显示的统计来自战绩卡片，是真实数据。"
                    : "官方战绩接口返回 1034：米游社对这条接口做了风控，而且这次没有下发人机验证（响应头里没有 x-rpc-aigis），客户端自己没法弹极验。请按这个顺序试一次：① 手机米游社 App →「我的」→「我的角色」→ 原神（或原神「实时便笺」）打开一次，让官方 App 把授信刷一次；② 回到这里点「已去 App 验证 · 重试」。下面的统计来自战绩卡片，是真实数据。");
            }
            else if (official.Retcode != 0)
            {
                notes.Add(official.Retcode switch
                {
                    10001 => "官方战绩接口返回 10001（需要登录）：当前登录态可能是在别处获取后导入的，与这台设备不匹配；在「我的」页重新扫码或手机号登录后一般就能读到。",
                    5003 => "官方战绩接口返回 5003：米游社只对官服角色开放对外战绩，这个原神角色在世界树（B服 / 渠道服），接口拿不到角色明细——这是接口自身的限制，不是登录态问题。上面的活跃天数 / 成就 / 深境螺旋 / 幻想剧诗来自战绩卡片，是真实数据。",
                    10041 => "官方战绩接口返回 10041：米游社限制该账号的战绩访问，这块如实留白。",
                    _ => string.IsNullOrWhiteSpace(official.Message)
                        ? $"官方战绩接口返回 {official.Retcode}（米游社没有给出说明），这块数据如实留白。"
                        : $"官方战绩接口返回 {official.Retcode}（{official.Message}），这块数据如实留白。"
                });
            }
        }
        else if (!string.IsNullOrWhiteSpace(official.DetailNote))
        {
            notes.Add(official.DetailNote);
        }

        // 官方战绩接口对星铁/绝区零只给角色等级、星魂/命座与武器（光锥/音擎），不给圣遗物/驱动盘明细；
        // 原神的圣遗物明细走官方 character/detail，在角色详情页单独读。
        if (!hasEnka && gameKey is "hkrpg" or "nap" && official.Characters.Count > 0)
        {
            notes.Add("米游社战绩接口不提供圣遗物/驱动盘明细，这部分如实留白。");
        }

        if (gameKey == "bh2")
            notes.Add("崩坏学园2 的米游社战绩接口只有账号统计，没有角色列表接口，本页不展示角色卡片，其余字段如实留白。");

        if (!card.IsPublic)
            notes.Add("该角色在米游社里没有设为公开，部分明细可能读不到。");

        return string.Join(" ", notes);
    }

    // ================= 官方 game_record 接口（DS2 + Cookie，1034 → 极验重试） =================

    /// <summary>
    /// 各游戏的战绩接口（实测可用路径）：
    /// 原神/星铁 /game_record/app/{genshin,hkrpg}/api/；绝区零 /event/game_record_zzz/api/zzz/；
    /// 崩坏3 /game_record/app/honkai3rd/api/（slug 是 honkai3rd，不是 bh3）；未定 /game_record/app/nxx/api/；
    /// 崩坏学园2 /game_record/app/bh2/api/。星布谷地没有对外接口。
    /// </summary>
    private static (string Index, string Note) UrlsOf(string gameKey, string role, string server)
    {
        var q = $"role_id={role}&server={Uri.EscapeDataString(server)}";
        return gameKey switch
        {
            "genshin" => ($"{RecordHost}/game_record/app/genshin/api/index?{q}",
                          $"{RecordHost}/game_record/app/genshin/api/dailyNote?{q}"),
            "hkrpg" => ($"{RecordHost}/game_record/app/hkrpg/api/index?{q}",
                        $"{RecordHost}/game_record/app/hkrpg/api/note?{q}"),
            "nap" => ($"{RecordHost}/event/game_record_zzz/api/zzz/index?{q}",
                      $"{RecordHost}/event/game_record_zzz/api/zzz/note?{q}"),
            "bh3" => ($"{RecordHost}/game_record/app/honkai3rd/api/index?{q}",
                      $"{RecordHost}/game_record/app/honkai3rd/api/note?{q}"),
            "nxx" => ($"{RecordHost}/game_record/app/nxx/api/index?{q}", string.Empty),
            "bh2" => ($"{RecordHost}/game_record/app/bh2/api/index?{q}", string.Empty),
            _ => (string.Empty, string.Empty)
        };
    }

    public static async Task<OfficialResult> FetchOfficialAsync(string gameKey, MiHoYoLoginService.GameRecordCard card,
        string cookie, Func<string, Task<(string? Header, string? Message)>> solveAigis)
    {
        var result = new OfficialResult { GameKey = gameKey };
        var server = !string.IsNullOrWhiteSpace(card.Region) ? card.Region
            : (!string.IsNullOrWhiteSpace(card.RegionName) ? card.RegionName : string.Empty);
        var role = card.RoleUid;

        var (indexUrl, noteUrl) = UrlsOf(gameKey, role, server);
        if (indexUrl.Length == 0) return result;

        var aigisHeader = string.Empty;
        var index = await GetWithAigisAsync(gameKey, indexUrl, null, cookie, aigisHeader, solveAigis, result).ConfigureAwait(false);

        // 原神 index 对部分账号是「按频率放行」的：连续请求会给 1034，隔几秒再试就可能放行（实测抓到过 rc=0 与完整角色列表）。
        // 这里做有限次退避重试，只针对原神、且不是极验挑战、不是登录态问题的情况，最多 3 次，避免页面无限转圈。
        if (!index.Ok && gameKey == "genshin" && !result.AigisCancelled && result.AigisRounds == 0 && index.Retcode == 1034)
        {
            for (var attempt = 1; attempt <= 2 && !index.Ok; attempt++)
            {
                Trace($"genshin index 1034 第 {attempt} 次退避重试");
                await Task.Delay(TimeSpan.FromSeconds(6)).ConfigureAwait(false);
                index = await GetWithAigisAsync(gameKey, indexUrl, null, cookie, aigisHeader, solveAigis, result).ConfigureAwait(false);
                if (!index.Ok && index.Retcode != 1034) break;
            }
            if (index.Ok) Trace("genshin index 退避后拿到数据");
        }

        if (!index.Ok) return result;

        ParseIndex(gameKey, index.Data, result);

        // 角色：原神要额外 POST character/list（带武器），崩3 GET characters，其它游戏在 index 里就能拿到。
        if (gameKey == "genshin")
        {
            var chars = await FetchGenshinCharactersAsync(role, server, cookie, aigisHeader, solveAigis, result).ConfigureAwait(false);
            if (chars.Count > 0)
            {
                result.Characters = chars;
                result.DetailNote = $"已读取全部 {chars.Count} 位角色的等级、命之座、好感度与武器；点开任意角色可看官方立绘、武器主副属性与圣遗物主副词条。";
            }
            else
            {
                result.DetailNote = "官方的全量角色接口这次没有返回角色（可能被风控拦住），这里只展示 index 里的公开展示栏角色头像与等级。";
            }
        }
        else if (gameKey == "bh3")
        {
            var chars = await FetchBh3CharactersAsync(role, server, cookie, aigisSolveAigis: solveAigis, result: result).ConfigureAwait(false);
            if (chars.Count > 0)
            {
                result.Characters = chars;
                result.DetailNote = $"已读取 {chars.Count} 位女武神的装甲名称、星级与图标（米游社战绩接口只给装甲列表，圣痕/武器明细没有对外字段）。";
            }
        }

        if (noteUrl.Length == 0)
        {
            result.Ok = true;
            return result;
        }

        var note = await GetWithAigisAsync(gameKey, noteUrl, null, cookie, aigisHeader, solveAigis, result).ConfigureAwait(false);
        if (note.Ok) result.DailyNote = ParseNote(gameKey, note.Data);
        result.Ok = true;
        return result;
    }

    /// <summary>原神的全量角色列表（POST character/list，body 与 query 一起参与 DS2 签名）。</summary>
    private static async Task<List<ShowCharacter>> FetchGenshinCharactersAsync(string role, string server, string cookie,
        string aigisHeader, Func<string, Task<(string? Header, string? Message)>> solveAigis, OfficialResult result)
    {
        var url = $"{RecordHost}/game_record/app/genshin/api/character/list?role_id={role}&server={Uri.EscapeDataString(server)}";
        var body = $"{{\"role_id\":\"{role}\",\"server\":\"{Uri.EscapeDataString(server)}\"}}";
        var res = await GetWithAigisAsync("genshin", url, body, cookie, aigisHeader, solveAigis, result).ConfigureAwait(false);
        // character/list 和 index 一样是「按频率放行」的：1034 隔几秒再试常能过，这里补两次短退避，
        // 免得 index 已经放行、角色列表却因为一次瞬时风控整块空着。
        for (var attempt = 1; attempt <= 2 && !res.Ok && res.Retcode == 1034; attempt++)
        {
            Trace($"genshin character/list 1034 第 {attempt} 次退避重试");
            await Task.Delay(TimeSpan.FromSeconds(4 * attempt)).ConfigureAwait(false);
            res = await GetWithAigisAsync("genshin", url, body, cookie, aigisHeader, solveAigis, result).ConfigureAwait(false);
        }
        if (!res.Ok) return new List<ShowCharacter>();
        return ParseGenshinCharacterArray(res.Data);
    }

    /// <summary>崩坏3 的装甲列表（GET characters，plain 头：不带 signgame / Referer）。</summary>
    private static async Task<List<ShowCharacter>> FetchBh3CharactersAsync(string role, string server, string cookie,
        Func<string, Task<(string? Header, string? Message)>> aigisSolveAigis, OfficialResult result)
    {
        var url = $"{RecordHost}/game_record/app/honkai3rd/api/characters?role_id={role}&server={Uri.EscapeDataString(server)}";
        var res = await GetWithAigisAsync("bh3", url, null, cookie, string.Empty, aigisSolveAigis, result).ConfigureAwait(false);
        if (!res.Ok) return new List<ShowCharacter>();
        var list = new List<ShowCharacter>();
        if (!res.Data.TryGetProperty("characters", out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in arr.EnumerateArray())
        {
            // 每条是 { character: { avatar, weapon, stigmatas, costumes }, is_chosen }，
            // 女武神本体在 character.avatar（1.2.00 实测结构）。
            var node = item;
            if (item.TryGetProperty("character", out var ch) && ch.ValueKind == JsonValueKind.Object) node = ch;
            var avatar = node.TryGetProperty("avatar", out var a) ? a : default;
            if (avatar.ValueKind != JsonValueKind.Object) continue;
            var character = new ShowCharacter
            {
                Id = Text(avatar, "id"),
                Name = Text(avatar, "name"),
                Rarity = Num(avatar, "star"),
                IconUrl = Text(avatar, "icon_path"),
                SplashUrl = Text(avatar, "large_background_path"),
                Element = Text(avatar, "attribute"),
                SubType = Text(avatar, "profession"),
                AccentHex = ElementAccent(Text(avatar, "attribute")),
            };
            if (character.Rarity <= 0) character.Rarity = 4;
            var level = Num(avatar, "level");
            if (level > 0) character.Level = level;

            if (node.TryGetProperty("weapon", out var weapon) && weapon.ValueKind == JsonValueKind.Object)
            {
                character.WeaponName = Text(weapon, "name");
                character.WeaponIconUrl = Text(weapon, "icon");
                var weaponLevel = Num(weapon, "level");
                if (weaponLevel > 0) character.WeaponLevelText = $"Lv.{weaponLevel}";
                var weaponRank = Num(weapon, "rarity");
                if (weaponRank > 0) character.WeaponRankText = new string('★', Math.Clamp(weaponRank, 1, 6));
                character.SubType = string.IsNullOrWhiteSpace(character.SubType) ? string.Empty : character.SubType;
            }

            if (node.TryGetProperty("stigmatas", out var stigs) && stigs.ValueKind == JsonValueKind.Array)
            {
                var slotIndex = 0;
                foreach (var stig in stigs.EnumerateArray())
                {
                    var name = Text(stig, "name");
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    slotIndex++;
                    var artifact = new ShowArtifact
                    {
                        Slot = slotIndex switch { 1 => "上位", 2 => "中位", 3 => "下位", _ => $"圣痕{slotIndex}" },
                        Name = name,
                        IconUrl = Text(stig, "icon"),
                        Level = Num(stig, "level"),
                        Rarity = Num(stig, "rarity"),
                    };
                    if (artifact.Rarity <= 0) artifact.Rarity = 5;
                    character.Artifacts.Add(artifact);
                }
            }

            // 崩3 详情页「角色属性」：只列接口真实返回的等级、星级、装甲属性与已穿戴的武器/圣痕。
            character.Stats.Clear();
            character.Stats.Add(new ShowStat("等级", character.LevelText));
            if (character.Rarity > 0) character.Stats.Add(new ShowStat("装甲星级", new string('★', Math.Clamp(character.Rarity, 1, 6))));
            if (character.Element.Length > 0) character.Stats.Add(new ShowStat("装甲属性", character.Element));
            if (character.SubType.Length > 0) character.Stats.Add(new ShowStat("装甲类型", character.SubType));
            if (character.WeaponName.Length > 0) character.Stats.Add(new ShowStat("武器", character.WeaponName));
            if (character.Artifacts.Count > 0) character.Stats.Add(new ShowStat("已穿戴圣痕", $"{character.Artifacts.Count} 件"));

            list.Add(character);
        }

        return list;
    }

    private sealed class RecordResponse
    {
        public bool Ok { get; set; }
        public int Retcode { get; set; }
        public JsonElement Data { get; set; }
    }

    /// <summary>单次请求；遇到 1034 且响应头带 x-rpc-aigis 时，弹极验拿 header 后重试，最多 3 次。</summary>
    private static async Task<RecordResponse> GetWithAigisAsync(string gameKey, string url, string? bodyJson, string cookie,
        string aigisHeader, Func<string, Task<(string? Header, string? Message)>> solveAigis, OfficialResult result)
    {
        var header = string.IsNullOrWhiteSpace(aigisHeader) ? null : aigisHeader;
        var method = string.IsNullOrEmpty(bodyJson) ? "GET" : "POST";
        var softRetries = 0;
        for (var attempt = 0; attempt <= MaxAigisRetries; attempt++)
        {
            var res = await SendRecordAsync(gameKey, method, url, bodyJson, cookie, header).ConfigureAwait(false);
            if (res.Retcode == 0)
            {
                try
                {
                    using var doc = JsonDocument.Parse(res.Raw);
                    var data = doc.RootElement.TryGetProperty("data", out var d) ? d.Clone() : default;
                    return new RecordResponse { Ok = true, Retcode = 0, Data = data };
                }
                catch
                {
                    return new RecordResponse { Ok = false };
                }
            }

            if (res.Retcode != 1034)
            {
                // 主接口已经失败过时不再用它的 retcode 覆盖，避免把真正的原因盖掉。
                if (result.Retcode == 0)
                {
                    result.Retcode = res.Retcode;
                    result.Message = res.Retcode == -9999 ? "接口返回的不是 JSON（路径不存在或网关错误）" : res.Message;
                }

                return new RecordResponse { Ok = false, Retcode = res.Retcode };
            }

            result.Retcode = 1034;
            result.Message = res.Message;

            // 1034 但没带 x-rpc-aigis：米游社这一层是「请求太密 / 临时风控」，不是极验挑战。
            // 这里不再在页面加载过程中退避重试（会让整页一直转圈），直接把 1034 交给界面提示，
            // 用户点「刷新」时再试一次即可。
            if (string.IsNullOrWhiteSpace(res.Aigis))
            {
                result.AigisRounds = 0;
                Trace($"{gameKey} 1034 无 aigis，直接返回由界面提示");
                return new RecordResponse { Ok = false, Retcode = 1034 };
            }

            if (attempt == MaxAigisRetries || string.IsNullOrWhiteSpace(res.Aigis))
            {
                result.AigisRounds = attempt + (string.IsNullOrWhiteSpace(res.Aigis) ? 0 : 1);
                return new RecordResponse { Ok = false, Retcode = 1034 };
            }

            var (solved, message) = await solveAigis(res.Aigis!).ConfigureAwait(false);
            result.AigisRounds = attempt + 1;
            if (string.IsNullOrWhiteSpace(solved))
            {
                result.AigisCancelled = true;
                result.Message = string.IsNullOrWhiteSpace(message) ? "已取消人机验证" : message!;
                return new RecordResponse { Ok = false, Retcode = 1034 };
            }

            header = solved;
            result.Log.Add($"第 {attempt + 1} 次极验通过，带 x-rpc-aigis 重试");
        }

        return new RecordResponse { Ok = false };
    }

    private static async Task<ApiResponse> SendRecordAsync(string gameKey, string method, string url, string? bodyJson,
        string cookie, string? aigisHeader)
    {
        var query = string.Empty;
        var idx = url.IndexOf('?');
        if (idx > 0)
            query = string.Join("&", url[(idx + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries).OrderBy(x => x, StringComparer.Ordinal));

        var headers = new Dictionary<string, string>
        {
            ["User-Agent"] = MiHoYoHttp.RecordUserAgent,
            ["x-rpc-app_version"] = MiHoYoHttp.AppVersion,
            ["x-rpc-client_type"] = "5",
            ["x-rpc-language"] = "zh-cn",
            ["x-rpc-device_id"] = MiHoYoHttp.RecordDeviceId,
            ["x-rpc-device_fp"] = MiHoYoHttp.RecordDeviceFp,
            ["DS"] = MiHoYoHttp.GetDsType2(MiHoYoHttp.X4Salt, bodyJson ?? string.Empty, query),
            ["Cookie"] = cookie
        };

        if (NeedsAppFlavor(gameKey))
        {
            headers["x-requested-with"] = "com.mihoyo.hyperion";
            headers["Referer"] = "https://app.mihoyo.com";
        }

        var signgame = SignGameOf(gameKey);
        if (!string.IsNullOrWhiteSpace(signgame)) headers["x-rpc-signgame"] = signgame;
        if (!string.IsNullOrWhiteSpace(aigisHeader))
        {
            headers["x-rpc-aigis"] = aigisHeader!;
            headers["x-rpc-sys_version"] = "12";
            headers["x-rpc-verify_key"] = "ok";
        }

        if (!string.IsNullOrEmpty(bodyJson)) headers["Content-Type"] = "application/json";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var resp = await MiHoYoHttp.SendWithHeadersAsync(method, url, bodyJson, headers).ConfigureAwait(false);
        Trace($"{gameKey} {method} {url} -> retcode={resp.Retcode} {sw.ElapsedMilliseconds}ms");
        return resp;
    }

    /// <summary>开发期计时追踪：MIKOMIKO_TRACE=1 时把每条战绩接口请求的耗时写到 %TEMP%\svc-trace.txt。</summary>
    private static void Trace(string message)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("MIKOMIKO_TRACE"), "1", StringComparison.Ordinal)) return;
        try
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "svc-trace.txt"),
                $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    // ================= 原神角色详情（POST character/detail） =================

    /// <summary>
    /// 原神的单个角色详情：官方立绘、武器（主/副属性）、5 件圣遗物（主词条 + 副词条 + 套装）与命座数量。
    /// 走 character/detail（body 里带 character_ids），遇到 1034 同样弹极验重试。
    /// </summary>
    public static async Task<(ShowCharacter? Character, string Error)> FetchGenshinDetailAsync(
        string role, string server, string cookie, string characterId,
        Func<string, Task<(string? Header, string? Message)>> solveAigis)
    {
        if (string.IsNullOrWhiteSpace(cookie)) return (null, "未登录：请到「我的」页登录米游社账号");
        if (string.IsNullOrWhiteSpace(role) || string.IsNullOrWhiteSpace(server)) return (null, "缺少角色 UID 或区服");
        if (!int.TryParse(characterId, out var id)) return (null, "角色 id 不是数字，无法读取官方详情");

        // 官方详情是纯 POST 接口：角色/区服都写在 body 里，URL 不带 query（带 query 会被判签名不符，retcode -1）。
        var url = $"{RecordHost}/game_record/app/genshin/api/character/detail";
        var body = $"{{\"role_id\":\"{role}\",\"server\":\"{Uri.EscapeDataString(server)}\",\"character_ids\":[{id}]}}";
        var result = new OfficialResult { GameKey = "genshin" };
        var res = await GetWithAigisAsync("genshin", url, body, cookie, string.Empty, solveAigis, result).ConfigureAwait(false);
        if (!res.Ok)
        {
            var reason = result.AigisCancelled
                ? "官方角色详情要求人机验证，这次没有完成验证"
                : result.Retcode switch
                {
                    1034 => "官方角色详情连续人机验证后仍返回 1034",
                    5003 => "官方角色详情返回 5003（米游社没有返回该角色明细）",
                    10001 => "官方角色详情返回 10001（登录态与设备不匹配）",
                    0 => "官方角色详情没有返回可解析的数据",
                    var code => $"官方角色详情返回 {code}"
                };
            return (null, reason + "，该角色的立绘/武器/圣遗物先留白");
        }

        if (!res.Data.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
            return (null, "官方角色详情返回里没有这个角色");

        return (ParseGenshinDetail(list[0]), string.Empty);
    }

    /// <summary>
    /// 把官方 character/detail 返回里的一个角色对象解析成界面用的 ShowCharacter（属性面板 / 武器 / 圣遗物 / 天赋）。
    /// 同时供正式请求与「验收时用已抓到的官方响应回放」使用，保证两条路径走同一套解析。
    /// </summary>
    public static ShowCharacter ParseGenshinDetail(JsonElement one)
    {
        var baseEl = one.TryGetProperty("base", out var b) ? b : default;
        var character = new ShowCharacter
        {
            Id = Text(baseEl, "id"),
            Name = Text(baseEl, "name"),
            Level = Num(baseEl, "level"),
            Rarity = Num(baseEl, "rarity"),
            Element = Text(baseEl, "element"),
            Rank = Num(baseEl, "actived_constellation_num"),
            Favor = Num(baseEl, "fetter"),
            IconUrl = Text(baseEl, "icon"),
            SplashUrl = Text(baseEl, "image"),
            AccentHex = ElementAccent(Text(baseEl, "element")),
            SubType = WeaponTypeName(Text(baseEl, "weapon_type")),
        };

        if (one.TryGetProperty("weapon", out var weapon) && weapon.ValueKind == JsonValueKind.Object)
        {
            character.WeaponName = Text(weapon, "name");
            character.WeaponIconUrl = Text(weapon, "icon");
            var weaponLevel = Num(weapon, "level");
            if (weaponLevel > 0) character.WeaponLevelText = $"Lv.{weaponLevel}";
            var affix = Num(weapon, "affix_level");
            if (affix > 0) character.WeaponRankText = $"精炼 {affix}";
            var weaponType = Text(weapon, "type_name");
            if (weaponType.Length > 0) character.SubType = weaponType;
            var weaponRarity = Num(weapon, "rarity");
            if (weaponRarity > 0) character.WeaponRankText = $"{new string('★', Math.Clamp(weaponRarity, 1, 5))} {character.WeaponRankText}".Trim();
            var main = PropOf(weapon.TryGetProperty("main_property", out var wp) ? wp : default);
            if (main.Length > 0) character.WeaponStats.Add(new ShowStat(main, Text(weapon.TryGetProperty("main_property", out var wp2) ? wp2 : default, "final")));
            var sub = PropOf(weapon.TryGetProperty("sub_property", out var ws) ? ws : default);
            if (sub.Length > 0) character.WeaponStats.Add(new ShowStat(sub, Text(weapon.TryGetProperty("sub_property", out var ws2) ? ws2 : default, "final")));
        }

        if (one.TryGetProperty("relics", out var relics) && relics.ValueKind == JsonValueKind.Array)
        {
            foreach (var relic in relics.EnumerateArray())
            {
                var artifact = new ShowArtifact
                {
                    Name = Text(relic, "name"),
                    IconUrl = Text(relic, "icon"),
                    Slot = Text(relic, "pos_name"),
                    Level = Num(relic, "level"),
                    Rarity = Num(relic, "rarity"),
                };
                if (relic.TryGetProperty("set", out var set) && set.ValueKind == JsonValueKind.Object)
                {
                    artifact.SetName = Text(set, "name");
                }

                if (relic.TryGetProperty("main_property", out var mp) && mp.ValueKind == JsonValueKind.Object)
                {
                    var label = PropOf(mp);
                    var value = Text(mp, "value");
                    if (label.Length > 0 && value.Length > 0) artifact.Main.Add(new ShowStat(label, value));
                }

                if (relic.TryGetProperty("sub_property_list", out var subs) && subs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var subItem in subs.EnumerateArray())
                    {
                        var label = PropOf(subItem);
                        var value = Text(subItem, "value");
                        if (label.Length > 0 && value.Length > 0)
                        {
                            artifact.Sub.Add(new ShowStat(label, value) { Times = Num(subItem, "times") });
                        }
                    }
                }

                character.Artifacts.Add(artifact);
            }
        }

        // 面板属性：官方接口的 selected_properties 就是米游社 App 角色详情页那十行（生命值上限/攻击力/防御力/
        // 元素精通/元素伤害加成 | 暴击率/暴击伤害/治疗加成/受治疗加成/元素充能效率），每行自带 base / add / final。
        var panelSource = one.TryGetProperty("selected_properties", out var selected) && selected.ValueKind == JsonValueKind.Array
            ? selected
            : one.TryGetProperty("base_properties", out var baseProps) && baseProps.ValueKind == JsonValueKind.Array
                ? baseProps
                : default;
        if (panelSource.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in panelSource.EnumerateArray())
            {
                var label = PropOf(row);
                var final = Text(row, "final");
                if (label.Length == 0 || final.Length == 0) continue;
                character.PanelRows.Add(new PanelRow
                {
                    Label = label,
                    Base = Text(row, "base"),
                    Add = Text(row, "add"),
                    Final = final,
                });
            }
        }

        // 天赋等级：skill_type 1 是普攻/战技/爆发（带等级），skill_type 2 是固有天赋（等级固定 1）。
        if (one.TryGetProperty("skills", out var skills) && skills.ValueKind == JsonValueKind.Array)
        {
            var attackLike = 0;
            foreach (var skill in skills.EnumerateArray())
            {
                var level = Num(skill, "level");
                var name = Text(skill, "name");
                if (level <= 0) continue;
                if (Num(skill, "skill_type") == 1)
                {
                    attackLike++;
                    var label = attackLike switch { 1 => "普通攻击", 2 => "元素战技", 3 => "元素爆发", _ => name };
                    character.Talents.Add(new ShowStat(label, $"Lv.{level}"));
                }
                else
                {
                    character.Talents.Add(new ShowStat(string.IsNullOrWhiteSpace(name) ? "固有天赋" : name, $"Lv.{level}"));
                }
            }
        }

        if (character.Level <= 0) character.Level = 0;
        return character;
    }

    // ---------- 取字段小工具 ----------

    private static string Text(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v)) return string.Empty;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? string.Empty,
            JsonValueKind.Number => v.ToString(),
            _ => string.Empty
        };
    }

    private static string TextAt(JsonElement el, params string[] path)
    {
        var cur = el;
        foreach (var step in path)
        {
            if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(step, out cur)) return string.Empty;
        }

        return cur.ValueKind switch
        {
            JsonValueKind.String => cur.GetString() ?? string.Empty,
            JsonValueKind.Number => cur.ToString(),
            JsonValueKind.True => "是",
            JsonValueKind.False => "否",
            _ => string.Empty
        };
    }

    private static int Num(JsonElement el, string name)
        => int.TryParse(Text(el, name), out var value) ? value : 0;

    private static void AddPair(List<ShowStat> facts, string label, string value)
    {
        if (string.IsNullOrWhiteSpace(value) || string.IsNullOrWhiteSpace(label)) return;
        facts.Add(new ShowStat(label, value));
    }

    private static void ParseIndex(string gameKey, JsonElement data, OfficialResult result)
    {
        var facts = result.Facts;
        if (data.ValueKind != JsonValueKind.Object) return;

        switch (gameKey)
        {
            case "genshin":
                AddGenshinIndex(data, result);
                break;
            case "hkrpg":
                AddHsrIndex(data, result);
                break;
            case "nap":
                AddNapIndex(data, result);
                break;
            case "bh3":
                AddBh3Index(data, result);
                break;
            case "nxx":
                AddNxxIndex(data, result);
                break;
            case "bh2":
                AddBh2Index(data, result);
                break;
        }

        _ = facts;
    }

    private static void AddGenshinIndex(JsonElement data, OfficialResult result)
    {
        var facts = result.Facts;
        result.RoleNickname = TextAt(data, "role", "nickname");
        result.RoleLevel = Num(data.TryGetProperty("role", out var roleEl) ? roleEl : default, "level");
        result.RoleRegion = TextAt(data, "role", "region");

        if (data.TryGetProperty("stats", out var stats) && stats.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in stats.EnumerateArray())
                AddPair(facts, Text(item, "name"), Text(item, "value"));
        }

        if (data.TryGetProperty("world_explorations", out var worlds) && worlds.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var world in worlds.EnumerateArray())
            {
                var name = Text(world, "name");
                var percent = Text(world, "exploration_percentage");
                if (name.Length == 0 || percent.Length == 0) continue;
                parts.Add($"{name} {percent}%");
            }

            if (parts.Count > 0) facts.Add(new ShowStat("世界探索", string.Join(" / ", parts)));
        }

        var homeLevel = Num(data, "home_level");
        if (homeLevel > 0) facts.Add(new ShowStat("洞天等级", $"Lv.{homeLevel}"));
        var homeCoin = Num(data, "home_coin");
        if (homeCoin > 0) facts.Add(new ShowStat("洞天宝钱", homeCoin.ToString()));

        // index 里的 avatars 就是玩家公开展示栏的角色，作为全量角色接口失败时的兜底。
        if (data.TryGetProperty("avatars", out var avatars) && avatars.ValueKind == JsonValueKind.Array)
        {
            result.Characters = ParseGenshinCharacterArray(data);
        }
    }

    /// <summary>原神角色数组（index 的 avatars 与 character/list 的 list 字段结构一致）。</summary>
    private static List<ShowCharacter> ParseGenshinCharacterArray(JsonElement data)
    {
        var list = new List<ShowCharacter>();
        if (!data.TryGetProperty("list", out var listEl) || listEl.ValueKind != JsonValueKind.Array)
        {
            if (!data.TryGetProperty("avatars", out listEl) || listEl.ValueKind != JsonValueKind.Array) return list;
        }

        foreach (var item in listEl.EnumerateArray())
        {
            var element = Text(item, "element");
            var character = new ShowCharacter
            {
                Id = Text(item, "id"),
                Name = Text(item, "name"),
                Level = Num(item, "level"),
                Rarity = Num(item, "rarity"),
                Element = element,
                Rank = Num(item, "actived_constellation_num"),
                Favor = Num(item, "fetter"),
                IconUrl = Text(item, "icon"),
                SplashUrl = Text(item, "image"),
                AccentHex = ElementAccent(element),
            };
            if (character.Rarity <= 0) character.Rarity = 4;

            if (item.TryGetProperty("weapon", out var weapon) && weapon.ValueKind == JsonValueKind.Object)
            {
                character.WeaponName = Text(weapon, "name");
                character.WeaponIconUrl = Text(weapon, "icon");
                var weaponLevel = Num(weapon, "level");
                if (weaponLevel > 0) character.WeaponLevelText = $"Lv.{weaponLevel}";
                var rarity = Num(weapon, "rarity");
                var affix = Num(weapon, "affix_level");
                var rankText = rarity > 0 ? new string('★', Math.Clamp(rarity, 1, 5)) : string.Empty;
                if (affix > 0) rankText = $"{rankText} 精炼 {affix}".Trim();
                character.WeaponRankText = rankText;
            }

            var weaponType = WeaponTypeName(Text(item, "weapon_type"));
            if (weaponType.Length > 0) character.SubType = weaponType;
            list.Add(character);
        }

        return list;
    }

    private static void AddHsrIndex(JsonElement data, OfficialResult result)
    {
        var facts = result.Facts;
        if (data.TryGetProperty("role", out var role) && role.ValueKind == JsonValueKind.Object)
        {
            result.RoleNickname = Text(role, "nickname");
            result.RoleLevel = Num(role, "level");
            result.RoleRegion = Text(role, "region");
        }

        // 星铁的 stats 是对象（不是一个 name/value 数组）。
        if (data.TryGetProperty("stats", out var stats) && stats.ValueKind == JsonValueKind.Object)
        {
            AddPair(facts, "活跃天数", Text(stats, "active_days"));
            AddPair(facts, "已解锁角色", Text(stats, "avatar_num"));
            AddPair(facts, "达成成就数", Text(stats, "achievement_num"));
            AddPair(facts, "战利品宝箱", Text(stats, "chest_num"));
            AddPair(facts, "梦境护照", Text(stats, "dream_paster_num"));
            AddPair(facts, "宠物数", Text(stats, "pet_num"));
            var season = Text(stats, "season_title");
            if (season.Length > 0) AddPair(facts, "赛季称号", season);
            var abyss = Text(stats, "abyss_process");
            if (abyss.Length > 0) AddPair(facts, "忘却之庭", abyss);
        }

        // 展示栏角色（avatar_list，最多 8 位），带光锥。
        if (data.TryGetProperty("avatar_list", out var avatars) && avatars.ValueKind == JsonValueKind.Array)
        {
            var list = new List<ShowCharacter>();
            foreach (var item in avatars.EnumerateArray())
            {
                var element = Text(item, "element");
                var character = new ShowCharacter
                {
                    Id = Text(item, "id"),
                    Name = Text(item, "name"),
                    Level = Num(item, "level"),
                    Rarity = Num(item, "rarity"),
                    Rank = Num(item, "rank"),
                    Element = element,
                    IconUrl = Text(item, "icon"),
                    // 星铁 index 自带官方全身立绘（figure_path），角色详情页直接用它当视觉主体。
                    SplashUrl = Text(item, "figure_path"),
                    AccentHex = ElementAccent(element),
                };
                if (character.Rarity <= 0) character.Rarity = 4;
                // 命途（base_type 数字代码）与属性都用接口原值翻成中文，不做推测。
                character.SubType = HsrPathName(Text(item, "base_type"));
                character.Stats.Clear();
                character.Stats.Add(new ShowStat("等级", character.LevelText));
                if (character.Rarity > 0) character.Stats.Add(new ShowStat("稀有度", new string('★', Math.Clamp(character.Rarity, 1, 5))));
                var elementName = HsrElementName(element);
                if (elementName.Length > 0) character.Stats.Add(new ShowStat("战斗属性", elementName));
                if (character.SubType.Length > 0) character.Stats.Add(new ShowStat("命途", character.SubType));
                if (character.Rank > 0) character.Stats.Add(new ShowStat("星魂", $"{Math.Clamp(character.Rank, 0, 6)}/6"));

                if (item.TryGetProperty("equip", out var equip) && equip.ValueKind == JsonValueKind.Object)
                {
                    character.WeaponName = Text(equip, "name");
                    // equip 自带官方光锥图标（此前置空导致详情页武器图标是空方块）。
                    character.WeaponIconUrl = Text(equip, "icon");
                    var lcLevel = Num(equip, "level");
                    if (lcLevel > 0) character.WeaponLevelText = $"Lv.{lcLevel}";
                    var lcRank = Num(equip, "rank");
                    var lcRarity = Num(equip, "rarity");
                    var rankText = lcRarity > 0 ? new string('★', Math.Clamp(lcRarity, 1, 5)) : string.Empty;
                    if (lcRank > 0) rankText = $"{rankText} 叠影 {lcRank}".Trim();
                    character.WeaponRankText = rankText;
                    if (character.WeaponName.Length > 0)
                    {
                        var cone = character.WeaponName;
                        if (character.WeaponLevelText.Length > 0) cone += $" {character.WeaponLevelText}";
                        if (lcRank > 0) cone += $" 叠影 {lcRank}";
                        character.Stats.Add(new ShowStat("光锥", cone));
                    }
                }

                list.Add(character);
            }

            if (list.Count > 0)
            {
                result.Characters = list;
                result.DetailNote = $"已读取 {list.Count} 位角色（等级、星魂、光锥）。";
            }
        }
    }

    private static void AddNapIndex(JsonElement data, OfficialResult result)
    {
        var facts = result.Facts;
        if (data.TryGetProperty("stats", out var stats) && stats.ValueKind == JsonValueKind.Object)
        {
            AddPair(facts, "活跃天数", Text(stats, "active_days"));
            AddPair(facts, "获得代理人数", Text(stats, "avatar_num"));
            AddPair(facts, "绳匠等级", Text(stats, "world_level_name"));
            AddPair(facts, "获得邦布数", Text(stats, "buddy_num"));
            AddPair(facts, "当期式舆防卫战", Text(stats, "cur_period_zone_layer_count"));
            AddPair(facts, "稳定区层数", Text(stats, "stable_zone_layer_count"));
            AddPair(facts, "攀爬层数", Text(stats, "climbing_tower_layer"));
            AddPair(facts, "危局强袭战", TextAt(stats, "void_front_brief", "total_score"));
            AddPair(facts, "零号空洞最高分", TextAt(stats, "hadal_brief", "hadal_brief_v2", "score"));
            AddPair(facts, "式舆防卫战", TextAt(stats, "rab_brief", "highest_score"));
        }

        if (data.TryGetProperty("buddy_list", out var buddies) && buddies.ValueKind == JsonValueKind.Array)
            AddPair(facts, "邦布清单", $"{buddies.GetArrayLength()} 只");

        if (data.TryGetProperty("avatar_list", out var avatars) && avatars.ValueKind == JsonValueKind.Array)
        {
            var list = new List<ShowCharacter>();
            foreach (var item in avatars.EnumerateArray())
            {
                var name = Text(item, "name_mi18n");
                var fullName = Text(item, "full_name_mi18n");
                var rarityText = Text(item, "rarity");
                var id = Text(item, "id");
                // 绝区零 avatar_list 里图标有三套：role_square_url 是角色本人（152×186）；
                // group_icon_path 是阵营 / 协会徽记（同一阵营的角色会拿到同一张图）；
                // hollow_icon_path 是技能条图标（180×64）。只能用 role_square_url。
                var square = NapRoleSquare(id, Text(item, "role_square_url"));
                var character = new ShowCharacter
                {
                    Id = id,
                    Name = string.IsNullOrWhiteSpace(fullName) ? name : fullName,
                    Level = Num(item, "level"),
                    Rarity = rarityText == "S" ? 5 : 4,
                    Element = Text(item, "element_type"),
                    SubType = Text(item, "camp_name_mi18n"),
                    IconUrl = square,
                    // 详情页大图优先用官方 wiki 代理人词条的大图（打开详情时异步替换），这张 152×186 是兜底。
                    SplashUrl = square,
                    AccentHex = ElementAccent(Text(item, "element_type")),
                };

                character.Stats.Clear();
                character.Stats.Add(new ShowStat("等级", character.LevelText));
                character.Stats.Add(new ShowStat("稀有度", rarityText.Length > 0 ? rarityText : "—"));
                var napElement = NapElementName(Text(item, "element_type"), Text(item, "sub_element_type"));
                if (napElement.Length > 0) character.Stats.Add(new ShowStat("属性", napElement));
                var profession = NapProfessionName(Text(item, "avatar_profession"));
                if (profession.Length > 0) character.Stats.Add(new ShowStat("职业", profession));
                if (character.SubType.Length > 0) character.Stats.Add(new ShowStat("阵营", character.SubType));
                var awake = Text(item, "awaken_state");
                if (awake == "AwakenStateAwakened") character.Stats.Add(new ShowStat("觉醒", "已觉醒"));
                list.Add(character);
            }

            if (list.Count > 0)
            {
                result.Characters = list;
                result.DetailNote = $"已读取 {list.Count} 位代理人（等级、S/A 稀有度、阵营、头像）。";
            }
        }
    }

    /// <summary>
    /// 绝区零「角色本人的方形头像」：优先用接口返回的 role_square_url（152×186，带版本后缀），
    /// 缺失时按官方固定规则用角色 id 拼，绝不再回落到 group_icon_path（那是阵营徽记）。
    /// </summary>
    internal static string NapRoleSquare(string id, string? fromApi)
    {
        if (!string.IsNullOrWhiteSpace(fromApi)) return fromApi!;
        return string.IsNullOrWhiteSpace(id)
            ? string.Empty
            : $"https://act-webstatic.mihoyo.com/game_record/zzzv2/role_square_avatar/role_square_avatar_{id.Trim()}.png";
    }

    private static void AddBh3Index(JsonElement data, OfficialResult result)
    {
        var facts = result.Facts;
        if (data.TryGetProperty("role", out var role) && role.ValueKind == JsonValueKind.Object)
        {
            result.RoleNickname = Text(role, "nickname");
            result.RoleLevel = Num(role, "level");
            result.RoleRegion = Text(role, "region");
        }

        if (data.TryGetProperty("stats", out var stats) && stats.ValueKind == JsonValueKind.Object)
        {
            AddPair(facts, "舰长等级", TextAt(data, "role", "level"));
            AddPair(facts, "活跃天数", Text(stats, "active_day_number"));
            AddPair(facts, "装甲数", Text(stats, "armor_number"));
            AddPair(facts, "SSS 装甲", Text(stats, "sss_armor_number"));
            AddPair(facts, "圣痕数", Text(stats, "stigmata_number"));
            AddPair(facts, "五星圣痕", Text(stats, "five_star_stigmata_number"));
            AddPair(facts, "武器数", Text(stats, "weapon_number"));
            AddPair(facts, "五星武器", Text(stats, "five_star_weapon_number"));
            AddPair(facts, "超弦空间", TextAt(stats, "new_abyss", "level"));
            AddPair(facts, "超弦空间奖杯", TextAt(stats, "new_abyss", "cup_number"));
            AddPair(facts, "记忆战场分数", Text(stats, "battle_field_score"));
            AddPair(facts, "往世乐土最高分", Text(stats, "god_war_max_challenge_score"));
            AddPair(facts, "探索度", Text(stats, "explore_score"));
            AddPair(facts, "探索总分", Text(stats, "explore_score_sum"));
        }

        if (data.TryGetProperty("preference", out var pref) && pref.ValueKind == JsonValueKind.Object)
        {
            AddPair(facts, "综合评价", Text(pref, "comprehensive_rating"));
            AddPair(facts, "综合得分", Text(pref, "comprehensive_score"));
            AddPair(facts, "主线进度", Text(pref, "main_line"));
        }
    }

    private static void AddNxxIndex(JsonElement data, OfficialResult result)
    {
        var facts = result.Facts;
        if (data.TryGetProperty("stats", out var stats) && stats.ValueKind == JsonValueKind.Object)
        {
            AddPair(facts, "活跃天数", Text(stats, "active_day_number"));
            AddPair(facts, "收集卡牌", Text(stats, "collected_card_number"));
            AddPair(facts, "卡牌总数", Text(stats, "total_card_number"));
            AddPair(facts, "思绪总览", Text(stats, "collection_base_point"));
            AddPair(facts, "徽章数", Text(stats, "emblem_number"));
            AddPair(facts, "主线进度", Text(stats, "mainline_progress"));
            AddPair(facts, "试炼神殿", Text(stats, "tower_progress"));
            AddPair(facts, "基地等级", Text(stats, "base_level"));
            AddPair(facts, "家具数", Text(stats, "furniture_number"));
        }

        if (data.TryGetProperty("avatar", out var avatars) && avatars.ValueKind == JsonValueKind.Array)
        {
            var list = new List<ShowCharacter>();
            foreach (var item in avatars.EnumerateArray())
            {
                var character = new ShowCharacter
                {
                    Id = Text(item, "id"),
                    Name = Text(item, "name"),
                    Level = 0,
                    Rarity = 5,
                    IconUrl = Text(item, "icon"),
                    SplashUrl = Text(item, "image"),
                    Favor = Num(item, "fetter"),
                    SubType = $"卡牌 {Text(item, "card_number")} 张",
                };
                character.Stats.Clear();
                var cards = Text(item, "card_number");
                if (cards.Length > 0) character.Stats.Add(new ShowStat("收集卡牌", $"{cards} 张"));
                var thoughts = Text(item, "thoughts_number");
                if (thoughts.Length > 0) character.Stats.Add(new ShowStat("思绪数", thoughts));
                if (character.Favor > 0) character.Stats.Add(new ShowStat("好感度", character.Favor.ToString()));
                list.Add(character);
            }

            if (list.Count > 0)
            {
                result.Characters = list;
                result.DetailNote = $"已读取 {list.Count} 位男主的卡牌数、思绪数与好感度；未定事件簿没有战斗属性字段，这部分如实留白。";
            }
        }
    }

    private static void AddBh2Index(JsonElement data, OfficialResult result)
    {
        var facts = result.Facts;
        if (data.TryGetProperty("role", out var role) && role.ValueKind == JsonValueKind.Object)
        {
            result.RoleNickname = Text(role, "nickname");
            result.RoleLevel = Num(role, "level");
            result.RoleRegion = Text(role, "region");
        }

        if (data.TryGetProperty("stats", out var stats) && stats.ValueKind == JsonValueKind.Object)
        {
            AddPair(facts, "等级", Text(stats, "level"));
            AddPair(facts, "VIP 等级", Text(stats, "vip_level"));
            AddPair(facts, "水晶", Text(stats, "h_coin"));
            AddPair(facts, "游戏时长", Text(stats, "play_time"));
            AddPair(facts, "成就数", Text(stats, "achieve_count"));
            AddPair(facts, "图鉴数", Text(stats, "handbook_count"));
            AddPair(facts, "使魔数", Text(stats, "pet_count"));
            AddPair(facts, "徽章数", Text(stats, "emblem_count"));
            AddPair(facts, "发帖数", Text(stats, "post_rate"));
        }
    }

    private static string ParseNote(string gameKey, JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) return string.Empty;
        var parts = new List<string>();

        switch (gameKey)
        {
            case "genshin":
            {
                var max = Num(data, "max_resin");
                if (max > 0) parts.Add($"原粹树脂 {Num(data, "current_resin")}/{max}");
                var maxCoin = Num(data, "max_home_coin");
                if (maxCoin > 0) parts.Add($"洞天宝钱 {Num(data, "home_coin")}/{maxCoin}");
                break;
            }
            case "hkrpg":
            {
                var max = Num(data, "max_stamina");
                if (max > 0) parts.Add($"开拓力 {Num(data, "current_stamina")}/{max}");
                var maxTrain = Num(data, "max_train_score");
                if (maxTrain > 0) parts.Add($"每日实训 {Num(data, "current_train_score")}/{maxTrain}");
                break;
            }
            case "nap":
            {
                var energy = TextAt(data, "energy", "progress", "current");
                var energyMax = TextAt(data, "energy", "progress", "max");
                if (energy.Length > 0 && energyMax.Length > 0) parts.Add($"电量 {energy}/{energyMax}");
                var vitality = TextAt(data, "vitality", "current");
                var vitalityMax = TextAt(data, "vitality", "max");
                if (vitality.Length > 0 && vitalityMax.Length > 0) parts.Add($"活跃度 {vitality}/{vitalityMax}");
                var templeLevel = TextAt(data, "temple_running", "level");
                if (templeLevel.Length > 0) parts.Add($"录像店 Lv.{templeLevel}");
                break;
            }
            case "bh3":
            {
                var stamina = Text(data, "current_stamina");
                var staminaMax = Text(data, "max_stamina");
                if (stamina.Length > 0 && staminaMax.Length > 0) parts.Add($"体力 {stamina}/{staminaMax}");
                var train = Text(data, "current_train_score");
                var trainMax = Text(data, "max_train_score");
                if (train.Length > 0 && trainMax.Length > 0) parts.Add($"每日实训 {train}/{trainMax}");
                break;
            }
        }

        return string.Join(" · ", parts);
    }

    // ---------- 元素主色（卡片左侧点缀、详情页渐变都用它） ----------

    private static string ElementAccent(string element)
    {
        var key = element.Trim().ToLowerInvariant();
        return key switch
        {
            "pyro" or "fire" or "火" => "#E2603F",
            "hydro" or "water" or "水" => "#3F8AE0",
            "anemo" or "wind" or "风" => "#4FB39A",
            "electro" or "lightning" or "雷" => "#9C6BD6",
            "cryo" or "ice" or "冰" => "#4FB3CC",
            "geo" or "rock" or "岩" => "#C9A227",
            "dendro" or "grass" or "草" => "#7FB93F",
            "quantum" or "量子" => "#6C5FE0",
            "imaginary" or "虚数" => "#D6B341",
            "physical" or "物理" => "#8A93A0",
            "200" or "冰属性" => "#4FB3CC",
            "201" or "火属性" => "#E2603F",
            "202" or "电属性" => "#9C6BD6",
            "203" or "物理属性" => "#8A93A0",
            "204" or "以太属性" => "#2FA36B",
            "205" or "风属性" => "#4FB39A",
            _ => "#4EA4DD"
        };
    }

    /// <summary>区服显示名 → 官方接口的区服代码。财报卡片里的 region 通常已经是代码，这里只兜底显示名。</summary>
    public static string ServerCodeOf(string? code, string? displayName)
    {
        var c = (code ?? string.Empty).Trim();
        if (LooksLikeServerCode(c)) return c;

        var d = (displayName ?? string.Empty).Trim();
        if (LooksLikeServerCode(d)) return d;

        return d switch
        {
            "天空岛" or "官服" or "天空岛 · 官服" => "cn_gf01",
            "世界树" or "B服" or "世界树 · B服" => "cn_qd01",
            "星穹列车" or "星穹列车 · 官服" => "prod_gf_cn",
            "新艾利都" or "新艾利都 · 官服" => "prod_gf_cn",
            "未名市" or "未名市 · 官服" => "cn_prod_gf01",
            "全服" or "安卓一服" or "安卓官服" => "android01",
            _ => string.Empty
        };
    }

    private static bool LooksLikeServerCode(string value)
        => value.Length is >= 5 and <= 24
           && (value.StartsWith("cn_", StringComparison.OrdinalIgnoreCase)
               || value.StartsWith("prod_", StringComparison.OrdinalIgnoreCase)
               || value.StartsWith("android", StringComparison.OrdinalIgnoreCase)
               || value.StartsWith("ios", StringComparison.OrdinalIgnoreCase)
               || value.StartsWith("pc", StringComparison.OrdinalIgnoreCase)
               || value.StartsWith("os_", StringComparison.OrdinalIgnoreCase)
               || value.StartsWith("usa", StringComparison.OrdinalIgnoreCase)
               || value.StartsWith("eur", StringComparison.OrdinalIgnoreCase)
               || value.StartsWith("asia", StringComparison.OrdinalIgnoreCase)
               || value.StartsWith("cht", StringComparison.OrdinalIgnoreCase)
               || value.StartsWith("gf", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 绝区零的属性数字代码 → 中文。element_type 只是大类，同一大类下还分特殊属性
    /// （叶瞬光 200/4=锐化、仪玄 205/2=玄墨），所以要同时看 sub_element_type。
    /// 这张对照表是用官方百科每个代理人词条的 role_attribute 逐条反查出来的，不是猜的。
    /// </summary>
    private static string NapElementName(string code, string? sub = null)
    {
        var subKey = code.Trim() + "/" + (sub ?? string.Empty).Trim();
        switch (subKey)
        {
            case "200/0": return "物理";
            case "200/4": return "锐化";
            case "201/0": return "火";
            case "202/1": return "烈霜";
            case "203/0": return "电";
            case "204/0": return "风";
            case "205/0": return "以太";
            case "205/2": return "玄墨";
            case "300/0": return "流明";
        }

        // 只有大类、没有特殊属性代码时，按官方大类给中文名。
        return code.Trim() switch
        {
            "200" => "物理",
            "201" => "火",
            "202" => "冰",
            "203" => "电",
            "204" => "风",
            "205" => "以太",
            _ => string.Empty
        };
    }
    /// <summary>绝区零的代理人职业代码 → 中文。</summary>
    private static string NapProfessionName(string code) => code.Trim() switch
    {
        "1" => "强攻",
        "2" => "击破",
        "3" => "异常",
        "4" => "支援",
        "5" => "防护",
        "6" => "命破",
        _ => string.Empty
    };

    /// <summary>星铁的战斗属性代码 → 中文（接口给的是 quantum / ice 这类英文键）。</summary>
    private static string HsrElementName(string code) => code.Trim().ToLowerInvariant() switch
    {
        "physical" or "physical_con" => "物理",
        "fire" => "火",
        "ice" => "冰",
        "thunder" or "lightning" => "雷",
        "wind" => "风",
        "quantum" => "量子",
        "imaginary" => "虚数",
        _ => code.Trim()
    };

    /// <summary>星铁的命途代码（base_type 数字）→ 中文。</summary>
    private static string HsrPathName(string code) => code.Trim() switch
    {
        "1" => "毁灭",
        "2" => "巡猎",
        "3" => "智识",
        "4" => "同谐",
        "5" => "虚无",
        "6" => "存护",
        "7" => "丰饶",
        "8" => "记忆",
        "9" => "欢愉",
        _ => string.Empty
    };

    /// <summary>原神的武器类型数字代码 → 中文（角色卡片的副标题用）。</summary>
    private static string WeaponTypeName(string code) => code.Trim() switch
    {
        "1" => "单手剑",
        "10" => "法器",
        "11" => "双手剑",
        "12" => "弓",
        "13" => "长柄武器",
        _ => string.Empty
    };

    /// <summary>原神圣遗物 / 武器属性的数字代码 → 中文标签（米游社用 property_type 数字）。</summary>
    private static string PropOf(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return string.Empty;
        var code = Text(el, "property_type");
        if (code.Length == 0) return string.Empty;
        return code switch
        {
            "1" => "基础生命值",
            "2" => "生命值",
            "3" => "生命值",
            "4" => "基础攻击力",
            "5" => "攻击力",
            "6" => "攻击力",
            "7" => "基础防御力",
            "8" => "防御力",
            "9" => "防御力",
            "2000" => "生命值上限",
            "2001" => "攻击力",
            "2002" => "防御力",
            "20" => "暴击率",
            "21" => "暴击率",
            "22" => "暴击伤害",
            "23" => "元素充能效率",
            "26" => "治疗加成",
            "27" => "受治疗加成",
            "28" => "元素精通",
            "30" => "物理伤害加成",
            "40" => "火元素伤害加成",
            "41" => "雷元素伤害加成",
            "42" => "水元素伤害加成",
            "43" => "草元素伤害加成",
            "44" => "风元素伤害加成",
            "45" => "岩元素伤害加成",
            "46" => "冰元素伤害加成",
            _ => $"属性 {code}"
        };
    }
}



