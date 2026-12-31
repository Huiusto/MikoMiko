using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;

namespace MikoMiko.Services;

/// <summary>
/// 游戏图鉴名称 / 图标映射（随包内置的官方图鉴快照），以及各游戏属性字段的中文名。
/// 快照来自米游社图鉴与 Enka.Network 素材站，缺失时一律返回空串，由界面显示「未知」而不是编造。
/// </summary>
public static class ShowcaseCatalog
{
    public sealed class Entry
    {
        public string Name { get; set; } = string.Empty;
        public string Icon { get; set; } = string.Empty;
        public string IconUrl { get; set; } = string.Empty;
        public int Rarity { get; set; }
        public string Element { get; set; } = string.Empty;
        public string Sub { get; set; } = string.Empty;
    }

    private static readonly object Gate = new();
    private static bool _loaded;

    private static readonly Dictionary<string, Dictionary<string, Entry>> Avatars = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Dictionary<string, Entry>> Weapons = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Dictionary<string, Entry>> Sets = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Dictionary<string, Entry>> Aliases = new(StringComparer.OrdinalIgnoreCase);

    public static void Ensure()
    {
        lock (Gate)
        {
            if (_loaded) return;
            _loaded = true;
            Load("genshin", "genshin-map.json", "avatars", "weapons", "artifactSets");
            Load("hkrpg", "hsr-map.json", "avatars", "lightcones", "relicSets");
            Load("nap", "zzz-map.json", "avatars", "wengines", "driveDiscSets");
            LoadNapExtras();
            LoadGachaFallback();
        }
    }

    private static void Load(string game, string file, string avatarKey, string weaponKey, string setKey)
    {
        try
        {
            var uri = new Uri($"pack://application:,,,/Assets/Data/{file}");
            var info = Application.GetResourceStream(uri);
            if (info is null) return;
            using var stream = info.Stream;
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;

            Avatars[game] = ReadMap(root, avatarKey);
            Weapons[game] = ReadMap(root, weaponKey);
            Sets[game] = ReadMap(root, setKey);

            if (root.TryGetProperty("avatarIdAliases", out var alias) && alias.ValueKind == JsonValueKind.Object)
            {
                Aliases[game] = ReadMap(root, "avatarIdAliases");
            }
        }
        catch
        {
            // 映射缺失不影响主流程：界面会显示「未知」
        }
    }

    private static void LoadGachaFallback()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/Data/gacha-icon-map.json");
            var info = Application.GetResourceStream(uri);
            if (info is null) return;
            using var stream = info.Stream;
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            if (!root.TryGetProperty("games", out var games) || games.ValueKind != JsonValueKind.Object) return;

            Fill("genshin", "genshin");
            Fill("hkrpg", "hkrpg");

