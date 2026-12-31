using System.IO;
using System.Text.Json;
using System.Windows;
using MikoMiko.Services;

namespace MikoMiko.Services;

/// <summary>
/// 抽卡记录条目的真实圆形图标：按游戏 + item_id（优先）或名称查询随包内置的图鉴映射。
/// 查不到时返回空串，由界面保持低调的字母占位——绝不编造图标。
/// </summary>
public static class GachaIconService
{
    private static readonly object Gate = new();
    private static bool _loaded;
    private static readonly Dictionary<string, Dictionary<string, string>> ById = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Dictionary<string, string>> ByName = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>只有名称、没有游戏内物品 id 的条目（如绝区零邦布：官方 wiki 只给名称与图标）。</summary>
    private static readonly Dictionary<string, Dictionary<string, string>> BareName = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>1.2.00：绝区零代理人名称 → 图标（wiki 代理人频道 67 条），只在 id 段位确认是代理人时启用。</summary>
    private static readonly Dictionary<string, string> AgentIconsByName = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>1.2.00：绝区零音擎名称 → 图标（wiki 音擎频道），只在 id 段位确认是音擎时启用。</summary>
    private static readonly Dictionary<string, string> WengineIconsByName = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> GameAlias = new(StringComparer.OrdinalIgnoreCase)
    {
        ["hkrpg"] = "hkrpg",
        ["starrail"] = "hkrpg",
        ["sr"] = "hkrpg",
        ["nap"] = "nap",
        ["zzz"] = "nap",
        ["zenless"] = "nap",
        ["genshin"] = "genshin",
        ["ys"] = "genshin",
        ["bh3"] = "bh3",
        ["nxx"] = "nxx",
        ["bh2"] = "bh2",
        ["hys"] = "hys"
    };

