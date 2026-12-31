using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using MikoMiko.Models;

namespace MikoMiko.Services;

/// <summary>
/// 米哈游官方百科（WIKI）只读接口：频道树 + 词条列表 + 词条详情。
/// 全部走公开只读链路（无需 Cookie / DS），实测见 dist\work-1200\wiki-api\report.md。
/// 详情渲染成 WikiBlock 列表，由详情页原生控件显示（不是外链、不是弹窗）。
/// </summary>
public static class WikiService
{
    private const string Cdn = "https://act-api-takumi-static.mihoyo.com";
    private const string YyjlRoot = "https://yyjl-web.mihoyo.com/web/wiki/wiki-api";
    private const string WikiUa =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(25) };

    private static readonly Regex ImgTag = new(@"<img[^>]+src=""(?<u>[^""]+)""", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BreakTag = new(@"<\s*(br|/p|/div|/li|/tr|/h[1-6])\s*/?>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AnyTag = new(@"<[^>]+>", RegexOptions.Compiled);

    /// <summary>一款游戏的百科配置。Mode：new（hoyowiki entry_page）/ legacy（blackboard content/info）/ hsr（rpg_new_tmp_content）/ yyjl（自有 wiki-api）/ web（只能内嵌网页）。</summary>
    private sealed record GameWiki(string Sn, string Slug, string Mode, string? WikiApp, string SiteName, string SiteUrl);

    private static GameWiki? ConfigOf(string gameKey) => gameKey switch
    {
        "genshin" => new("ys_obc", "genshin", "new", null, "原神 · 观测 WIKI",
            "https://baike.mihoyo.com/ys/obc/?bbs_presentation_style=no_header"),
        "zzz" or "nap" => new("zzz_wiki", "zzz", "new", "zzz", "绝区零 · 新艾利都 WIKI",
            "https://baike.mihoyo.com/zzz/wiki/?mhy_presentation_style=fullscreen"),
        "nxx" => new("wd_obc", string.Empty, "legacy", null, "未定事件簿 · WIKI",
            "https://baike.mihoyo.com/wd/wiki/?bbs_presentation_style=no_header"),
        "hsr" or "hkrpg" => new("sr_wiki", string.Empty, "hsr", null, "星穹铁道 · WIKI",
            "https://bbs.mihoyo.com/sr/wiki/"),
        "bh3" => new("bh3_wiki", string.Empty, "legacy", null, "崩坏3 · WIKI",
            "https://baike.mihoyo.com/bh3/wiki/"),
        "hys" => new("hyg_wiki", "hyg", "new", "hyg", "星布谷地 · 繁星档案馆",
            "https://baike.mihoyo.com/planet/wiki/"),
        "yyjl" => new("abc_cn", string.Empty, "yyjl", null, "崩坏：因缘精灵 · WIKI",
            "https://yyjl-web.mihoyo.com/web/wiki/?utm_source=bbs"),
        "bh2" => new("", string.Empty, "web", null, "崩坏学园2 · 官方社区",
            "https://www.miyoushe.com/bh2/home/51"),
        _ => null
    };

    public static string SiteNameOf(string gameKey) => ConfigOf(gameKey)?.SiteName ?? "官方百科";

    public static string SiteUrlOf(string gameKey) => ConfigOf(gameKey)?.SiteUrl ?? string.Empty;

    /// <summary>该游戏是否只能用内嵌网页承载百科（崩坏学园2 无官方 JSON 百科）。</summary>
    public static bool NeedsWebView(string gameKey) => ConfigOf(gameKey)?.Mode == "web";

    public static bool Supports(string gameKey) => ConfigOf(gameKey) is not null;

    // ================= 频道 =================

    public static async Task<List<WikiChannel>> GetChannelsAsync(string gameKey)
    {
        var cfg = ConfigOf(gameKey);
        if (cfg is null) return new List<WikiChannel>();
        if (cfg.Mode == "yyjl") return await FillChannelIconsAsync(gameKey, YyjlChannels()).ConfigureAwait(false);
        if (cfg.Mode == "web") return new List<WikiChannel>();

        var url = $"{Cdn}/common/blackboard/{cfg.Sn}/v1/getChannelTree?app_sn={cfg.Sn}";
        var doc = await GetJsonAsync(url, cfg.SiteUrl);
        if (doc is null) return new List<WikiChannel>();

        try
        {
            var root = doc.RootElement;
            if (!root.TryGetProperty("data", out var data)) return new List<WikiChannel>();

            // 优先找「图鉴」这一层，把它的子频道当页签；找不到就退回一级子频道。
            JsonElement catalog = default;
            var found = false;
            foreach (var node in Flatten(data, 0))
            {
                var name = Text(node, "name");
                if (node.TryGetProperty("children", out var kids) && kids.ValueKind == JsonValueKind.Array && kids.GetArrayLength() > 0
                    && (name.Contains("图鉴", StringComparison.Ordinal) || name.Contains("档案", StringComparison.Ordinal)))
                {
                    catalog = kids;
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                if (data.TryGetProperty("children", out var kids) && kids.ValueKind == JsonValueKind.Array) catalog = kids;
                else catalog = data;
            }

            var list = new List<WikiChannel>();
            if (catalog.ValueKind == JsonValueKind.Array)
            {
                foreach (var node in catalog.EnumerateArray())
                {
                    var id = ChannelId(node);
                    var name = Text(node, "name");
                    if (id.Length == 0 || name.Length == 0) continue;
                    list.Add(new WikiChannel(id, name, ChannelIcon(node)));
                    if (list.Count >= 16) break;
                }
            }
            else if (catalog.ValueKind == JsonValueKind.Object)
            {
                var id = ChannelId(catalog);
                var name = Text(catalog, "name");
                if (id.Length > 0 && name.Length > 0) list.Add(new WikiChannel(id, name, ChannelIcon(catalog)));
            }

            return await FillChannelIconsAsync(gameKey, list).ConfigureAwait(false);
        }
        finally
        {
            doc.Dispose();
        }
    }

    /// <summary>
    /// 图鉴类子频道官方没有配 icon（ch_ext 里没有 icon_url），这里用该频道第一个带图的词条图标补齐，
    /// 仍然是官方资源；一个都取不到就保持空串，界面用淡色圆点占位。
    /// </summary>
    private static async Task<List<WikiChannel>> FillChannelIconsAsync(string gameKey, List<WikiChannel> channels)
    {
        var need = channels.Where(c => !c.HasIcon).ToList();
        if (need.Count == 0) return channels;

        var filled = new Dictionary<string, string>();
        var tasks = need.Select(async c =>
        {
            try
            {
                var entries = await EntriesCachedAsync(gameKey, c.Id).ConfigureAwait(false);
                var icon = entries.FirstOrDefault(e => e.HasIcon)?.Icon ?? string.Empty;
                if (icon.Length > 0) lock (filled) filled[c.Id] = icon;
            }
            catch
            {
                // 单个频道取不到不影响其它频道。
            }
        }).ToList();
        await Task.WhenAll(tasks).ConfigureAwait(false);

        if (filled.Count == 0) return channels;
        return channels
            .Select(c => c.HasIcon || !filled.ContainsKey(c.Id) ? c : new WikiChannel(c.Id, c.Name, filled[c.Id]))
            .ToList();
    }

    private static IEnumerable<JsonElement> Flatten(JsonElement node, int depth)
    {
        if (depth > 2) yield break;
        yield return node;
        if (!node.TryGetProperty("children", out var kids) || kids.ValueKind != JsonValueKind.Array) yield break;
        foreach (var kid in kids.EnumerateArray())
        {
            foreach (var child in Flatten(kid, depth + 1)) yield return child;
        }
    }

    private static string ChannelId(JsonElement node)
    {
        var id = Text(node, "channel_id");
        if (id.Length == 0) id = Text(node, "id");
        return id;
    }

    /// <summary>
    /// 频道图标：官方频道树把图标放在 ch_ext（一个 JSON 字符串数组）里，键名 icon_url。
    /// 没配图标（快捷导航、筛选类频道常见）就返回空串，界面用淡色圆点占位。
    /// </summary>
    private static string ChannelIcon(JsonElement node)
    {
        if (!node.TryGetProperty("ch_ext", out var ext)) return string.Empty;

        string payload;
        if (ext.ValueKind == JsonValueKind.String) payload = ext.GetString() ?? string.Empty;
        else if (ext.ValueKind == JsonValueKind.Array) payload = ext.GetRawText();
        else return string.Empty;

        payload = payload.Trim();
        if (payload.Length == 0) return string.Empty;

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return string.Empty;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (!item.TryGetProperty("attribute_key", out var key)) continue;
                if (!string.Equals(key.GetString(), "icon_url", StringComparison.OrdinalIgnoreCase)) continue;
                if (!item.TryGetProperty("value", out var val)) continue;
                var url = val.GetString() ?? string.Empty;
                return url.Trim();
            }
        }
        catch
        {
            // ch_ext 不是合法 JSON 就当没图标，不抛给界面。
        }

        return string.Empty;
    }

    // ================= 条目列表 =================

    public static async Task<List<WikiEntry>> GetEntriesAsync(string gameKey, string channelId)
    {
        var cfg = ConfigOf(gameKey);
        if (cfg is null || cfg.Mode == "web") return new List<WikiEntry>();
        if (cfg.Mode == "yyjl") return await YyjlEntriesAsync(channelId).ConfigureAwait(false);

        var url = $"{Cdn}/common/blackboard/{cfg.Sn}/v1/home/content/list?app_sn={cfg.Sn}&channel_id={channelId}&page=1&page_size=50";
        var doc = await GetJsonAsync(url, cfg.SiteUrl);
        if (doc is null) return new List<WikiEntry>();

        try
        {
            var root = doc.RootElement;
            if (!root.TryGetProperty("data", out var data)) return new List<WikiEntry>();
            if (!data.TryGetProperty("list", out var wrap) || wrap.ValueKind != JsonValueKind.Array || wrap.GetArrayLength() == 0)
                return new List<WikiEntry>();
            var node = wrap[0];
            if (!node.TryGetProperty("list", out var items) || items.ValueKind != JsonValueKind.Array) return new List<WikiEntry>();

            var result = new List<WikiEntry>();
            foreach (var item in items.EnumerateArray())
            {
                var id = Text(item, "content_id");
                var title = Text(item, "title");
                if (id.Length == 0 || title.Length == 0) continue;
                result.Add(new WikiEntry
                {
                    Id = id,
                    Title = title,
                    Icon = Text(item, "icon"),
                    Summary = Text(item, "summary"),
                });
                if (result.Count >= 240) break;
            }

            return result;
        }
        finally
        {
            doc.Dispose();
        }
    }

    // ================= 词条详情 =================

    public static async Task<(string Title, string Hero, string Note, List<WikiBlock> Blocks)> GetEntryAsync(string gameKey, string entryId)
    {
        var cfg = ConfigOf(gameKey);
        if (cfg is null) return (string.Empty, string.Empty, "这款游戏没有可用的官方百科接口。", new List<WikiBlock>());

        var blocks = new List<WikiBlock>();
        var budget = 140;
        var images = new HashSet<string>(StringComparer.Ordinal);
        var title = string.Empty;
        var hero = string.Empty;
        var note = string.Empty;

        if (cfg.Mode == "yyjl")
        {
            var kind = entryId.Split('|')[0];
            var id = entryId.Split('|')[1];
            var doc = await GetJsonAsync($"{YyjlRoot}/{kind}Detail?id={id}&lang=sc", cfg.SiteUrl).ConfigureAwait(false);
            if (doc is null) return (string.Empty, string.Empty, "因缘精灵百科接口没有返回数据。", blocks);
            using (doc)
            {
                if (!doc.RootElement.TryGetProperty("data", out var data)) return (string.Empty, string.Empty, "因缘精灵百科接口没有返回词条。", blocks);
                title = Text(data, "name");
                hero = Text(data, "poster");
                if (hero.Length == 0 && data.TryGetProperty("icon", out _)) hero = Text(data, "icon");
                Walk(data, null, blocks, ref budget, 0, images, hero);
            }

            return (title, hero, note, blocks);
        }

        if (cfg.Mode == "new")
        {
            var url = $"{Cdn}/hoyowiki/{cfg.Slug}/wapi/entry_page?app_sn={cfg.Sn}&entry_page_id={entryId}&lang=zh-cn";
            var doc = await GetJsonAsync(url, cfg.SiteUrl, cfg.WikiApp).ConfigureAwait(false);
            if (doc is null) return (string.Empty, string.Empty, "百科接口没有返回数据（可能被网络拦截）。", blocks);
            using (doc)
            {
                if (!doc.RootElement.TryGetProperty("data", out var data) || !data.TryGetProperty("page", out var page))
                    return (string.Empty, string.Empty, "百科接口没有返回词条正文。", blocks);
                title = Text(page, "name");
                hero = Text(page, "header_img_url");
                // 绝区零：官方词条自带 tachie_m（900×1200）/ tachie_pc（760×760）整身立绘，是公开渠道最大的角色大图。
                var tachieM = PickAssetUrl(data.GetRawText(), "tachie_m");
                if (tachieM.Length > 0) hero = tachieM;
                if (hero.Length == 0) hero = PickAssetUrl(data.GetRawText(), "tachie_pc");
                // 角色词条里带官方整身立绘 avatar_m（原神 686×800），比词条头图更适合当角色页主视觉。
                var avatarM = PickAssetUrl(data.GetRawText(), "avatar_m");
                if (avatarM.Length > 0) hero = avatarM;
                if (hero.Length == 0) hero = PickAssetUrl(data.GetRawText(), "icon_url");
                var desc = Text(page, "desc");
                // 绝区零词条的 desc 是搜索关键词串（「爱丽丝·泰姆菲尔德,爱丽丝技能,爱丽丝驱动盘…」），不是简介，直接丢掉。
                if (desc.Length > 0 && cfg.Slug != "zzz") blocks.Add(new WikiBlock { Kind = "text", Text = desc });
                if (page.TryGetProperty("modules", out var modules) && modules.ValueKind == JsonValueKind.Array)
                {
                    foreach (var module in modules.EnumerateArray())
                    {
                        if (budget <= 0) break;
                        var moduleName = Text(module, "name");
                        if (moduleName.Length > 0 && moduleName != "基础信息") blocks.Add(new WikiBlock { Kind = "title", Text = moduleName });
                        if (!module.TryGetProperty("components", out var comps) || comps.ValueKind != JsonValueKind.Array) continue;
                        foreach (var comp in comps.EnumerateArray())
                        {
                            if (budget <= 0) break;
                            WalkComponent(comp, blocks, images, ref budget, hero);
                        }
                    }
                }
            }

            return (title, hero, note, blocks);
        }

        if (cfg.Mode == "hsr")
        {
            var url = $"{Cdn}/common/blackboard/{cfg.Sn}/v1/content/info?app_sn={cfg.Sn}&content_id={entryId}";
            var doc = await GetJsonAsync(url, cfg.SiteUrl).ConfigureAwait(false);
            if (doc is null) return (string.Empty, string.Empty, "星铁百科接口没有返回数据。", blocks);
            using (doc)
            {
                if (!doc.RootElement.TryGetProperty("data", out var data) || !data.TryGetProperty("content", out var content))
                    return (string.Empty, string.Empty, "星铁百科接口没有返回词条正文。", blocks);
                title = Text(content, "title");
                if (content.TryGetProperty("rpg_new_tmp_content", out var rpg) && rpg.ValueKind == JsonValueKind.Object)
                {
                    if (rpg.TryGetProperty("base", out var bas) && bas.ValueKind == JsonValueKind.Object
                        && bas.TryGetProperty("userInfo", out var info) && info.ValueKind == JsonValueKind.Object)
                    {
                        hero = Text(info, "figurePath");
                    }

                    if (rpg.TryGetProperty("modules", out var modules) && modules.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var module in modules.EnumerateArray())
                        {
                            if (budget <= 0) break;
                            var moduleName = Text(module, "name");
                            if (moduleName.Length > 0) blocks.Add(new WikiBlock { Kind = "title", Text = moduleName });
                            if (!module.TryGetProperty("components", out var comps) || comps.ValueKind != JsonValueKind.Array) continue;
                            foreach (var comp in comps.EnumerateArray())
                            {
                                if (budget <= 0) break;
                                WalkComponent(comp, blocks, images, ref budget, hero);
                            }
                        }
                    }
                }

                if (blocks.Count == 0) AppendHtml(Text(content, "content"), blocks, images, ref budget);
            }

            return (title, hero, note, blocks);
        }

        // legacy：未定 / 崩坏3
        {
            var url = $"{Cdn}/common/blackboard/{cfg.Sn}/v1/content/info?app_sn={cfg.Sn}&content_id={entryId}";
            var doc = await GetJsonAsync(url, cfg.SiteUrl).ConfigureAwait(false);
            if (doc is null) return (string.Empty, string.Empty, "百科接口没有返回数据。", blocks);
            using (doc)
            {
                if (!doc.RootElement.TryGetProperty("data", out var data) || !data.TryGetProperty("content", out var content))
                    return (string.Empty, string.Empty, "百科接口没有返回词条正文。", blocks);
                title = Text(content, "title");
                hero = Text(content, "icon");
                if (content.TryGetProperty("contents", out var contents) && contents.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tab in contents.EnumerateArray())
                    {
                        if (budget <= 0) break;
                        var tabName = Text(tab, "name");
                        if (tabName.Length > 0) blocks.Add(new WikiBlock { Kind = "title", Text = tabName });
                        AppendHtml(Text(tab, "text"), blocks, images, ref budget);
                    }
                }

                if (blocks.Count == 0) AppendHtml(Text(content, "content"), blocks, images, ref budget);
            }

            return (title, hero, note, blocks);
        }
    }

    private static void WalkComponent(JsonElement comp, List<WikiBlock> blocks, HashSet<string> images, ref int budget,
        string hero)
    {
        var raw = Text(comp, "data");
        var layout = Text(comp, "layout");
        JsonElement inner = default;
        var owns = false;
        if (raw.Length > 1 && raw.TrimStart().StartsWith("{", StringComparison.Ordinal))
        {
            try
            {
                using var doc = JsonDocument.Parse(raw);
                inner = doc.RootElement.Clone();
                owns = true;
            }
            catch (JsonException)
            {
                inner = default;
            }
        }

        if (!owns || inner.ValueKind != JsonValueKind.Object)
        {
            // data 不是 JSON：当作富文本
            AppendHtml(raw, blocks, images, ref budget);
            return;
        }

        var realLayout = Text(inner, "layout_");
        if (realLayout.Length == 0) realLayout = layout;

        // 绝区零的组件是固定的 component_id，字段名和别的游戏都不一样，单独走一套解析。
        var napBag = new NapBag { Left = budget };
        if (NapParseComponent(Text(comp, "component_id"), inner, blocks, images, napBag, hero)) { budget = napBag.Left; return; }

        if (realLayout == "banner")
        {
            var name = Text(inner, "name");
            if (name.Length > 0) blocks.Add(new WikiBlock { Kind = "title", Text = name });
            var pic = Text(inner, "avatar_pc");
            if (pic.Length == 0) pic = Text(inner, "poster");
            if (pic.Length == 0) pic = Text(inner, "long_img");
            AddImage(pic, blocks, images, ref budget, hero);
            if (inner.TryGetProperty("attr", out var attr) && attr.ValueKind == JsonValueKind.Array)
            {
                foreach (var pair in attr.EnumerateArray())
                {
                    var key = Text(pair, "key");
                    var value = JoinValues(pair);
                    if (key.Length == 0) continue;
                    blocks.Add(new WikiBlock { Kind = "kv", Text = key, Value = value });
                    budget--;
                    if (budget <= 0) return;
                }
            }

            return;
        }

        if (realLayout is "left" or "right")
        {
            AddImage(Text(inner, "long_img"), blocks, images, ref budget, hero);
            AddImage(Text(inner, "card_img"), blocks, images, ref budget, hero);
            return;
        }

        Walk(inner, realLayout, blocks, ref budget, 0, images, hero);
    }

    /// <summary>
    /// 绝区零词条的组件是固定 component_id（role_base_info / role_talent / double_col_table / multi_table /
    /// map_desc / collapse_panel …），字段名与其它游戏完全不同，通用遍历会把字段漏掉或把预算吃光。
    /// 这里按组件逐个取：取不到就跳过，返回 true 表示这个组件已经处理完。
    /// </summary>
    private sealed class NapBag { public int Left; }

    private static bool NapParseComponent(string compId, JsonElement inner, List<WikiBlock> blocks,
        HashSet<string> images, NapBag bag, string hero)
    {
        switch (compId)
        {
            case "role_base_info":
            {
                var name = Text(inner, "name");
                if (name.Length > 0) blocks.Add(new WikiBlock { Kind = "title", Text = name });
                AddKv("稀有度", NapAttr(Text(inner, "grade")));
                AddKv("属性", NapAttr(Text(inner, "role_attribute")));
                AddKv("职业", NapAttr(Text(inner, "role_profession")));
                AddKv("阵营", Text(inner, "addition_text"));
                AddKv("代号", Text(inner, "bg_rolling_text"));
                if (inner.TryGetProperty("custom_field", out var cf) && cf.ValueKind == JsonValueKind.Array)
                {
                    foreach (var f in cf.EnumerateArray())
                    {
                        AddKv(Text(f, "key"), Text(f, "value"));
                        if (bag.Left <= 0) break;
                    }
                }

                var tachie = Text(inner, "tachie_m");
                if (tachie.Length == 0) tachie = Text(inner, "tachie_pc");
                AddImage(tachie, blocks, images, ref bag.Left, hero);
                return true;
            }
            case "rich_row_base_info":
            case "collapse_panel":
            {
                var title = Text(inner, "title");
                if (title.Length > 0) blocks.Add(new WikiBlock { Kind = "title", Text = title });
                AppendHtml(Text(inner, "rich_text"), blocks, images, ref bag.Left);
                AppendHtml(Text(inner, "content"), blocks, images, ref bag.Left);
                return true;
            }
            case "role_talent":
            {
                if (!inner.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array) return true;
                foreach (var tab in list.EnumerateArray())
                {
                    if (bag.Left <= 0) break;
                    var tabName = Text(tab, "tab_name");
                    var title = Text(tab, "title");
                    if (tabName.Length > 0) blocks.Add(new WikiBlock { Kind = "title", Text = tabName });
                    if (title.Length > 0) AddKv("技能", title);
                    AppendHtmlShort(Text(tab, "desc"));
                    if (!tab.TryGetProperty("children", out var kids) || kids.ValueKind != JsonValueKind.Array) continue;
                    foreach (var kid in kids.EnumerateArray())
                    {
                        if (bag.Left <= 0) break;
                        AddKv("条目", Text(kid, "title"));
                        AppendHtmlShort(Text(kid, "desc"));
                    }
                }

                return true;
            }
            case "double_col_table":
            case "multi_table":
            {
                if (!inner.TryGetProperty("tables", out var tables) || tables.ValueKind != JsonValueKind.Array) return true;
                foreach (var table in tables.EnumerateArray())
                {
                    if (bag.Left <= 0) break;
                    var heads = new List<string>();
                    if (table.TryGetProperty("header", out var header) && header.ValueKind == JsonValueKind.Array)
                        heads.AddRange(header.EnumerateArray().Select(h => HtmlToText(JsonValueText(h))));
                    if (!table.TryGetProperty("row", out var rows) || rows.ValueKind != JsonValueKind.Array) continue;
                    var index = 0;
                    foreach (var row in rows.EnumerateArray())
                    {
                        if (bag.Left <= 0) break;
                        if (row.ValueKind != JsonValueKind.Array) continue;
                        index++;
                        var cells = row.EnumerateArray().Select(c => CellText(JsonValueText(c))).ToArray();
                        var sb = new StringBuilder();
                        for (var i = 0; i < cells.Length; i++)
                        {
                            if (cells[i].Length == 0) continue;
                            var label = i < heads.Count && heads[i].Length > 0 ? heads[i] : string.Empty;
                            if (sb.Length > 0) sb.Append("  ");
                            sb.Append(label.Length > 0 ? label + "：" : string.Empty).Append(cells[i]);
                        }

                        if (sb.Length == 0) continue;
                        blocks.Add(new WikiBlock { Kind = "text", Text = $"第{index}项  {sb}".Trim() });
                        bag.Left--;
                    }
                }

                return true;
            }
            case "map_desc":
            {
                if (!inner.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array) return true;
                foreach (var item in list.EnumerateArray())
                {
                    if (bag.Left <= 0) break;
                    var label = Text(item, "tab_name");
                    var img = Text(item, "image");
                    if (img.Length == 0 || img.Equals(hero, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!images.Add(img)) continue;
                    if (label.Length > 0) blocks.Add(new WikiBlock { Kind = "title", Text = label });
                    blocks.Add(new WikiBlock { Kind = "image", ImageUrl = img });
                    bag.Left -= 2;
                }

                return true;
            }
            case "strategy":
            {
                if (!inner.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array) return true;
                foreach (var item in list.EnumerateArray())
                {
                    if (bag.Left <= 0) break;
                    var label = Text(item, "tab_name");
                    var link = Text(item, "link");
                    if (label.Length == 0 && link.Length == 0) continue;
                    blocks.Add(new WikiBlock { Kind = "text", Text = link.Length > 0 ? $"{label}（官方链接：{link}）" : label });
                    bag.Left--;
                }

                return true;
            }
        }

        return false;

        void AddKv(string key, string value)
        {
            if (bag.Left <= 0) return;
            if (key.Length == 0 || value.Length == 0) return;
            value = Clean(value);
            if (value.Length == 0) return;
            // 官方自定义字段里会把「暂无」写成空或暂无，照样如实展示，不补造。
            blocks.Add(new WikiBlock { Kind = "kv", Text = key, Value = value });
            bag.Left--;
        }

        void AppendHtmlShort(string html)
        {
            if (bag.Left <= 0 || html.Length == 0) return;
            var text = HtmlToText(html);
            if (text.Length == 0) return;
            if (text.Length > 600) text = text.Substring(0, 600) + "…";
            blocks.Add(new WikiBlock { Kind = "text", Text = text });
            bag.Left--;
        }
    }

    /// <summary>绝区零表格单元格：优先读材料 data-* 属性（名称×数量），读不到再退回纯文本。</summary>
    private static string CellText(string raw)
    {
        if (raw.Length == 0) return string.Empty;
        if (raw.Contains("custom-entry-wrapper", StringComparison.Ordinal))
        {
            var names = EntryName.Matches(raw).Cast<Match>().Select(m => m.Groups["n"].Value)
                .Where(v => v.Length > 0).ToList();
            var amounts = EntryAmount.Matches(raw).Cast<Match>().Select(m => m.Groups["n"].Value)
                .Where(v => v.Length > 0).ToList();
            if (names.Count > 0)
            {
                var parts = new List<string>();
                for (var i = 0; i < names.Count; i++)
                {
                    var amount = i < amounts.Count ? amounts[i] : string.Empty;
                    parts.Add(amount.Length > 0 ? $"{names[i]}×{amount}" : names[i]);
                }

                return string.Join("、", parts);
            }
        }

        var text = HtmlToText(raw);
        return text.Length > 400 ? text.Substring(0, 400) + "…" : text;
    }

    private static readonly Regex EntryName = new("data-entry-name=\"(?<n>[^\"]*)\"", RegexOptions.Compiled);
    private static readonly Regex EntryAmount = new("data-entry-amount=\"(?<n>[^\"]*)\"", RegexOptions.Compiled);

    /// <summary>绝区零属性 / 职业 / 稀有度的官方代码转中文；未知代码原样保留，不硬译。</summary>
    private static string NapAttr(string code) => code.Trim().ToLowerInvariant() switch
    {
        "s" => "S",
        "a" => "A",
        "b" => "B",
        "physical" => "物理",
        "fire" => "火",
        "ice" => "冰",
        "electric" => "电",
        "ether" => "以太",
        "wind" => "风",
        "frost" => "烈霜",
        "auricink" => "玄墨",
        "lumiflux" => "流明",
        "honed_edge" => "锐化",
        "attack" => "强攻",
        "strike" => "强攻",
        "stun" => "击破",
        "anomaly" => "异常",
        "abnormal" => "异常",
        "support" => "支援",
        "defense" => "防护",
        "rupture" => "命破",
        "pierce" => "穿透",
        "daze" => "眩晕",
        _ => code
    };

    /// <summary>通用 JSON 遍历：把 tables / list / materials / rich_text / 图片字段转成 WikiBlock，不猜测字段含义。</summary>
    private static void Walk(JsonElement el, string? hint, List<WikiBlock> blocks, ref int budget, int depth, HashSet<string> images,
        string hero)
    {
        if (budget <= 0 || depth > 6 || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return;

        if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                if (budget <= 0) return;
                Walk(item, hint, blocks, ref budget, depth + 1, images, hero);
            }

            return;
        }

        if (el.ValueKind != JsonValueKind.Object) return;

        // 表格：tab_name / header[] / row[][]
        if (el.TryGetProperty("header", out var header) && el.TryGetProperty("row", out var rows)
            && header.ValueKind == JsonValueKind.Array && rows.ValueKind == JsonValueKind.Array)
        {
            var tabName = Text(el, "tab_name");
            if (tabName.Length > 0) blocks.Add(new WikiBlock { Kind = "title", Text = tabName });
            var heads = header.EnumerateArray().Select(h => HtmlToText(JsonValueText(h))).ToArray();
            foreach (var row in rows.EnumerateArray())
            {
                if (budget <= 0) return;
                if (row.ValueKind != JsonValueKind.Array) continue;
                var cells = row.EnumerateArray().Select(c => HtmlToText(JsonValueText(c))).ToArray();
                var sb = new StringBuilder();
                for (var i = 0; i < cells.Length; i++)
                {
                    var label = i < heads.Length && heads[i].Length > 0 ? heads[i] : $"第{i + 1}列";
                    if (cells[i].Length == 0) continue;
                    if (sb.Length > 0) sb.Append("  ");
                    sb.Append(label).Append('：').Append(cells[i]);
                }

                if (sb.Length == 0) continue;
                blocks.Add(new WikiBlock { Kind = "text", Text = sb.ToString() });
                budget--;
            }

            return;
        }

        // 列表页：tab_name + materials[]
        if (el.TryGetProperty("materials", out var mats) && mats.ValueKind == JsonValueKind.Array)
        {
            var tabName = Text(el, "tab_name");
            if (tabName.Length > 0) blocks.Add(new WikiBlock { Kind = "title", Text = tabName });
            var parts = new List<string>();
            foreach (var mat in mats.EnumerateArray())
            {
                var nickname = Text(mat, "nickname");
                if (nickname.Length == 0) continue;
                var amount = Text(mat, "amount");
                parts.Add(amount.Length > 0 ? $"{nickname}×{amount}" : nickname);
            }

            if (parts.Count > 0)
            {
                blocks.Add(new WikiBlock { Kind = "text", Text = string.Join("、", parts) });
                budget--;
            }

            return;
        }

        foreach (var prop in el.EnumerateObject())
        {
            if (budget <= 0) return;
            var name = prop.Name;
            var value = prop.Value;

            if (value.ValueKind == JsonValueKind.String)
            {
                var s = value.GetString() ?? string.Empty;
                if (LooksLikeImageUrl(name, s)) AddImage(s, blocks, images, ref budget, hero);
                else if (IsRichTextKey(name) && s.Contains('<')) AppendHtml(s, blocks, images, ref budget);
                else if (IsPlainTextKey(name) && s.Length > 0 && s.Length <= 400 && !s.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    blocks.Add(new WikiBlock { Kind = "text", Text = $"{(IsLabelledKey(name) ? LabelOf(name) + "：" : string.Empty)}{Clean(s)}" });
                    budget--;
                }

                continue;
            }

            if (value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                if (IsRichTextKey(name))
                {
                    Walk(value, name, blocks, ref budget, depth + 1, images, hero);
                }
                else
                {
                    Walk(value, name, blocks, ref budget, depth + 1, images, hero);
                }
            }
        }
    }

    private static bool LooksLikeImageUrl(string key, string value)
    {
        if (!value.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return false;
        if (value.Contains("msz", StringComparison.OrdinalIgnoreCase)) return false;
        var k = key.ToLowerInvariant();
        if (k.Contains("img") || k.Contains("icon") || k.Contains("avatar") || k.Contains("poster") || k.Contains("figure")
            || k.Contains("image") || k.Contains("pic")) return true;
        return value.Contains(".png", StringComparison.OrdinalIgnoreCase) || value.Contains(".jpg", StringComparison.OrdinalIgnoreCase)
               || value.Contains(".webp", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRichTextKey(string key) => key is "rich_text" or "text" or "content" or "html" or "desc_detail";

    private static bool IsPlainTextKey(string key) => key is "description" or "story" or "summary" or "desc" or "tag" or "trait"
        or "nickname" or "ultSkill" or "title" or "name" or "effect" or "remark";

    private static bool IsLabelledKey(string key) => key is "description" or "story" or "ultSkill" or "effect" or "remark" or "trait";

    private static string LabelOf(string key) => key switch
    {
        "description" => "描述",
        "story" => "背景",
        "ultSkill" => "终极技能",
        "effect" => "效果",
        "remark" => "备注",
        "trait" => "特性",
        _ => key
    };

    private static void AddImage(string url, List<WikiBlock> blocks, HashSet<string> images, ref int budget, string hero)
    {
        if (budget <= 0) return;
        var u = (url ?? string.Empty).Trim();
        if (u.Length == 0 || !u.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return;
        if (u == hero) return;
        if (!images.Add(u)) return;
        if (images.Count > 40) return;
        blocks.Add(new WikiBlock { Kind = "image", ImageUrl = u });
        budget--;
    }

    private static void AppendHtml(string? html, List<WikiBlock> blocks, HashSet<string> images, ref int budget)
    {
        if (budget <= 0 || string.IsNullOrWhiteSpace(html)) return;
        var raw = html!;

        // 图片先抽出来，按出现顺序插入文本块之间
        var matches = ImgTag.Matches(raw);
        var cursor = 0;
        foreach (Match m in matches)
        {
            if (budget <= 0) return;
            AppendHtmlText(raw.Substring(cursor, m.Index - cursor), blocks, ref budget);
            var url = m.Groups["u"].Value;
            if (url.StartsWith("//", StringComparison.Ordinal)) url = "https:" + url;
            if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                if (images.Add(url)) blocks.Add(new WikiBlock { Kind = "image", ImageUrl = url });
                budget--;
            }

            cursor = m.Index + m.Length;
        }

        if (cursor < raw.Length) AppendHtmlText(raw.Substring(cursor), blocks, ref budget);
    }

    private static void AppendHtmlText(string fragment, List<WikiBlock> blocks, ref int budget)
    {
        if (budget <= 0 || fragment.Length == 0) return;
        var text = HtmlToText(fragment);
        if (text.Length == 0) return;

        // 长段落切成多块，避免单块过长
        const int chunk = 900;
        for (var i = 0; i < text.Length && budget > 0; i += chunk)
        {
            var piece = text.Substring(i, Math.Min(chunk, text.Length - i)).Trim();
            if (piece.Length == 0) continue;
            blocks.Add(new WikiBlock { Kind = "text", Text = piece });
            budget--;
        }
    }

    private static string HtmlToText(string? html)
    {
        if (string.IsNullOrEmpty(html)) return string.Empty;
        var s = BreakTag.Replace(html!, "\n");
        s = AnyTag.Replace(s, string.Empty);
        s = System.Net.WebUtility.HtmlDecode(s);
        s = s.Replace("\r", string.Empty);
        var lines = s.Split('\n').Select(l => Regex.Replace(l, "[ \\t\\u00a0]+", " ").Trim()).Where(l => l.Length > 0);
        return string.Join("\n", lines);
    }

    private static string Clean(string s) => Regex.Replace(System.Net.WebUtility.HtmlDecode(s), "\\s+", " ").Trim();

    private static string JoinValues(JsonElement pair)
    {
        if (!pair.TryGetProperty("value", out var v)) return string.Empty;
        if (v.ValueKind == JsonValueKind.Array)
            return string.Join(" / ", v.EnumerateArray().Select(x => HtmlToText(JsonValueText(x))).Where(x => x.Length > 0));
        return HtmlToText(JsonValueText(v));
    }

    private static string JsonValueText(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString() ?? string.Empty,
        JsonValueKind.Number => el.ToString(),
        JsonValueKind.True => "是",
        JsonValueKind.False => "否",
        _ => string.Empty
    };

    private static string Text(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object) return string.Empty;
        if (!el.TryGetProperty(name, out var v)) return string.Empty;
        return JsonValueText(v).Trim();
    }

    private static async Task<JsonDocument?> GetJsonAsync(string url, string? referer, string? wikiApp = null)
    {
        var trace = string.Equals(Environment.GetEnvironmentVariable("MIKOMIKO_TRACE"), "1", StringComparison.Ordinal);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", WikiUa);
            req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
            if (!string.IsNullOrWhiteSpace(referer)) req.Headers.TryAddWithoutValidation("Referer", referer);
            if (!string.IsNullOrWhiteSpace(wikiApp)) req.Headers.TryAddWithoutValidation("x-rpc-wiki_app", wikiApp);
            using var resp = await Client.SendAsync(req).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (trace)
            {
                Trace($"wiki {(int)resp.StatusCode} {sw.ElapsedMilliseconds}ms len={text.Length} {url}");
            }

            if (!resp.IsSuccessStatusCode) return null;
            if (string.IsNullOrWhiteSpace(text) || !text.TrimStart().StartsWith("{", StringComparison.Ordinal)) return null;
            return JsonDocument.Parse(text);
        }
        catch (Exception ex)
        {
            if (trace) Trace($"wiki ERR {sw.ElapsedMilliseconds}ms {ex.GetType().Name}: {ex.Message} {url}");
            return null;
        }
    }

    private static void Trace(string message)
    {
        try
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wiki-trace.txt"),
                $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    // ================= 角色大立绘（从官方百科角色词条取） =================

    private static readonly Dictionary<string, List<WikiChannel>> ChannelCache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, List<WikiEntry>> EntryCache = new(StringComparer.Ordinal);

    private static async Task<List<WikiChannel>> ChannelsCachedAsync(string gameKey)
    {
        lock (ChannelCache)
        {
            if (ChannelCache.TryGetValue(gameKey, out var hit)) return hit;
        }

        var list = await GetChannelsAsync(gameKey).ConfigureAwait(false);
        lock (ChannelCache) ChannelCache[gameKey] = list;
        return list;
    }

    private static async Task<List<WikiEntry>> EntriesCachedAsync(string gameKey, string channelId)
    {
        var key = gameKey + "|" + channelId;
        lock (EntryCache)
        {
            if (EntryCache.TryGetValue(key, out var hit)) return hit;
        }

        var list = await GetEntriesAsync(gameKey, channelId).ConfigureAwait(false);
        lock (EntryCache) EntryCache[key] = list;
        return list;
    }

    /// <summary>用角色名在官方百科的「角色 / 代理人 / 女武神」词条里找同名条目（找不到返回 null）。</summary>
    public static async Task<WikiEntry?> FindCharacterEntryAsync(string gameKey, string name)
    {
        var (_, entry) = await MatchCharacterEntryAsync(gameKey, name).ConfigureAwait(false);
        return entry;
    }

    /// <summary>角色名 → 官方百科角色类频道里的同名词条（频道顺序按「角色 / 代理人 / 女武神 / 心象」优先）。</summary>
    private static async Task<(WikiChannel? Channel, WikiEntry? Entry)> MatchCharacterEntryAsync(string gameKey, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || ConfigOf(gameKey) is null || ConfigOf(gameKey)!.Mode == "web") return (null, null);

        var shortName = name;
        var dot = name.IndexOf('·');
        if (dot > 0) shortName = name[..dot];

        var channels = await ChannelsCachedAsync(gameKey).ConfigureAwait(false);
        if (channels.Count == 0) return (null, null);

        var ordered = channels
            .OrderBy(c => c.Name.Contains("角色", StringComparison.Ordinal) || c.Name.Contains("代理人", StringComparison.Ordinal)
                          || c.Name.Contains("女武神", StringComparison.Ordinal) || c.Name.Contains("主角", StringComparison.Ordinal)
                          || c.Name.Contains("心象", StringComparison.Ordinal) || c.Name.Contains("精灵", StringComparison.Ordinal)
                ? 0
                : 1)
            .Take(5)
            .ToList();

        foreach (var channel in ordered)
        {
            var entries = await EntriesCachedAsync(gameKey, channel.Id).ConfigureAwait(false);
            var hit = entries.FirstOrDefault(e => e.Title == name)
                      ?? entries.FirstOrDefault(e => e.Title == shortName)
                      ?? entries.FirstOrDefault(e => e.Title.StartsWith(shortName, StringComparison.Ordinal) || shortName.StartsWith(e.Title, StringComparison.Ordinal));
            if (hit is not null) return (channel, hit);
        }

        return (null, null);
    }

    /// <summary>
    /// 用角色名去官方百科的「角色 / 代理人 / 女武神」词条里找官方大立绘（词条头图或 banner 图）。
    /// 找不到就返回空串，由界面回落到头像，绝不拿别的角色凑。
    /// </summary>
    public static async Task<string> FindCharacterArtAsync(string gameKey, string name)
    {
        var (_, hit) = await MatchCharacterEntryAsync(gameKey, name).ConfigureAwait(false);
        if (hit is null) return string.Empty;

        var (_, hero, _, blocks) = await GetEntryAsync(gameKey, hit.Id).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(hero)) return hero;
        return blocks.FirstOrDefault(b => b.IsImage)?.ImageUrl ?? string.Empty;
    }

    /// <summary>从词条 JSON（字段值可能被二次转义成字符串）里按字段名取图片 URL。</summary>
    private static string PickAssetUrl(string raw, string key)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        var flat = raw.Replace("\\/", "/").Replace("\\\"", "\"");
        var match = System.Text.RegularExpressions.Regex.Match(flat, "\"" + key + "\"\\s*:\\s*\"(https:[^\"]+)\"");
        return match.Success ? match.Groups[1].Value : string.Empty;
    }

    // ================= 因缘精灵（独立 wiki-api） =================
    private static List<WikiChannel> YyjlChannels() => new()
    {
        new WikiChannel("Trainer|心象", "心象"),
        new WikiChannel("Sprite|精灵", "精灵"),
        new WikiChannel("Item|物品", "物品"),
        new WikiChannel("Trait|特性", "特性"),
        new WikiChannel("PataLaw|元理", "元理"),
        new WikiChannel("PataStarSprite|明星精灵", "明星精灵"),
    };

    private static async Task<List<WikiEntry>> YyjlEntriesAsync(string channelId)    {
        var kind = channelId.Split('|')[0];
        var url = $"{YyjlRoot}/{kind}List?page=1&page_size=100&lang=sc";
        var doc = await GetJsonAsync(url, "https://yyjl-web.mihoyo.com/web/wiki/").ConfigureAwait(false);
        var list = new List<WikiEntry>();
        if (doc is null) return list;
        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("data", out var data) || !data.TryGetProperty("list", out var items)
                || items.ValueKind != JsonValueKind.Array) return list;
            foreach (var item in items.EnumerateArray())
            {
                var id = Text(item, "id");
                var name = Text(item, "name");
                if (id.Length == 0 || name.Length == 0) continue;
                var icon = Text(item, "icon");
                if (icon.Length == 0) icon = Text(item, "head64");
                list.Add(new WikiEntry { Id = $"{kind}|{id}", Title = name, Icon = icon, Summary = Text(item, "tag") });
                if (list.Count >= 200) break;
            }
        }

        return list;
    }
}