            void Fill(string mapGameKey, string game)
            {
                if (!games.TryGetProperty(mapGameKey, out var block) || block.ValueKind != JsonValueKind.Object) return;
                if (!block.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Object) return;

                Avatars.TryGetValue(game, out var avatarMap);
                Weapons.TryGetValue(game, out var weaponMap);
                avatarMap ??= new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
                weaponMap ??= new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

                foreach (var prop in items.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                    var kind = Str(prop.Value, "kind");
                    var entry = new Entry
                    {
                        Name = Str(prop.Value, "name"),
                        IconUrl = Str(prop.Value, "iconUrl"),
                        Rarity = RarityOf(prop.Value),
                        Sub = Str(prop.Value, "itemType")
                    };
                    var target = string.Equals(kind, "character", StringComparison.OrdinalIgnoreCase) ? avatarMap : weaponMap;
                    // 图鉴快照优先，内置抽卡映射只补空缺，不覆盖更完整的字段。
                    if (!target.ContainsKey(prop.Name)) target[prop.Name] = entry;
                }

                Avatars[game] = avatarMap;
                Weapons[game] = weaponMap;
            }
        }
        catch
        {
            // 抽卡映射缺失同样不影响主流程
        }
    }

    private static void LoadNapExtras()
    {
        // 音擎中文名+图标（官方 wiki 桥接），只补空缺，不覆盖 zzz-map 里已有的条目。
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/Data/zzz-wengines.json");
            var info = Application.GetResourceStream(uri);
            if (info is not null)
            {
                using var stream = info.Stream;
                using var doc = JsonDocument.Parse(stream);
                if (doc.RootElement.TryGetProperty("wengines", out var engines) && engines.ValueKind == JsonValueKind.Object)
                {
                    Weapons.TryGetValue("nap", out var weapons);
                    weapons ??= new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
                    foreach (var prop in engines.EnumerateObject())
                    {
                        if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                        var name = Str(prop.Value, "name");
                        var icon = FirstNonEmpty(Str(prop.Value, "icon"), Str(prop.Value, "iconUrl"));
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        if (weapons.TryGetValue(prop.Name, out var exist) && !string.IsNullOrWhiteSpace(exist.Name))
                        {
                            if (string.IsNullOrWhiteSpace(exist.IconUrl)) exist.IconUrl = icon;
                            continue;
                        }
                        weapons[prop.Name] = new Entry { Name = name, IconUrl = icon, Rarity = RarityOf(prop.Value) };
                    }
                    Weapons["nap"] = weapons;
                }
            }
        }
        catch
        {
            // 音擎映射缺失不影响主流程
        }

        // 驱动盘：Equipment.Id → 套装名/套装图标/号位
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/Data/zzz-discs.json");
            var info = Application.GetResourceStream(uri);
            if (info is null) return;
            using var stream = info.Stream;
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;

            var sets = ReadMap(root, "sets");
            if (root.TryGetProperty("equipIds", out var ids) && ids.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in ids.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                    if (!int.TryParse(prop.Name, out var equipId)) continue;
                    var setId = Str(prop.Value, "set");
                    sets.TryGetValue(setId, out var set);
                    NapDiscs[equipId] = new Entry
                    {
                        Name = set?.Name ?? string.Empty,
                        IconUrl = FirstNonEmpty(set?.IconUrl, set?.Icon, Str(prop.Value, "setIcon")),
                        Sub = Str(prop.Value, "slot")
                    };
                }
            }
        }
        catch
        {
            // 驱动盘映射缺失时卡片只显示号位与词条
        }
    }

    private static readonly Dictionary<int, Entry> NapDiscs = new();

    /// <summary>绝区零驱动盘：按 Equipment.Id 取套装中文名、套装图标与号位。</summary>
    public static (string SetName, string IconUrl, int Slot) NapDisc(int equipId)
    {
        Ensure();
        if (!NapDiscs.TryGetValue(equipId, out var entry)) return (string.Empty, string.Empty, 0);
        _ = int.TryParse(entry.Sub, out var slot);
        return (entry.Name, entry.IconUrl, slot);
    }

    private static Dictionary<string, Entry> ReadMap(JsonElement root, string key)
    {
        var result = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        if (!root.TryGetProperty(key, out var node) || node.ValueKind != JsonValueKind.Object) return result;

        foreach (var prop in node.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object) continue;
            var entry = new Entry
            {
                Name = Str(prop.Value, "name"),
                Icon = Str(prop.Value, "icon"),
                IconUrl = Str(prop.Value, "iconUrl"),
                Rarity = RarityOf(prop.Value),
                Element = Str(prop.Value, "element"),
                Sub = FirstNonEmpty(
                    Str(prop.Value, "weaponType"), Str(prop.Value, "path"),
                    Str(prop.Value, "specialty"), Str(prop.Value, "type"))
            };
            result[prop.Name] = entry;
        }

        return result;
    }

    private static string Str(JsonElement node, string name)
        => node.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static string FirstNonEmpty(params string[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;

    private static int RarityOf(JsonElement node)
    {
        if (!node.TryGetProperty("rarity", out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number) return v.GetInt32();
        if (v.ValueKind != JsonValueKind.String) return 0;
        var text = v.GetString() ?? string.Empty;
        return text.Trim().ToUpperInvariant() switch
        {
            "S" => 5,
            "A" => 4,
            "B" => 3,
            _ => int.TryParse(text, out var n) ? n : 0
        };
    }

    private static Entry? Lookup(Dictionary<string, Dictionary<string, Entry>> source, string game, string id)
    {
        Ensure();
        if (source.TryGetValue(game, out var map) && map.TryGetValue(id, out var entry)) return entry;
        return null;
    }

    /// <summary>角色：名称 / 图标 / 稀有度 / 属性 / 定位。</summary>
    public static Entry Avatar(string game, string id)
    {
        Ensure();
        var entry = Lookup(Avatars, game, id);
        if (entry is not null) return NormalizeIcon(game, entry);

        var alias = Lookup(Aliases, game, id);
        if (alias is not null && !string.IsNullOrWhiteSpace(alias.Icon))
        {
            var target = Lookup(Avatars, game, alias.Icon);
            if (target is not null) return NormalizeIcon(game, target);
        }

        // 星铁的圆形头像接口可以直接按 id 拼出真实图标（已实测 200），名称仍然要求映射。
        if (game == "hkrpg")
        {
            return new Entry { IconUrl = $"https://enka.network/ui/hsr/SpriteOutput/AvatarRoundIcon/{id}.png" };
        }

        return new Entry();
    }

    /// <summary>图标地址标准化：原神直接沿用 yatta 图鉴地址（实测比 Enka 素材站在并发拉取时更快更稳）。</summary>
    private static Entry NormalizeIcon(string game, Entry entry) => entry;

    public static Entry Weapon(string game, string id) => NormalizeIcon(game, Lookup(Weapons, game, id) ?? new Entry());

    public static Entry Set(string game, string id) => Lookup(Sets, game, id) ?? new Entry();

    /// <summary>原神：立绘 / 头像图标名可以直接拼 Enka 素材站地址。</summary>
    public static string GenshinIconUrl(string iconName, string? overrides = null)
    {
        if (!string.IsNullOrWhiteSpace(overrides)) return overrides!;
        if (string.IsNullOrWhiteSpace(iconName)) return string.Empty;
        return $"https://enka.network/ui/{iconName}.png";
    }

    /// <summary>
    /// 角色官方立绘大图（详情页视觉主体）。
    /// 原神：抽卡立绘 UI_Gacha_AvatarImg_*.png（官方资源，yatta/enka 同图）；
    /// 星铁：抽卡立绘 AvatarDrawCard/{avatarId}.png。其他游戏当前没有可取到的官方立绘源，返回空串由界面渐变兜底。
    /// </summary>
    public static string Splash(string game, string id, string iconName)
    {
        if (game == "genshin")
        {
            if (string.IsNullOrWhiteSpace(iconName)) return string.Empty;
            var name = iconName.StartsWith("UI_AvatarIcon_", StringComparison.OrdinalIgnoreCase)
                ? "UI_Gacha_AvatarImg_" + iconName["UI_AvatarIcon_".Length..]
                : "UI_Gacha_AvatarImg_" + iconName;
            return $"https://gi.yatta.moe/assets/UI/{name}.png";
        }

        if (game == "hkrpg" && !string.IsNullOrWhiteSpace(id))
        {
            return $"https://enka.network/ui/hsr/SpriteOutput/AvatarDrawCard/{id}.png";
        }

        return string.Empty;
    }

    private static readonly Dictionary<string, string> ElementColors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["火"] = "#E2603C", ["水"] = "#4EA4DD", ["雷"] = "#A97BE0", ["草"] = "#69BE4B",
        ["冰"] = "#59C2D6", ["风"] = "#63C39B", ["岩"] = "#D7A24A", ["物理"] = "#9AA0A6",
        ["量子"] = "#6D63D6", ["虚数"] = "#E5C652", ["电"] = "#7FD1F0", ["以太"] = "#C36BE0"
    };

    public static string ElementColor(string element)
        => ElementColors.TryGetValue(element ?? string.Empty, out var hex) ? hex : "#4EA4DD";

    public static Brush ElementBrush(string element)
        => new SolidColorBrush((Color)System.Windows.Media.ColorConverter.ConvertFromString(ElementColor(element)));

    // ── 原神 ────────────────────────────────────────────────────────────────
    private static readonly (int Id, string Label, bool Percent)[] GenshinFightProps =
    {
        (2000, "生命值上限", false),
        (2001, "攻击力", false),
        (2002, "防御力", false),
        (28, "元素精通", false),
        (20, "暴击率", true),
        (22, "暴击伤害", true),
        (23, "元素充能效率", true),
        (26, "治疗加成", true),
        (30, "物理伤害加成", true),
        (40, "火元素伤害加成", true),
        (41, "雷元素伤害加成", true),
        (42, "水元素伤害加成", true),
        (43, "草元素伤害加成", true),
        (44, "风元素伤害加成", true),
        (45, "岩元素伤害加成", true),
        (46, "冰元素伤害加成", true)
    };

    public static IReadOnlyList<(int Id, string Label, bool Percent)> GenshinProps => GenshinFightProps;

    private static readonly Dictionary<string, (string Label, bool Percent)> GenshinAppendProps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["FIGHT_PROP_HP"] = ("生命值", false),
        ["FIGHT_PROP_HP_PERCENT"] = ("生命值", true),
        ["FIGHT_PROP_ATTACK"] = ("攻击力", false),
        ["FIGHT_PROP_ATTACK_PERCENT"] = ("攻击力", true),
        ["FIGHT_PROP_DEFENSE"] = ("防御力", false),
        ["FIGHT_PROP_DEFENSE_PERCENT"] = ("防御力", true),
        ["FIGHT_PROP_CRITICAL"] = ("暴击率", true),
        ["FIGHT_PROP_CRITICAL_HURT"] = ("暴击伤害", true),
        ["FIGHT_PROP_CHARGE_EFFICIENCY"] = ("元素充能效率", true),
        ["FIGHT_PROP_ELEMENT_MASTER"] = ("元素精通", false),
        ["FIGHT_PROP_ELEMENT_MASTERY"] = ("元素精通", false),
        ["FIGHT_PROP_HEAL_ADD"] = ("治疗加成", true),
        ["FIGHT_PROP_HEALED_ADD"] = ("受治疗加成", true),
        ["FIGHT_PROP_PHYSICAL_ADD_HURT"] = ("物理伤害加成", true),
        ["FIGHT_PROP_FIRE_ADD_HURT"] = ("火元素伤害加成", true),
        ["FIGHT_PROP_ELEC_ADD_HURT"] = ("雷元素伤害加成", true),
        ["FIGHT_PROP_WATER_ADD_HURT"] = ("水元素伤害加成", true),
        ["FIGHT_PROP_GRASS_ADD_HURT"] = ("草元素伤害加成", true),
        ["FIGHT_PROP_WIND_ADD_HURT"] = ("风元素伤害加成", true),
        ["FIGHT_PROP_ROCK_ADD_HURT"] = ("岩元素伤害加成", true),
        ["FIGHT_PROP_ICE_ADD_HURT"] = ("冰元素伤害加成", true),
        ["FIGHT_PROP_BASE_ATTACK"] = ("基础攻击力", false)
    };

    public static (string Label, bool Percent) GenshinAppendProp(string prop)
        => GenshinAppendProps.TryGetValue(prop ?? string.Empty, out var v) ? v : (prop ?? string.Empty, false);

    public static string GenshinSlot(string equipType) => equipType switch
    {
        "EQUIP_BRACER" => "生之花",
        "EQUIP_NECKLACE" => "死之羽",
        "EQUIP_SHOES" => "时之沙",
        "EQUIP_RING" => "空之杯",
        "EQUIP_DRESS" => "理之冠",
        _ => "圣遗物"
    };

    // ── 星铁 ────────────────────────────────────────────────────────────────
    private static readonly Dictionary<string, (string Label, bool Percent)> HsrProps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["HPDelta"] = ("生命值", false),
        ["HPAddedRatio"] = ("生命值", true),
        ["AttackDelta"] = ("攻击力", false),
        ["AttackAddedRatio"] = ("攻击力", true),
        ["DefenceDelta"] = ("防御力", false),
        ["DefenceAddedRatio"] = ("防御力", true),
        ["SpeedDelta"] = ("速度", false),
        ["CriticalChance"] = ("暴击率", true),
        ["CriticalChanceBase"] = ("暴击率", true),
        ["CriticalDamage"] = ("暴击伤害", true),
        ["CriticalDamageBase"] = ("暴击伤害", true),
        ["StatusProbability"] = ("效果命中", true),
        ["StatusProbabilityBase"] = ("效果命中", true),
        ["StatusResistance"] = ("效果抵抗", true),
        ["BreakDamageAddedRatio"] = ("击破特攻", true),
        ["BreakDamageAddedRatioBase"] = ("击破特攻", true),
        ["HealRatioBase"] = ("治疗量加成", true),
        ["SPRatioBase"] = ("能量恢复效率", true),
        ["PhysicalAddedRatio"] = ("物理伤害提高", true),
        ["FireAddedRatio"] = ("火属性伤害提高", true),
        ["IceAddedRatio"] = ("冰属性伤害提高", true),
        ["ThunderAddedRatio"] = ("雷属性伤害提高", true),
        ["WindAddedRatio"] = ("风属性伤害提高", true),
        ["QuantumAddedRatio"] = ("量子属性伤害提高", true),
        ["ImaginaryAddedRatio"] = ("虚数属性伤害提高", true),
        ["BaseHP"] = ("基础生命值", false),
        ["BaseAttack"] = ("基础攻击力", false),
        ["BaseDefence"] = ("基础防御力", false)
    };

    public static (string Label, bool Percent) HsrProp(string type)
        => HsrProps.TryGetValue(type ?? string.Empty, out var v) ? v : (type ?? string.Empty, false);

    public static string HsrRelicSlot(int type) => type switch
    {
        1 => "头部",
        2 => "手部",
        3 => "躯干",
        4 => "脚部",
        5 => "位面球",
        6 => "连结绳",
        _ => "遗器"
    };

    // ── 绝区零 ──────────────────────────────────────────────────────────────
    private static readonly Dictionary<int, (string Label, bool Percent)> ZzzProps = new()
    {
        [11103] = ("生命值", false),
        [11102] = ("生命值", true),
        [12103] = ("攻击力", false),
        [12102] = ("攻击力", true),
        [13103] = ("防御力", false),
        [13102] = ("防御力", true),
        [20103] = ("暴击率", true),
        [21103] = ("暴击伤害", true),
        [21203] = ("暴伤减免", true),
        [23203] = ("穿透值", false),
        [30502] = ("能量自动回复", true),
        [31203] = ("异常精通", false),
        [31303] = ("属性异常积蓄效率", true),
        [31402] = ("异常掌控", true),
        [31403] = ("异常掌控", false),
        [31503] = ("物理伤害加成", true),
        [31603] = ("火属性伤害加成", true),
        [31703] = ("冰属性伤害加成", true),
        [31803] = ("电属性伤害加成", true),
        [31903] = ("以太伤害加成", true),
        [32303] = ("风属性伤害加成", true)
    };

    public static (string Label, bool Percent) ZzzProp(int id)
        => ZzzProps.TryGetValue(id, out var v) ? v : ($"属性 {id}", false);

    public static string ZzzDiscSlot(int slot) => slot switch
    {
        1 => "1 号位",
        2 => "2 号位",
        3 => "3 号位",
        4 => "4 号位",
        5 => "5 号位",
        6 => "6 号位",
        _ => "驱动盘"
    };
}
