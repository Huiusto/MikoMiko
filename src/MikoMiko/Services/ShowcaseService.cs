using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using MikoMiko.Models;

namespace MikoMiko.Services;

/// <summary>
/// 公开 UID 展示栏查询（数据来源 Enka.Network，社区公开接口）。
/// 只取真实返回值：接口不可用时返回中文原因，绝不填充假数据。
/// </summary>
public static class ShowcaseService
{
    private static readonly HttpClient Http = CreateClient();
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static DateTime _lastRequestUtc = DateTime.MinValue;
    private static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);

    private static HttpClient CreateClient()
    {
        // 不走系统代理（本机常见 Clash 等代理残留会让请求一直挂着），
        // 固定 HTTP/1.1 并开启压缩，超时压到 15 秒，失败就如实提示。
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(10),
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestVersion = HttpVersion.Version11;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MikoMiko/1.2.00 (Windows; UID lookup)");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    }

    /// <summary>哪些游戏支持公开 UID 查询。</summary>
    public static bool Supports(string gameKey) => gameKey is "genshin" or "hkrpg" or "nap";

    public static string GameLabel(string gameKey) => gameKey switch
    {
        "genshin" => "原神",
        "hkrpg" => "崩坏：星穹铁道",
        "nap" => "绝区零",
        _ => "该游戏"
    };

    private static string CacheDir
    {
        get
        {
            var dir = Path.Combine(SettingsService.CacheDirectory, "showcase");
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }
    }

    private static string CachePath(string gameKey, string uid) => Path.Combine(CacheDir, $"{gameKey}-{uid}.json");

    /// <summary>查询一个 UID 的展示栏数据；返回 (数据, 中文错误原因)。</summary>
    public static async Task<(ShowcaseProfile? Profile, string Error)> FetchAsync(string gameKey, string uid, bool force = false)
    {
        if (!Supports(gameKey)) return (null, $"{GameLabel(gameKey)}暂不支持 UID 查询");
        if (string.IsNullOrWhiteSpace(uid)) return (null, "请输入 UID");
        if (!uid.All(char.IsDigit)) return (null, "UID 只能是数字");
        if (uid.Length is < 8 or > 10) return (null, "UID 位数不正确（一般为 9 位）");

        var path = CachePath(gameKey, uid);
        Trace($"ENTER {gameKey} {uid} force={force}");
        if (!force && TryReadCache(path, out var cached))
        {
            Trace("CACHE hit");
            var profile = Parse(gameKey, cached!, uid);
            if (profile is not null) return (profile, string.Empty);
        }
        Trace("CACHE miss");

        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var wait = MinInterval - (DateTime.UtcNow - _lastRequestUtc);
            if (wait > TimeSpan.Zero) await Task.Delay(wait).ConfigureAwait(false);
            _lastRequestUtc = DateTime.UtcNow;

            var url = gameKey switch
            {
                "genshin" => $"https://enka.network/api/uid/{uid}",
                "hkrpg" => $"https://enka.network/api/hsr/uid/{uid}",
                _ => $"https://enka.network/api/zzz/uid/{uid}"
            };

            var sw = System.Diagnostics.Stopwatch.StartNew();
            Trace($"GET {url}");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            Trace($"HEAD {(int)response.StatusCode}");
            var bytes = await response.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
            var body = System.Text.Encoding.UTF8.GetString(bytes);
            Trace($"DONE {(int)response.StatusCode} {sw.ElapsedMilliseconds}ms len={body.Length}");

            if (!response.IsSuccessStatusCode)
            {
                return (null, ErrorText(response.StatusCode, body));
            }

            try
            {
                File.WriteAllText(path, body);
            }
            catch
            {
                // 缓存失败不影响本次结果
            }

            var profile = Parse(gameKey, body, uid);
            return profile is null
                ? (null, "接口返回内容无法解析，可能该 UID 没有公开展示栏")
                : (profile, string.Empty);
        }
        catch (OperationCanceledException)
        {
            Trace("TIMEOUT");
            return (null, "查询超时（15 秒内 Enka.Network 没有响应），请检查网络后点「重试」");
        }
        catch (Exception ex)
        {
            Trace($"EX {ex.GetType().Name}: {ex.Message}");
            return (null, "网络异常，暂时无法连接 Enka.Network");
        }
        finally
        {
            Gate.Release();
        }
    }

    private static bool TraceEnabled { get; } =
        string.Equals(Environment.GetEnvironmentVariable("MIKOMIKO_TRACE"), "1", StringComparison.Ordinal);

    private static void Trace(string message)
    {
        if (!TraceEnabled) return;
        try
        {
            File.AppendAllText(
                Path.Combine(Path.GetTempPath(), "enka-trace.txt"),
                $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
            // 追踪失败不影响查询
        }
    }

    private static bool TryReadCache(string path, out string? body)
    {
        body = null;
        try
        {
            if (!File.Exists(path)) return false;
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > CacheTtl) return false;
            body = File.ReadAllText(path);
            return body.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static string ErrorText(HttpStatusCode code, string body)
    {
        var message = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("message", out var m)) message = m.GetString() ?? string.Empty;
        }
        catch
        {
            // 忽略
        }

        return code switch
        {
            HttpStatusCode.NotFound => "UID 不存在，或该账号没有公开展示栏",
            HttpStatusCode.TooManyRequests => "请求过于频繁，请稍后再试",
            HttpStatusCode.BadRequest => $"UID 无法解析：{message}",
            (HttpStatusCode)424 => "公开展示栏没有收录这个角色所在的服务器（国服世界树 / B 服、部分渠道服常见），所以只能显示官方战绩卡片上的账号统计，角色明细需要等米游社开放该服区的展示栏接口",
            _ => $"查询失败（HTTP {(int)code}）{(string.IsNullOrWhiteSpace(message) ? string.Empty : "：" + message)}"
        };
    }

    private static ShowcaseProfile? Parse(string gameKey, string body, string uid)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            return gameKey switch
            {
                "genshin" => ParseGenshin(root, uid),
                "hkrpg" => ParseHsr(root, uid),
                "nap" => ParseZzz(root, uid),
                _ => null
            };
        }
        catch
        {
            return null;
        }
    }

    private static string Str(JsonElement node, string name)
        => node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString() ?? string.Empty,
                JsonValueKind.Number => v.ToString(),
                _ => string.Empty
            }
            : string.Empty;

    private static int Int(JsonElement node, string name)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var s)) return s;
        return 0;
    }

    private static double Dbl(JsonElement node, string name)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name, out var v)) return 0;
        return v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : 0;
    }

    private static string Percent(double value, bool isPercent)
        => isPercent
            ? (value * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%"
            : Math.Round(value).ToString(CultureInfo.InvariantCulture);

    private static string PercentDirect(double value)
        => value.ToString("0.0", CultureInfo.InvariantCulture) + "%";

    private static string RegionLabel(string region) => region switch
    {
        "cn_gf01" => "天空岛",
        "cn_qd01" => "世界树",
        "os_usa" => "美服",
        "os_euro" => "欧服",
        "os_asia" => "亚服",
        "os_cht" => "台港澳服",
        "prod_gf_cn" => "国服",
        "prod_gf_us" => "美服",
        "prod_gf_eu" => "欧服",
        "prod_gf_jp" => "亚服",
        "prod_gf_sg" => "东南亚服",
        _ => string.Empty
    };

    // ── 原神 ────────────────────────────────────────────────────────────────
    private static ShowcaseProfile ParseGenshin(JsonElement root, string uid)
    {
        if (!root.TryGetProperty("playerInfo", out var player)) return null;

        var region = Str(root, "region");
        var profile = new ShowcaseProfile
        {
            GameKey = "genshin",
            Uid = Str(root, "uid") is { Length: > 0 } u ? u : uid,
            Nickname = Str(player, "nickname"),
            Level = Int(player, "level"),
            Signature = Str(player, "signature"),
            WorldLevel = Int(player, "worldLevel"),
            RegionName = RegionLabel(region),
            FetchedUtc = DateTime.UtcNow
        };

        var achievements = Int(player, "finishAchievementNum");
        if (achievements > 0) profile.Facts.Add(new ShowStat("成就达成", achievements.ToString(CultureInfo.InvariantCulture)));
        if (profile.WorldLevel > 0) profile.Facts.Add(new ShowStat("世界等级", profile.WorldLevel.ToString(CultureInfo.InvariantCulture)));

        var towerFloor = Int(player, "towerFloorIndex");
        var towerLevel = Int(player, "towerLevelIndex");
        if (towerFloor > 0)
        {
            profile.Facts.Add(new ShowStat("深境螺旋", towerLevel > 0 ? $"{towerFloor}-{towerLevel}" : $"{towerFloor} 层"));
        }

        if (root.TryGetProperty("avatarInfoList", out var avatars) && avatars.ValueKind == JsonValueKind.Array)
        {
            foreach (var avatar in avatars.EnumerateArray())
            {
                var character = ParseGenshinAvatar(avatar);
                if (character is not null) profile.Characters.Add(character);
            }

            profile.Facts.Add(new ShowStat("展示栏角色", profile.Characters.Count.ToString(CultureInfo.InvariantCulture)));
            var maxFavor = profile.Characters.Count(c => c.Favor >= 10);
            if (maxFavor > 0) profile.Facts.Add(new ShowStat("满好感角色", maxFavor.ToString(CultureInfo.InvariantCulture)));
            var maxLevel = profile.Characters.Count(c => c.Level >= 90);
            if (maxLevel > 0) profile.Facts.Add(new ShowStat("满级角色", maxLevel.ToString(CultureInfo.InvariantCulture)));
        }

        return profile;
    }

    private static ShowCharacter? ParseGenshinAvatar(JsonElement avatar)
    {
        var id = Int(avatar, "avatarId");
        if (id <= 0) return null;

        var idText = id.ToString(CultureInfo.InvariantCulture);
        var entry = ShowcaseCatalog.Avatar("genshin", idText);

        var character = new ShowCharacter
        {
            Id = idText,
            Name = entry.Name,
            Rarity = entry.Rarity > 0 ? entry.Rarity : 5,
            Element = entry.Element,
            SubType = entry.Sub,
            AccentHex = ShowcaseCatalog.ElementColor(entry.Element),
            IconUrl = string.IsNullOrWhiteSpace(entry.IconUrl) ? ShowcaseCatalog.GenshinIconUrl(entry.Icon) : entry.IconUrl,
            SplashUrl = ShowcaseCatalog.Splash("genshin", idText, entry.Icon)
        };
        ShowcaseService.Trace($"splash {character.Name}({idText}) icon={entry.Icon} splash={character.SplashUrl}");

        if (avatar.TryGetProperty("propMap", out var propMap))
        {
            character.Level = PropMapValue(propMap, "4001");
        }

        if (avatar.TryGetProperty("fetterInfo", out var fetter)) character.Favor = Int(fetter, "expLevel");
        if (avatar.TryGetProperty("talentIdList", out var talentIds) && talentIds.ValueKind == JsonValueKind.Array)
        {
            character.Rank = talentIds.GetArrayLength();
        }

        if (avatar.TryGetProperty("skillLevelMap", out var skills) && skills.ValueKind == JsonValueKind.Object)
        {
            var labels = new[] { "普通攻击", "元素战技", "元素爆发" };
            var index = 0;
            foreach (var skill in skills.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                var level = skill.Value.ValueKind == JsonValueKind.Number && skill.Value.TryGetInt32(out var lv) ? lv : 0;
                var label = index < labels.Length ? labels[index] : "其他天赋";
                character.Talents.Add(new ShowStat(label, level > 0 ? $"Lv.{level}" : "—"));
                index++;
            }
        }

        if (avatar.TryGetProperty("fightPropMap", out var fightProps) && fightProps.ValueKind == JsonValueKind.Object)
        {
            foreach (var (propId, label, isPercent) in ShowcaseCatalog.GenshinProps)
            {
                if (!fightProps.TryGetProperty(propId.ToString(CultureInfo.InvariantCulture), out var value)) continue;
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var d) || d <= 0) continue;
                character.Stats.Add(new ShowStat(label, Percent(d, isPercent)));
            }
        }

        if (avatar.TryGetProperty("equipList", out var equips) && equips.ValueKind == JsonValueKind.Array)
        {
            foreach (var equip in equips.EnumerateArray())
            {
                if (equip.TryGetProperty("weapon", out var weapon)) ParseGenshinWeapon(equip, weapon, character);
                else if (equip.TryGetProperty("reliquary", out var reliquary)) ParseGenshinArtifact(equip, reliquary, character);
            }
        }

        return character;
    }

    private static int PropMapValue(JsonElement propMap, string key)
    {
        if (propMap.ValueKind != JsonValueKind.Object || !propMap.TryGetProperty(key, out var node)) return 0;
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty("val", out var val)) return 0;
        if (val.ValueKind == JsonValueKind.String && int.TryParse(val.GetString(), out var s)) return s;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var n)) return n;
        return 0;
    }

    private static void ParseGenshinWeapon(JsonElement equip, JsonElement weapon, ShowCharacter character)
    {
        var itemId = Int(equip, "itemId").ToString(CultureInfo.InvariantCulture);
        var entry = ShowcaseCatalog.Weapon("genshin", itemId);

        character.WeaponName = string.IsNullOrWhiteSpace(entry.Name) ? $"武器 #{itemId}" : entry.Name;
        character.WeaponLevelText = Int(weapon, "level") is var wl and > 0 ? $"Lv.{wl}" : string.Empty;

        if (weapon.TryGetProperty("affixMap", out var affix) && affix.ValueKind == JsonValueKind.Object)
        {
            var first = affix.EnumerateObject().FirstOrDefault();
            if (first.Value.ValueKind == JsonValueKind.Number && first.Value.TryGetInt32(out var refine))
            {
                character.WeaponRankText = $"精炼 {refine + 1} 阶";
            }
        }

        if (equip.TryGetProperty("flat", out var flat))
        {
            var icon = Str(flat, "icon");
            character.WeaponIconUrl = string.IsNullOrWhiteSpace(entry.IconUrl)
                ? ShowcaseCatalog.GenshinIconUrl(icon)
                : entry.IconUrl;

            if (flat.TryGetProperty("weaponStats", out var stats) && stats.ValueKind == JsonValueKind.Array)
            {
                foreach (var stat in stats.EnumerateArray())
                {
                    var prop = Str(stat, "appendPropId");
                    var (label, isPercent) = ShowcaseCatalog.GenshinAppendProp(prop);
                    var value = Dbl(stat, "statValue");
                    if (value <= 0) continue;
                    character.WeaponStats.Add(new ShowStat(label, isPercent ? PercentDirect(value) : Math.Round(value).ToString(CultureInfo.InvariantCulture)));
                }
            }
        }
    }

    private static void ParseGenshinArtifact(JsonElement equip, JsonElement reliquary, ShowCharacter character)
    {
        var flat = equip.TryGetProperty("flat", out var f) ? f : default;
        var setId = Int(flat, "setId").ToString(CultureInfo.InvariantCulture);
        var setEntry = ShowcaseCatalog.Set("genshin", setId);
        var icon = Str(flat, "icon");

        var artifact = new ShowArtifact
        {
            Slot = ShowcaseCatalog.GenshinSlot(Str(flat, "equipType")),
            SetName = string.IsNullOrWhiteSpace(setEntry.Name) ? $"套装 #{setId}" : setEntry.Name,
            Name = string.IsNullOrWhiteSpace(setEntry.Name) ? "圣遗物" : setEntry.Name,
            IconUrl = string.IsNullOrWhiteSpace(setEntry.IconUrl) ? ShowcaseCatalog.GenshinIconUrl(icon) : setEntry.IconUrl,
            Level = Math.Max(0, Int(reliquary, "level") - 1),
            Rarity = Int(flat, "rankLevel") is var r and > 0 ? r : 5
        };

        if (flat.ValueKind == JsonValueKind.Object && flat.TryGetProperty("reliquaryMainstat", out var main))
        {
            var (label, isPercent) = ShowcaseCatalog.GenshinAppendProp(Str(main, "mainPropId"));
            var value = Dbl(main, "statValue");
            artifact.Main.Add(new ShowStat(label, isPercent ? PercentDirect(value / 10.0) : Math.Round(value).ToString(CultureInfo.InvariantCulture)));
        }

        if (flat.ValueKind == JsonValueKind.Object && flat.TryGetProperty("reliquarySubstats", out var subs) && subs.ValueKind == JsonValueKind.Array)
        {
            foreach (var sub in subs.EnumerateArray())
            {
                var (label, isPercent) = ShowcaseCatalog.GenshinAppendProp(Str(sub, "appendPropId"));
                var value = Dbl(sub, "statValue");
                if (value <= 0) continue;
                artifact.Sub.Add(new ShowStat(label, isPercent ? PercentDirect(value / 10.0) : Math.Round(value).ToString(CultureInfo.InvariantCulture)));
            }
        }

        character.Artifacts.Add(artifact);
    }

    // ── 星穹铁道 ────────────────────────────────────────────────────────────
    private static ShowcaseProfile ParseHsr(JsonElement root, string uid)
    {
        if (!root.TryGetProperty("detailInfo", out var info)) return null;

        var profile = new ShowcaseProfile
        {
            GameKey = "hkrpg",
            Uid = Str(root, "uid") is { Length: > 0 } u ? u : uid,
            Nickname = Str(info, "nickname"),
            Level = Int(info, "level"),
            Signature = Str(info, "signature"),
            WorldLevel = Int(info, "worldLevel"),
            RegionName = RegionLabel(Str(root, "region")),
            FetchedUtc = DateTime.UtcNow
        };

        if (info.TryGetProperty("recordInfo", out var record))
        {
            if (Int(record, "achievementCount") is var ach and > 0) profile.Facts.Add(new ShowStat("成就达成", ach.ToString(CultureInfo.InvariantCulture)));
            if (Int(record, "avatarCount") is var ac and > 0) profile.Facts.Add(new ShowStat("角色数量", ac.ToString(CultureInfo.InvariantCulture)));
            if (Int(record, "relicCount") is var rc and > 0) profile.Facts.Add(new ShowStat("遗器数量", rc.ToString(CultureInfo.InvariantCulture)));
            if (Int(record, "equipmentCount") is var ec and > 0) profile.Facts.Add(new ShowStat("光锥数量", ec.ToString(CultureInfo.InvariantCulture)));
            if (Int(record, "bookCount") is var bc and > 0) profile.Facts.Add(new ShowStat("图鉴阅读物", bc.ToString(CultureInfo.InvariantCulture)));
            if (Int(record, "musicCount") is var mc and > 0) profile.Facts.Add(new ShowStat("音乐数量", mc.ToString(CultureInfo.InvariantCulture)));
            if (Int(record, "maxRogueChallengeScore") is var rogue and > 0) profile.Facts.Add(new ShowStat("模拟宇宙最高分", rogue.ToString(CultureInfo.InvariantCulture)));
        }
        if (Int(info, "friendCount") is var fc and > 0) profile.Facts.Add(new ShowStat("好友数", fc.ToString(CultureInfo.InvariantCulture)));

        if (profile.WorldLevel > 0) profile.Facts.Add(new ShowStat("均衡等级", profile.WorldLevel.ToString(CultureInfo.InvariantCulture)));

        if (info.TryGetProperty("avatarDetailList", out var avatars) && avatars.ValueKind == JsonValueKind.Array)
        {
            foreach (var avatar in avatars.EnumerateArray())
            {
                var character = ParseHsrAvatar(avatar);
                if (character is not null) profile.Characters.Add(character);
            }

            profile.Facts.Add(new ShowStat("展示栏角色", profile.Characters.Count.ToString(CultureInfo.InvariantCulture)));
        }

        return profile;
    }

    private static ShowCharacter? ParseHsrAvatar(JsonElement avatar)
    {
        var id = Int(avatar, "avatarId");
        if (id <= 0) return null;

        var idText = id.ToString(CultureInfo.InvariantCulture);
        var entry = ShowcaseCatalog.Avatar("hkrpg", idText);

        var character = new ShowCharacter
        {
            Id = idText,
            Name = entry.Name,
            Rarity = entry.Rarity > 0 ? entry.Rarity : 3,
            Element = entry.Element,
            SubType = entry.Sub,
            AccentHex = ShowcaseCatalog.ElementColor(entry.Element),
            IconUrl = entry.IconUrl,
            SplashUrl = ShowcaseCatalog.Splash("hkrpg", idText, entry.Icon)
        };

        character.Level = Int(avatar, "level");
        character.Rank = Int(avatar, "rank");
        if (character.Rank > 0) character.Favor = character.Rank;

        if (avatar.TryGetProperty("skillTreeList", out var skills) && skills.ValueKind == JsonValueKind.Array)
        {
            var levels = skills.EnumerateArray().Select(s => Int(s, "level")).Where(l => l > 0).ToList();
            if (levels.Count > 0)
            {
                character.Talents.Add(new ShowStat("已加点行迹", levels.Count.ToString(CultureInfo.InvariantCulture)));
                character.Talents.Add(new ShowStat("最高行迹等级", $"Lv.{levels.Max()}"));
            }
        }

        if (avatar.TryGetProperty("equipment", out var equipment) && equipment.ValueKind == JsonValueKind.Object)
        {
            var tid = Int(equipment, "tid").ToString(CultureInfo.InvariantCulture);
            var cone = ShowcaseCatalog.Weapon("hkrpg", tid);
            character.WeaponName = string.IsNullOrWhiteSpace(cone.Name) ? $"光锥 #{tid}" : cone.Name;
            character.WeaponIconUrl = cone.IconUrl;
            character.WeaponLevelText = Int(equipment, "level") is var wl and > 0 ? $"Lv.{wl}" : string.Empty;
            if (Int(equipment, "rank") is var rank and > 0) character.WeaponRankText = $"叠影 {rank} 阶";

            if (equipment.TryGetProperty("_flat", out var flat) && flat.ValueKind == JsonValueKind.Object
                && flat.TryGetProperty("props", out var props) && props.ValueKind == JsonValueKind.Array)
            {
                foreach (var stat in props.EnumerateArray())
                {
                    var (label, isPercent) = ShowcaseCatalog.HsrProp(Str(stat, "type"));
                    var value = Dbl(stat, "value");
                    if (value <= 0) continue;
                    character.WeaponStats.Add(new ShowStat(label, isPercent ? Percent(value, true) : Math.Round(value).ToString(CultureInfo.InvariantCulture)));
                }
            }
        }

        if (avatar.TryGetProperty("relicList", out var relics) && relics.ValueKind == JsonValueKind.Array)
        {
            foreach (var relic in relics.EnumerateArray())
            {
                var artifact = new ShowArtifact();
                var tid = Int(relic, "tid").ToString(CultureInfo.InvariantCulture);
                artifact.Slot = ShowcaseCatalog.HsrRelicSlot(Int(relic, "type"));
                artifact.Level = Int(relic, "level");

                if (relic.TryGetProperty("_flat", out var flat) && flat.ValueKind == JsonValueKind.Object)
                {
                    var set = ShowcaseCatalog.Set("hkrpg", Int(flat, "setID").ToString(CultureInfo.InvariantCulture));
                    artifact.SetName = string.IsNullOrWhiteSpace(set.Name) ? "遗器套装" : set.Name;
                    artifact.Name = artifact.SetName;
                    artifact.IconUrl = set.IconUrl;
                    if (set.Rarity > 0) artifact.Rarity = set.Rarity;

                    if (flat.TryGetProperty("props", out var props) && props.ValueKind == JsonValueKind.Array)
                    {
                        var first = true;
                        foreach (var stat in props.EnumerateArray())
                        {
                            var (label, isPercent) = ShowcaseCatalog.HsrProp(Str(stat, "type"));
                            var value = Dbl(stat, "value");
                            if (value <= 0) continue;
                            var text = isPercent ? Percent(value, true) : Math.Round(value).ToString(CultureInfo.InvariantCulture);
                            if (first)
                            {
                                artifact.Main.Add(new ShowStat(label, text));
                                first = false;
                            }
                            else
                            {
                                artifact.Sub.Add(new ShowStat(label, text));
                            }
                        }
                    }
                }

                character.Artifacts.Add(artifact);
            }
        }

        // 星铁展示栏不返回面板属性（攻击/暴击等），这里只列接口真实返回的成长数据。
        if (character.Level > 0) character.Stats.Add(new ShowStat("角色等级", $"Lv.{character.Level}"));
        if (character.Rank > 0) character.Stats.Add(new ShowStat("星魂", character.Rank.ToString(CultureInfo.InvariantCulture)));
        if (character.Talents.Count >= 1) character.Stats.Add(new ShowStat("已加点行迹", character.Talents[0].Value));
        if (character.Talents.Count >= 2) character.Stats.Add(new ShowStat("最高行迹", character.Talents[1].Value));
        if (!string.IsNullOrWhiteSpace(character.WeaponName)) character.Stats.Add(new ShowStat("光锥", character.WeaponName));
        if (character.Artifacts.Count > 0) character.Stats.Add(new ShowStat("遗器件数", character.Artifacts.Count.ToString(CultureInfo.InvariantCulture)));

        return character;
    }

    // ── 绝区零 ──────────────────────────────────────────────────────────────
    private static ShowcaseProfile ParseZzz(JsonElement root, string uid)
    {
        if (!root.TryGetProperty("PlayerInfo", out var player)) return null;
        var social = player.TryGetProperty("SocialDetail", out var s) ? s : default;
        var detail = social.ValueKind == JsonValueKind.Object && social.TryGetProperty("ProfileDetail", out var pd) ? pd : default;

        var profile = new ShowcaseProfile
        {
            GameKey = "nap",
            Uid = Str(detail, "Uid") is { Length: > 0 } u ? u : uid,
            Nickname = Str(detail, "Nickname"),
            Level = Int(detail, "Level"),
            Signature = Str(social, "Desc"),
            FetchedUtc = DateTime.UtcNow
        };

        if (player.TryGetProperty("ShowcaseDetail", out var showcase) && showcase.ValueKind == JsonValueKind.Object
            && showcase.TryGetProperty("AvatarList", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var avatar in list.EnumerateArray())
            {
                var character = ParseZzzAvatar(avatar);
                if (character is not null) profile.Characters.Add(character);
            }

            profile.Facts.Add(new ShowStat("展示栏角色", profile.Characters.Count.ToString(CultureInfo.InvariantCulture)));
        }

        if (social.ValueKind == JsonValueKind.Object && social.TryGetProperty("MedalList", out var medals) && medals.ValueKind == JsonValueKind.Array)
        {
            profile.Facts.Add(new ShowStat("荣誉勋章", medals.GetArrayLength().ToString(CultureInfo.InvariantCulture)));
        }
        if (profile.Level > 0) profile.Facts.Add(new ShowStat("绳匠等级", profile.Level.ToString(CultureInfo.InvariantCulture)));
        if (player.TryGetProperty("ShowcaseDetail", out var sd) && sd.ValueKind == JsonValueKind.Object
            && sd.TryGetProperty("AvatarList", out var al) && al.ValueKind == JsonValueKind.Array)
        {
            var fav = al.EnumerateArray().Count(a => a.ValueKind == JsonValueKind.Object
                && a.TryGetProperty("IsFavorite", out var f) && f.ValueKind == JsonValueKind.True);
            if (fav > 0) profile.Facts.Add(new ShowStat("收藏代理人", fav.ToString(CultureInfo.InvariantCulture)));
        }

        return profile;
    }

    private static ShowCharacter? ParseZzzAvatar(JsonElement avatar)
    {
        var id = Int(avatar, "Id");
        if (id <= 0) return null;

        var idText = id.ToString(CultureInfo.InvariantCulture);
        var entry = ShowcaseCatalog.Avatar("nap", idText);

        var character = new ShowCharacter
        {
            Id = idText,
            Name = entry.Name,
            Rarity = entry.Rarity > 0 ? entry.Rarity : 4,
            Element = entry.Element,
            SubType = entry.Sub,
            AccentHex = ShowcaseCatalog.ElementColor(entry.Element),
            IconUrl = entry.IconUrl
        };

        character.Level = Int(avatar, "Level");
        character.Rank = Int(avatar, "UpgradeId");

        if (avatar.TryGetProperty("SkillLevelList", out var skills) && skills.ValueKind == JsonValueKind.Array)
        {
            foreach (var skill in skills.EnumerateArray().OrderBy(item => Int(item, "Index")))
            {
                var index = Int(skill, "Index");
                var level = Int(skill, "Level");
                if (level <= 0) continue;
                var label = index switch
                {
                    0 => "普通攻击",
                    1 => "闪避",
                    2 => "支援技",
                    3 => "特殊技",
                    5 => "连携技",
                    6 => "终结技",
                    _ => $"技能 {index}"
                };
                character.Talents.Add(new ShowStat(label, $"Lv.{level}"));
            }
        }

        if (avatar.TryGetProperty("Weapon", out var weapon) && weapon.ValueKind == JsonValueKind.Object)
        {
            var wid = Int(weapon, "Id").ToString(CultureInfo.InvariantCulture);
            var engine = ShowcaseCatalog.Weapon("nap", wid);
            character.WeaponName = string.IsNullOrWhiteSpace(engine.Name) ? $"音擎 #{wid}" : engine.Name;
            character.WeaponIconUrl = engine.IconUrl;
            character.WeaponLevelText = Int(weapon, "Level") is var wl and > 0 ? $"Lv.{wl}" : string.Empty;
            if (Int(weapon, "UpgradeLevel") is var mod and > 0) character.WeaponRankText = $"精炼 {mod} 阶";
        }

        if (avatar.TryGetProperty("EquippedList", out var discs) && discs.ValueKind == JsonValueKind.Array)
        {
            foreach (var disc in discs.EnumerateArray())
            {
                if (!disc.TryGetProperty("Equipment", out var equipment) || equipment.ValueKind != JsonValueKind.Object) continue;

                var artifact = new ShowArtifact
                {
                    Slot = ShowcaseCatalog.ZzzDiscSlot(Int(disc, "Slot")),
                    Level = Int(equipment, "Level")
                };

                // 套装名/套装图标同样来自官方图鉴桥接，取不到就留空，不猜。
                var discInfo = ShowcaseCatalog.NapDisc(Int(equipment, "Id"));
                if (!string.IsNullOrWhiteSpace(discInfo.SetName)) artifact.SetName = discInfo.SetName;
                if (!string.IsNullOrWhiteSpace(discInfo.IconUrl)) artifact.IconUrl = discInfo.IconUrl;

                if (equipment.TryGetProperty("MainPropertyList", out var mainProps) && mainProps.ValueKind == JsonValueKind.Array)
                {
                    foreach (var prop in mainProps.EnumerateArray())
                    {
                        var (label, isPercent) = ShowcaseCatalog.ZzzProp(Int(prop, "PropertyId"));
                        var value = Dbl(prop, "PropertyValue");
                        artifact.Main.Add(new ShowStat(label, isPercent ? PercentDirect(value / 10.0) : Math.Round(value).ToString(CultureInfo.InvariantCulture)));
                    }
                }

                if (equipment.TryGetProperty("RandomPropertyList", out var randomProps) && randomProps.ValueKind == JsonValueKind.Array)
                {
                    foreach (var prop in randomProps.EnumerateArray())
                    {
                        var (label, isPercent) = ShowcaseCatalog.ZzzProp(Int(prop, "PropertyId"));
                        var value = Dbl(prop, "PropertyValue");
                        artifact.Sub.Add(new ShowStat(label, isPercent ? PercentDirect(value / 10.0) : Math.Round(value).ToString(CultureInfo.InvariantCulture)));
                    }
                }

                character.Artifacts.Add(artifact);
            }
        }

        // 绝区零展示栏同样没有面板属性，按真实返回的等级/突破/核心技/音擎/驱动盘列出来。
        if (character.Level > 0) character.Stats.Add(new ShowStat("代理人等级", $"Lv.{character.Level}"));
        if (Int(avatar, "PromotionLevel") is var promo and > 0) character.Stats.Add(new ShowStat("突破等级", promo.ToString(CultureInfo.InvariantCulture)));
        if (Int(avatar, "CoreSkillEnhancement") is var core and > 0) character.Stats.Add(new ShowStat("核心技", $"{(char)('A' + Math.Min(core - 1, 5))} 级"));
        if (!string.IsNullOrWhiteSpace(character.WeaponName)) character.Stats.Add(new ShowStat("音擎", character.WeaponName));
        if (character.Artifacts.Count > 0) character.Stats.Add(new ShowStat("驱动盘", $"{character.Artifacts.Count} 件"));

        // 套装件数分布（只统计接口返回的已装备驱动盘，套装名取不到的不计入）
        var setGroups = character.Artifacts
            .Where(a => !string.IsNullOrWhiteSpace(a.SetName))
            .GroupBy(a => a.SetName)
            .OrderByDescending(g => g.Count())
            .Select(g => $"{g.Key} {g.Count()} 件")
            .ToList();
        if (setGroups.Count > 0) character.Stats.Add(new ShowStat("套装", string.Join(" · ", setGroups)));

        return character;
    }
}