    private static void Ensure()
    {
        lock (Gate)
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                var info = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/Data/gacha-icon-map.json"));
                if (info is null) return;
                using var stream = info.Stream;
                using var doc = JsonDocument.Parse(stream);
                if (!doc.RootElement.TryGetProperty("games", out var games) || games.ValueKind != JsonValueKind.Object) return;

                foreach (var game in games.EnumerateObject())
                {
                    if (!game.Value.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Object) continue;

                    var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var item in items.EnumerateObject())
                    {
                        if (item.Value.ValueKind != JsonValueKind.Object) continue;
                        var url = item.Value.TryGetProperty("iconUrl", out var u) && u.ValueKind == JsonValueKind.String
                            ? u.GetString() ?? string.Empty
                            : string.Empty;
                        if (string.IsNullOrWhiteSpace(url)) continue;

                        ids[item.Name] = url;
                        if (item.Value.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                        {
                            var name = n.GetString();
                            if (!string.IsNullOrWhiteSpace(name)) names[name!.Trim()] = url;
                        }
                    }

                    ById[game.Name] = ids;
                    ByName[game.Name] = names;

                    // 1.1.60：官方 wiki 邦布频道只有名称 + 图标，没有抽卡物品 id，
                    // 这类条目单独放一张表，只有在 id 段位能确认是邦布（53xxx/54xxx）时才启用，避免串游。
                    var bare = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    if (game.Value.TryGetProperty("namedItems", out var namedItems) && namedItems.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var item in namedItems.EnumerateObject())
                        {
                            if (item.Value.ValueKind != JsonValueKind.Object) continue;
                            if (!item.Value.TryGetProperty("iconUrl", out var nu) || nu.ValueKind != JsonValueKind.String) continue;
                            var nurl = nu.GetString();
                            if (string.IsNullOrWhiteSpace(nurl)) continue;
                            bare[item.Name.Trim()] = nurl!;
                        }
                    }

                    BareName[game.Name] = bare;
                }
            }
            catch
            {
                // 映射缺失时全部走占位
            }

            // 1.2.00：绝区零代理人 / 音擎的名称兜底表（只在这个游戏的 id 段位对得上时启用，避免串品类）。
            LoadNameTable("nap", "agentIconsByName", AgentIconsByName);
            LoadNameTable("nap", "wengineIconsByName", WengineIconsByName);
        }
    }

    /// <summary>把 JSON 里的 `{ "名称": { "iconUrl": "..." } }` 读成名称 → 图标表。</summary>
    private static void LoadNameTable(string gameKey, string property, Dictionary<string, string> target)
    {
        try
        {
            var info = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/Data/gacha-icon-map.json"));
            if (info is null) return;
            using var stream = info.Stream;
            using var doc = JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("games", out var games) || games.ValueKind != JsonValueKind.Object) return;
            if (!games.TryGetProperty(gameKey, out var game) || game.ValueKind != JsonValueKind.Object) return;
            if (!game.TryGetProperty(property, out var table) || table.ValueKind != JsonValueKind.Object) return;
            foreach (var entry in table.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.Object) continue;
                if (!entry.Value.TryGetProperty("iconUrl", out var icon) || icon.ValueKind != JsonValueKind.String) continue;
                var url = icon.GetString();
                if (string.IsNullOrWhiteSpace(url)) continue;
                target[entry.Name.Trim()] = url!;
            }
        }
        catch
        {
            // 表缺失时跳过，不影响其它游戏
        }
    }

    private static string Normalize(string game) => GameAlias.TryGetValue(game ?? string.Empty, out var v) ? v : (game ?? string.Empty);

    /// <summary>返回真实图标地址；没有映射时返回空串。</summary>
    public static string IconFor(string game, string? itemId, string? name)
    {
        Ensure();
        var key = Normalize(game);

        // 绝区零代理人：抽卡记录里的 itemId 就是角色 id（1401 爱丽丝 / 1431 叶瞬光 …），
        // 一律用官方 role_square_avatar_{id}.png（角色本人的方形头像）。
        // 绝不能用 group_icon_path（阵营徽记）或 hollow_icon_path（技能条），也不要让 wiki 表里的图顶上来。
        if (key == "nap" && !string.IsNullOrWhiteSpace(itemId) && IsNapAgentId(itemId.Trim()))
        {
            var square = RoleAccountService.NapRoleSquare(itemId.Trim(), null);
            if (square.Length > 0) return square;
        }

        if (ById.TryGetValue(key, out var ids) && !string.IsNullOrWhiteSpace(itemId) && ids.TryGetValue(itemId!.Trim(), out var byId))
        {
            return byId;
        }

        if (ByName.TryGetValue(key, out var names) && !string.IsNullOrWhiteSpace(name) && names.TryGetValue(name!.Trim(), out var byName))
        {
            return byName;
        }

        // 邦布兜底：绝区零邦布 id 固定落在 53xxx/54xxx，只有在 id 段位确认是邦布时才用名称表，
        // 代理人(1xxx)、音擎(12xxx~14xxx) 不会走进来。
        if (key == "nap"
            && !string.IsNullOrWhiteSpace(itemId)
            && IsNapBangbooId(itemId.Trim())
            && BareName.TryGetValue(key, out var bare)
            && !string.IsNullOrWhiteSpace(name)
            && bare.TryGetValue(name!.Trim(), out var byBareName))
        {
            return byBareName;
        }

        // 1.2.00：绝区零新角色 / 新音擎的抽卡 id 在部分账号里还没进 items（wiki 词条 id 与 avatar id 不是一套编号），
        // 这时按 id 段位分别查「代理人名称表」和「音擎名称表」，两边互不串用。
        if (key == "nap" && !string.IsNullOrWhiteSpace(itemId) && !string.IsNullOrWhiteSpace(name))
        {
            var id = itemId!.Trim();
            if (IsNapAgentId(id) && AgentIconsByName.TryGetValue(name!.Trim(), out var agentIcon)) return agentIcon;
            if (IsNapWengineId(id) && WengineIconsByName.TryGetValue(name!.Trim(), out var wengineIcon)) return wengineIcon;
        }

        return string.Empty;
    }

    private static bool IsNapBangbooId(string itemId)
    {
        if (itemId.Length != 5) return false;
        if (!itemId.All(char.IsDigit)) return false;
        return itemId[0] == '5' && (itemId[1] == '3' || itemId[1] == '4');
    }

    /// <summary>绝区零代理人 id：1xxx 四位（例：1401 爱丽丝、1431 仪玄）。</summary>
    private static bool IsNapAgentId(string itemId)
        => itemId.Length == 4 && itemId.All(char.IsDigit) && itemId[0] == '1';

    /// <summary>绝区零音擎 id：12xxx~14xxx 五位。</summary>
    private static bool IsNapWengineId(string itemId)
        => itemId.Length == 5 && itemId.All(char.IsDigit)
           && itemId[0] == '1' && itemId[1] is '2' or '3' or '4';
}
