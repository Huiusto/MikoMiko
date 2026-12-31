namespace MikoMiko.Models;

/// <summary>公开 UID 查询得到的账号展示栏数据（数据来源：Enka.Network）。</summary>
public sealed class ShowcaseProfile
{
    public string GameKey { get; set; } = string.Empty;
    public string Uid { get; set; } = string.Empty;
    public string Nickname { get; set; } = string.Empty;
    public int Level { get; set; }
    public string Signature { get; set; } = string.Empty;
    public string RegionName { get; set; } = string.Empty;
    /// <summary>官方战绩接口要的区服代码（cn_qd01 / prod_gf_cn …），详情类请求必须用它，不能用「世界树」这种显示名。</summary>
    public string ServerCode { get; set; } = string.Empty;
    public int WorldLevel { get; set; }
    public List<ShowStat> Facts { get; set; } = new();
    public List<ShowCharacter> Characters { get; set; } = new();
    public DateTime FetchedUtc { get; set; }
    public string Source { get; set; } = "Enka.Network";

    /// <summary>实时便笺一行文本（官方 dailyNote 接口真实返回时才有值）。</summary>
    public string DailyNote { get; set; } = string.Empty;

    /// <summary>数据口径/缺口说明，附带原因；界面在数据来源条下方展示。</summary>
    public string Note { get; set; } = string.Empty;

    /// <summary>角色明细来自本地缓存时的说明（官方接口被 1034 风控时会用到）。</summary>
    public string CacheNote { get; set; } = string.Empty;

    public bool HasCharacters => Characters.Count > 0;
}

/// <summary>一个展示栏角色：等级、命座/星魂、天赋、武器、圣遗物与可读属性。</summary>
public sealed class ShowCharacter
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int Level { get; set; }
    public int Rarity { get; set; } = 4;
    public string Element { get; set; } = string.Empty;
    public string SubType { get; set; } = string.Empty;
    public int Rank { get; set; }
    public int Favor { get; set; }
    public string IconUrl { get; set; } = string.Empty;
    public string AccentHex { get; set; } = "#4EA4DD";

    /// <summary>角色官方立绘（抽卡立绘大图），角色详情页的视觉主体；取不到时留空由界面用渐变兜底。</summary>
    public string SplashUrl { get; set; } = string.Empty;

    public string WeaponName { get; set; } = string.Empty;
    public string WeaponIconUrl { get; set; } = string.Empty;
    public string WeaponLevelText { get; set; } = string.Empty;
    public string WeaponRankText { get; set; } = string.Empty;
    public List<ShowStat> WeaponStats { get; set; } = new();

    public List<ShowStat> Stats { get; set; } = new();
    public List<ShowStat> Talents { get; set; } = new();
    public List<ShowArtifact> Artifacts { get; set; } = new();

    /// <summary>面板属性两列（原神官方角色详情接口的 selected_properties：基础值 / 加成 / 最终值）。</summary>
    public List<PanelRow> PanelRows { get; set; } = new();

    public string LevelText => Level > 0 ? $"Lv.{Level}" : string.Empty;
    public string RankText => Rank > 0 ? $"命之座 {Rank}" : string.Empty;
    /// <summary>好感度（Enka 的 expLevel），0 时不显示。</summary>
    public string FavorText => Favor > 0 ? $"好感度 {Favor}" : string.Empty;
    /// <summary>稀有度星标（4★/5★）。</summary>
    public string StarText => Rarity > 0 ? new string('★', Math.Clamp(Rarity, 1, 5)) : string.Empty;
    public string SubText => string.Join(" · ", new[] { LevelText, SubType }.Where(s => !string.IsNullOrWhiteSpace(s)));
    public bool HasWeapon => !string.IsNullOrWhiteSpace(WeaponName) || WeaponStats.Count > 0;
    public bool HasArtifacts => Artifacts.Count > 0;
    public bool HasPanel => PanelRows.Count > 0;
}

/// <summary>角色属性一行：标签、基础值、绿色加成、大号最终值（照官方角色详情页的口径）。</summary>
public sealed class PanelRow
{
    public string Label { get; set; } = string.Empty;
    public string Base { get; set; } = string.Empty;
    public string Add { get; set; } = string.Empty;
    public string Final { get; set; } = string.Empty;

    public string AddText => string.IsNullOrWhiteSpace(Add) || Add == "0" || Add == "0.0%" ? string.Empty : "+" + Add;
    public bool HasAdd => AddText.Length > 0;
    public bool HasBase => Base.Length > 0;
}

public sealed class ShowStat
{    public string Label { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;

    /// <summary>圣遗物副词条的强化次数（官方详情接口的 times，0 表示一次都没强化到）。</summary>
    public int Times { get; set; }
    public string TimesText => Times > 0 ? $" ×{Times}" : string.Empty;

    public ShowStat() { }

    public ShowStat(string label, string value)
    {
        Label = label;
        Value = value;
    }
}

public sealed class ShowArtifact
{
    public string Slot { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string SetName { get; set; } = string.Empty;
    public string IconUrl { get; set; } = string.Empty;
    public int Level { get; set; }
    public int Rarity { get; set; } = 5;
    public List<ShowStat> Main { get; set; } = new();
    public List<ShowStat> Sub { get; set; } = new();

    public string LevelText => Level > 0 ? $"+{Level}" : string.Empty;
    public string StarText => Rarity > 0 ? new string('★', Math.Clamp(Rarity, 1, 5)) : string.Empty;
}

/// <summary>角色详情页左侧竖排的一个命座圆点。</summary>
public sealed class ShowConstellationDot
{
    public int Index { get; set; }
    public bool Unlocked { get; set; }
    /// <summary>已解锁用星形，未解锁用锁形（Segoe MDL2 字形）。</summary>
    public string Glyph { get; set; } = string.Empty;

    /// <summary>字形字体：星形用界面字体，锁形用 Segoe MDL2 Assets。</summary>
    public string GlyphFont => Unlocked ? "Segoe UI" : "Segoe MDL2 Assets";

    /// <summary>未解锁时字形的字号（锁形偏小才不至于顶满圆点）。</summary>
    public double GlyphSize => Unlocked ? 16 : 12;
}

/// <summary>角色详情页的天赋瓦片：标签（普攻/战技/爆发…）+ 等级文本（Lv.10 / 10）。</summary>
public sealed class TalentTile
{
    public string Label { get; set; } = string.Empty;
    public string Level { get; set; } = string.Empty;

    /// <summary>只显示纯数字等级时用的短文本（把 "Lv.10" 里的 Lv. 去掉）。</summary>
    public string LevelShort => Level.Replace("Lv.", string.Empty).Replace("lv.", string.Empty).Trim();
}
