using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MikoMiko.Services;

/// <summary>追番/影视里的一张海报卡片。</summary>
public sealed class AnimeItem : INotifyPropertyChanged
{
    public string Title { get; init; } = string.Empty;
    public string Poster { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public string PlayUrl { get; init; } = string.Empty;
    public string Source { get; init; } = string.Empty;
    public string Note { get; init; } = string.Empty;
    public string Kind { get; init; } = "动漫";
    public string Region { get; init; } = "其他";

    /// <summary>MacCMS 采集接口根地址（如 https://lzizy.net/api.php/provide/vod/），非 MacCMS 条目为空。</summary>
    public string ApiBase { get; init; } = string.Empty;

    /// <summary>MacCMS 片库里的 vod_id。</summary>
    public string VodId { get; init; } = string.Empty;

    /// <summary>题材关键词（vod_class，逗号分隔），用于风格筛选。</summary>
    public string Genre { get; init; } = string.Empty;

    /// <summary>评分（0–10，0 表示接口没给）。</summary>
    public double Score { get; init; }

    /// <summary>来自 MacCMS JSON 接口的条目：详情、线路、选集都走接口，不再抓 HTML。</summary>
    public bool IsMaccms => !string.IsNullOrWhiteSpace(ApiBase) && !string.IsNullOrWhiteSpace(VodId);

    public string MetaText => string.IsNullOrWhiteSpace(Note) ? Source : $"{Source} · {Note}";

    private bool _isUnavailable;
    private bool _isChecking;

    /// <summary>查询结果里没有资源 / 实测播不了：卡片上显示红色 ✕。</summary>
    [JsonIgnore]
    public bool IsUnavailable
    {
        get => _isUnavailable;
        set
        {
            if (_isUnavailable == value) return;
            _isUnavailable = value;
            OnPropertyChanged(nameof(IsUnavailable));
            OnPropertyChanged(nameof(AvailabilityText));
        }
    }

    /// <summary>正在后台探测可用性（界面可显示转圈/「检测中」）。</summary>
    [JsonIgnore]
    public bool IsChecking
    {
        get => _isChecking;
        set
        {
            if (_isChecking == value) return;
            _isChecking = value;
            OnPropertyChanged(nameof(IsChecking));
        }
    }

    [JsonIgnore] public string AvailabilityText => IsUnavailable ? "暂无可用资源" : IsChecking ? "检测中…" : string.Empty;

    [JsonIgnore] public string CacheKey => $"{Source}|{Url}";

    /// <summary>播放页线路/来源标记用：给线路对象一个统一的可探测标识。</summary>
    [JsonIgnore] public bool IsRecommended { get; init; }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>海报请求的 Referer：多数追番站图床只允许本站页面外链；MacCMS 图床不带 Referer 更稳。</summary>
    public string PosterReferer
    {
        get
        {
            if (IsMaccms) return string.Empty;
            try
            {
                var uri = new Uri(Url);
                return $"{uri.Scheme}://{uri.Host}/";
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}

/// <summary>
/// 追番/影视的数据聚合：只解析结构稳定、可直接抓到海报的站点，
/// 其余站点保留为可点击的数据源入口，避免把壳页或客户端渲染页解析成空结果。
/// </summary>
public sealed class AnimeCatalogService
{
    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly Regex ModuleAnchor = new(
        @"<a\b(?<attrs>[^>]*\bclass=""[^""]*module-poster-item[^""]*""[^>]*)>(?<body>.*?)</a>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly Regex StuiAnchor = new(
        @"<a\s+(?<tag>[^>]*\bstui-vodlist__thumb\b[^>]*)>(?<body>.*?)</a>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly Regex AnyAnchor = new(
        @"<a\b(?<attrs>[^>]*)>(?<body>.*?)</a>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly Regex TagPattern = new(@"<[^>]+>", RegexOptions.Singleline);
    private static readonly Regex SpacePattern = new(@"\s+");

    public async Task<List<AnimeItem>> LoadHomeAsync(IReadOnlyList<AnimeProvider> providers,
        CancellationToken cancellationToken = default)
    {
        var parseable = providers.Where(p => IsParseable(p) && !string.IsNullOrWhiteSpace(p.Home)).ToList();
        if (parseable.Count == 0) return new List<AnimeItem>();

        var tasks = parseable.Select(provider => FetchProviderHomeAsync(provider, cancellationToken)).ToList();
        var all = Task.WhenAll(tasks);
        await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(9), cancellationToken)).ConfigureAwait(false);
        var lists = tasks.Select(task => task.IsCompletedSuccessfully ? task.Result : new List<AnimeItem>()).ToList();
        return Merge(parseable, lists);
    }

    /// <summary>MacCMS 源首页一次拉最新两页（40 条左右），HTML 源照旧只抓首页。</summary>
    private static async Task<List<AnimeItem>> FetchProviderHomeAsync(AnimeProvider provider,
        CancellationToken cancellationToken)
    {
        if (!IsMaccms(provider)) return await FetchProviderAsync(provider.Home, provider, cancellationToken).ConfigureAwait(false);

        var first = FetchProviderAsync(MaccmsUrl(provider.Home, "ac=videolist&pg=1"), provider, cancellationToken, 40);
        var second = FetchProviderAsync(MaccmsUrl(provider.Home, "ac=videolist&pg=2"), provider, cancellationToken, 40);
        var lists = await Task.WhenAll(first, second).ConfigureAwait(false);
        var items = new List<AnimeItem>(lists[0]);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items) seen.Add(item.Url);
        foreach (var item in lists[1])
        {
            if (seen.Add(item.Url)) items.Add(item);
        }
        return items;
    }

    private static bool IsMaccms(AnimeProvider provider)
        => string.Equals(provider.Parser, "maccms", StringComparison.OrdinalIgnoreCase)
           && !string.IsNullOrWhiteSpace(provider.Home);

    /// <summary>拼 MacCMS 接口地址：Home 是接口根（…/api.php/provide/vod/），query 是 ac=videolist&…。</summary>
    private static string MaccmsUrl(string apiBase, string query)
    {
        apiBase = (apiBase ?? string.Empty).Trim();
        if (apiBase.Contains('?', StringComparison.Ordinal))
            return apiBase.TrimEnd('&') + "&" + query.TrimStart('&');
        return apiBase.TrimEnd('/') + "/?" + query.TrimStart('?', '&');
    }

    private static string MaccmsApiBase(string url)
    {
        var index = url.IndexOf('?', StringComparison.Ordinal);
        return index > 0 ? url[..index] : url;
    }

    /// <summary>从 `{api}?ac=videolist&ids=123` 这样的详情地址里还原接口根与 vod_id（老关注记录、内置片单兜底用）。</summary>
    public static bool TryParseMaccmsUrl(string? url, out string apiBase, out string vodId)
    {
        apiBase = string.Empty;
        vodId = string.Empty;
        if (string.IsNullOrWhiteSpace(url)) return false;
        var match = Regex.Match(url, @"^(?<api>https?://[^?#]+)\?(?<q>[^#]*)$", RegexOptions.IgnoreCase);
        if (!match.Success) return false;
        var query = match.Groups["q"].Value;
        if (!Regex.IsMatch(query, @"(?:^|&)ac=videolist(?:&|$)", RegexOptions.IgnoreCase)) return false;
        var idMatch = Regex.Match(query, @"(?:^|&)ids=(?<id>\d+)", RegexOptions.IgnoreCase);
        if (!idMatch.Success) return false;
        apiBase = match.Groups["api"].Value;
        vodId = idMatch.Groups["id"].Value;
        return true;
    }

    /// <summary>MacCMS 的 type_name 归一成软件内的内容类型。</summary>
    public static string NormalizeMaccmsKind(string typeName)
    {
        typeName ??= string.Empty;
        if (Regex.IsMatch(typeName, "纪录|记录")) return "纪录片";
        if (Regex.IsMatch(typeName, "综艺")) return "综艺";
        if (Regex.IsMatch(typeName, "短剧|爽剧")) return "短剧";
        if (Regex.IsMatch(typeName, "动漫|动画|漫剧|番")) return "动漫";
        if (Regex.IsMatch(typeName, "剧")) return "电视剧";
        if (Regex.IsMatch(typeName, "片|电影")) return "电影";
        return "影视";
    }

    /// <summary>MacCMS 的 vod_area 归一成软件内的地区（类型里带地区的做兜底）。</summary>
    public static string NormalizeMaccmsRegion(string area, string typeName)
    {
        area ??= string.Empty;
        typeName ??= string.Empty;
        if (Regex.IsMatch(area, "大陆|内地|中国|国产")) return "国产";
        if (Regex.IsMatch(area, "香港|台湾|澳门|港|台")) return "港台";
        if (Regex.IsMatch(area, "日本")) return "日本";
        if (Regex.IsMatch(area, "韩国")) return "日韩";
        if (Regex.IsMatch(area, "美国|欧美|英国|法国|德国|加拿大|澳大利亚|西班牙|意大利|俄罗斯|爱尔兰|新西兰|巴西|墨西哥")) return "欧美";
        if (Regex.IsMatch(area, "泰国|印度|新加坡|越南|菲律宾|马来西亚")) return "其他";
        if (Regex.IsMatch(typeName, "国产|大陆|内地|中国")) return "国产";
        if (Regex.IsMatch(typeName, "日剧|日本剧|日本动漫")) return "日本";
        if (Regex.IsMatch(typeName, "韩国|韩剧|日韩")) return "日韩";
        if (Regex.IsMatch(typeName, "欧美|美国")) return "欧美";
        if (Regex.IsMatch(typeName, "香港|台湾|港台|港澳")) return "港台";
        if (Regex.IsMatch(typeName, "海外")) return "海外";
        if (Regex.IsMatch(typeName, "动漫|动画")) return "国产";
        return "其他";
    }

    public async Task<List<AnimeItem>> SearchAsync(IReadOnlyList<AnimeProvider> providers, string keyword,
        CancellationToken cancellationToken = default)
    {
        keyword = keyword.Trim();
        if (keyword.Length == 0) return new List<AnimeItem>();

        var searchable = providers
            .Where(p => IsParseable(p) && !string.IsNullOrWhiteSpace(p.Search))
            .ToList();
        var encoded = Uri.EscapeDataString(keyword);
        var tasks = searchable.Select(provider =>
            FetchProviderAsync(provider.Search.Replace("{q}", encoded), provider, cancellationToken)).ToList();
        var includeBilibili = providers.Any(p => string.Equals(p.Name, "哔哩哔哩", StringComparison.Ordinal));
        var bilibiliTask = includeBilibili ? SearchBilibiliAsync(keyword, cancellationToken) : Task.FromResult(new List<AnimeItem>());
        var all = Task.WhenAll(tasks.Append(bilibiliTask));
        await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(12), cancellationToken)).ConfigureAwait(false);
        var lists = tasks.Select(task => task.IsCompletedSuccessfully ? task.Result : new List<AnimeItem>()).ToList();
        var results = Merge(searchable, lists);
        if (includeBilibili && bilibiliTask.IsCompletedSuccessfully)
            results.AddRange(bilibiliTask.Result);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return results.Where(item => seen.Add(item.Source + "|" + item.Url)).Take(120).ToList();
    }

    /// <summary>按 manifest 中的分类片库逐站拉取；无解析器的入口站点会被跳过。</summary>
    public async Task<List<AnimeItem>> LoadCategoryAsync(AnimeCatalogCategory category,
        CancellationToken cancellationToken = default)
    {
        var sources = category.Sources
            .Where(source => !string.IsNullOrWhiteSpace(source.Url) && !string.Equals(source.Parser, "none", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (sources.Count == 0) return new List<AnimeItem>();

        var tasks = sources.Select(source => FetchCatalogSourceAsync(source, cancellationToken)).ToList();
        var all = Task.WhenAll(tasks);
        await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(14), cancellationToken)).ConfigureAwait(false);
        var lists = tasks.Select(task => task.IsCompletedSuccessfully ? task.Result : new List<AnimeItem>()).ToList();

        // 多站点结果轮流交错，避免前几个站把后面的全挤掉。
        var results = new List<AnimeItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var max = lists.Count == 0 ? 0 : lists.Max(list => list.Count);
        for (var index = 0; index < max && results.Count < CategoryLimit; index++)
        {
            foreach (var list in lists)
            {
                if (index >= list.Count) continue;
                var item = list[index];
                if (string.IsNullOrWhiteSpace(item.Title) || string.IsNullOrWhiteSpace(item.Poster)) continue;
                if (!seen.Add(item.Source + "|" + item.Url)) continue;
                results.Add(item);
                if (results.Count >= CategoryLimit) break;
            }
        }
        return results;
    }

    /// <summary>分类片库一次最多展示多少条。</summary>
    private const int CategoryLimit = 200;

    private static async Task<List<AnimeItem>> FetchCatalogSourceAsync(AnimeCatalogSource source,
        CancellationToken cancellationToken)
    {
        if (string.Equals(source.Parser, "bilibili", StringComparison.OrdinalIgnoreCase))
            return await FetchBilibiliCategoryAsync(source, cancellationToken).ConfigureAwait(false);

        Uri uri;
        try { uri = new Uri(source.Url, UriKind.Absolute); }
        catch { return new List<AnimeItem>(); }

        var provider = new AnimeProvider
        {
            Name = source.Name,
            Home = string.IsNullOrWhiteSpace(source.Home) ? uri.GetLeftPart(UriPartial.Authority) : source.Home,
            Kind = source.Kind,
            Region = source.Region,
            Parser = source.Parser,
        };
        return await FetchProviderAsync(source.Url, provider, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<AnimeItem>> FetchBilibiliCategoryAsync(AnimeCatalogSource source,
        CancellationToken cancellationToken)
    {
        var seasonType = source.Url.Contains("/guochuang", StringComparison.OrdinalIgnoreCase) ? 4 :
            source.Url.Contains("/anime", StringComparison.OrdinalIgnoreCase) ? 1 :
            source.Url.Contains("/tv", StringComparison.OrdinalIgnoreCase) ? 5 : 2;
        var api = "https://api.bilibili.com/pgc/season/index/result?st=1&order=3&page=1&pagesize=40&type=1"
                  + "&season_type=" + seasonType;
        var provider = new AnimeProvider
        {
            Name = "哔哩哔哩",
            Home = "https://www.bilibili.com/",
            Kind = source.Kind,
            Region = source.Region,
            Parser = "bilibili",
        };
        var items = new List<AnimeItem>();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, api);
            request.Headers.Referrer = new Uri("https://www.bilibili.com/");
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return items;
            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var list = doc.RootElement.GetProperty("data").GetProperty("list");
            foreach (var node in list.EnumerateArray())
            {
                var title = JsonString(node, "title");
                var cover = NormalizeBilibiliUrl(JsonString(node, "cover"));
                var link = NormalizeBilibiliUrl(JsonString(node, "link"));
                if (title.Length == 0 || cover.Length == 0 || link.Length == 0) continue;
                var note = JsonString(node, "index_show");
                items.Add(new AnimeItem
                {
                    Title = Text(title),
                    Poster = cover,
                    Url = link,
                    PlayUrl = link,
                    Source = provider.Name,
                    Note = note,
                    Kind = provider.Kind,
                    Region = provider.Region,
                });
            }
        }
        catch { }
        return items;
    }

    private static async Task<List<AnimeItem>> SearchBilibiliAsync(string keyword, CancellationToken cancellationToken)
    {
        var encoded = Uri.EscapeDataString(keyword);
        var urls = new[]
        {
            "https://api.bilibili.com/x/web-interface/search/type?search_type=media_bangumi&keyword=" + encoded,
            "https://api.bilibili.com/x/web-interface/search/type?search_type=media_ft&keyword=" + encoded,
        };
        var items = new List<AnimeItem>();
        foreach (var url in urls)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Referrer = new Uri("https://www.bilibili.com/");
                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) continue;
                var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("data", out var data) ||
                    !data.TryGetProperty("result", out var list) ||
                    list.ValueKind != JsonValueKind.Array) continue;
                foreach (var node in list.EnumerateArray())
                {
                    var title = Text(JsonString(node, "title"));
                    var cover = NormalizeBilibiliUrl(JsonString(node, "cover"));
                    var link = NormalizeBilibiliUrl(JsonString(node, "url"));
                    if (title.Length == 0 || cover.Length == 0 || link.Length == 0) continue;
                    items.Add(new AnimeItem
                    {
                        Title = title,
                        Poster = cover,
                        Url = link,
                        PlayUrl = link,
                        Source = "哔哩哔哩",
                        Note = JsonString(node, "index_show"),
                        Kind = "动漫",
                        Region = "其他",
                    });
                }
            }
            catch { }
        }
        return items;
    }

    private static string JsonString(JsonElement node, string name)
    {
        if (!node.TryGetProperty(name, out var value)) return string.Empty;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.ToString(),
            _ => string.Empty,
        };
    }

    private static string NormalizeBilibiliUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;
        if (url.StartsWith("//", StringComparison.Ordinal)) return "https:" + url;
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return "https://" + url[7..];
        return url;
    }

    private static List<AnimeItem> Merge(IReadOnlyList<AnimeProvider> providers, IReadOnlyList<List<AnimeItem>> lists)
    {
        var items = new List<AnimeItem>();
        var urls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < providers.Count; index++)
        {
            var provider = providers[index];
            var list = index < lists.Count ? lists[index] : new List<AnimeItem>();
            foreach (var item in list)
            {
                if (string.IsNullOrWhiteSpace(item.Title) || string.IsNullOrWhiteSpace(item.Poster)) continue;
                var key = provider.Name + "|" + item.Url;
                if (!urls.Add(key)) continue;
                items.Add(item);
            }
        }
        return items;
    }

    private static async Task<List<AnimeItem>> FetchProviderAsync(string url, AnimeProvider provider,
        CancellationToken cancellationToken, int take = 48)
    {
        var maccms = string.Equals(provider.Parser, "maccms", StringComparison.OrdinalIgnoreCase);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Accept.ParseAdd(maccms ? "application/json, text/plain, */*" : "text/html,application/xhtml+xml");
                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) continue;
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var items = maccms
                    ? ParseMaccms(body, provider, MaccmsApiBase(url))
                    : url.Contains("/om-search/api", StringComparison.OrdinalIgnoreCase)
                        ? ParseJsonSearch(body, provider)
                        : provider.Parser switch
                        {
                            "stui" => ParseStui(body, provider),
                            "manmankan" => ParseManmankan(body, provider),
                            "mhys" => ParseMhys(body, provider),
                            "silidm" => ParseSilidm(body, provider),
                            "custom-json" => ParseCustomJson(body, provider),
                            "generic" => ParseGeneric(body, provider),
                            _ => ParseModulePoster(body, provider),
                        };
                if (items.Count > 0 || attempt == 1) return items.Take(take).ToList();
            }
            catch
            {
                if (attempt == 1) return new List<AnimeItem>();
            }

            await Task.Delay(350, cancellationToken).ConfigureAwait(false);
        }

        return new List<AnimeItem>();
    }

    private static bool IsParseable(AnimeProvider provider)
        => provider.Parser is "maccms" or "module-poster" or "stui" or "manmankan" or "generic" or "mhys" or "silidm" or "custom-json";

    /// <summary>
    /// MacCMS V10 JSON 接口（LibreTV 同款数据源）：list[] 给海报/类型/地区/备注，
    /// 点开后再用 ids 拉 vod_play_from / vod_play_url 拿多线路与选集直链。
    /// </summary>
    private static List<AnimeItem> ParseMaccms(string json, AnimeProvider provider, string apiBase)
    {
        var items = new List<AnimeItem>();
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
                return items;

            foreach (var node in list.EnumerateArray())
            {
                var id = JsonString(node, "vod_id");
                var title = Text(JsonString(node, "vod_name"));
                var poster = JsonString(node, "vod_pic").Trim();
                if (id.Length == 0 || title.Length == 0 || poster.Length == 0) continue;
                if (poster.StartsWith("//", StringComparison.Ordinal)) poster = "https:" + poster;
                if (!poster.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;

                var typeName = JsonString(node, "type_name");
                var area = JsonString(node, "vod_area");
                var detail = $"{apiBase}?ac=videolist&ids={Uri.EscapeDataString(id)}";
                // 列表接口自带 vod_play_url 时，可以直接判断有没有 m3u8 / mp4 直链；没有直链的条目马上标红 ✕。
                var listPlayUrl = JsonString(node, "vod_play_url");
                var listHasPlay = listPlayUrl.Length == 0
                    || Regex.IsMatch(listPlayUrl, @"\.(?:m3u8|mp4)(?:\?|#|\$|&|$)", RegexOptions.IgnoreCase);
                items.Add(new AnimeItem
                {
                    IsUnavailable = !listHasPlay,
                    Title = title,
                    Poster = poster,
                    Url = detail,
                    PlayUrl = detail,
                    Source = provider.Name,
                    Note = JsonString(node, "vod_remarks").Trim(),
                    Kind = NormalizeMaccmsKind(typeName),
                    Region = NormalizeMaccmsRegion(area, typeName),
                    ApiBase = apiBase,
                    VodId = id,
                    Genre = JsonString(node, "vod_class").Trim(),
                    Score = double.TryParse(JsonString(node, "vod_score"), NumberStyles.Float, CultureInfo.InvariantCulture, out var score)
                        ? score
                        : 0,
                });
            }
        }
        catch
        {
            // 返回体不是 JSON（被劫持 / 维护页）时按空结果处理。
        }
        return items;
    }

    private static List<AnimeItem> ParseModulePoster(string html, AnimeProvider provider)
    {
        var items = new List<AnimeItem>();
        foreach (Match match in ModuleAnchor.Matches(html))
        {
            var attrs = match.Groups["attrs"].Value;
            var body = match.Groups["body"].Value;
            var href = Attribute(attrs, "href");
            var title = Text(Regex.Match(body, @"<div class=""module-poster-item-title"">(?<v>.*?)</div>",
                RegexOptions.Singleline).Groups["v"].Value);
            if (title.Length == 0)
                title = Attribute(attrs, "title");
            if (title.Length == 0)
                title = Text(Attribute(body, "alt"));

            var poster = Attribute(body, "data-original");
            if (poster.Length == 0) poster = Attribute(body, "data-src");
            if (poster.Length == 0) poster = Attribute(body, "src");

            var noteMatch = Regex.Match(body, @"<div class=""module-(?:item|poster-item)-note"">(?<v>.*?)</div>",
                RegexOptions.Singleline);
            var note = Text(noteMatch.Groups["v"].Value);

            Add(items, provider, href, poster, title, note);
        }
        return items;
    }

    /// <summary>漫漫看：详情页是剧情页，真正的在线观看入口在 *_p.shtml。</summary>
    private static List<AnimeItem> ParseManmankan(string html, AnimeProvider provider)
    {
        var items = new List<AnimeItem>();
        foreach (Match match in AnyAnchor.Matches(html))
        {
            var attrs = match.Groups["attrs"].Value;
            var body = match.Groups["body"].Value;
            if (!body.Contains("<img", StringComparison.OrdinalIgnoreCase)) continue;
            var href = Attribute(attrs, "href");
            var title = Attribute(attrs, "title");
            if (title.Length == 0) title = Text(Attribute(body, "alt"));
            var poster = Attribute(body, "data-original");
            if (poster.Length == 0) poster = Attribute(body, "data-src");
            if (poster.Length == 0) poster = Attribute(body, "src");
            if (poster.Contains("loadimg.gif", StringComparison.OrdinalIgnoreCase) &&
                !body.Contains("data-original", StringComparison.OrdinalIgnoreCase)) continue;

            var play = Regex.Replace(href, @"\.shtml$", "_p.shtml", RegexOptions.IgnoreCase);
            Add(items, provider, href, poster, title, "在线观看", play);
            if (items.Count >= 48) break;
        }
        return items;
    }

    /// <summary>麻花影视：海报是懒加载 div 的 data-original，标题在 c1_wz 里。</summary>
    private static List<AnimeItem> ParseMhys(string html, AnimeProvider provider)
    {
        var items = new List<AnimeItem>();
        foreach (Match match in AnyAnchor.Matches(html))
        {
            var attrs = match.Groups["attrs"].Value;
            var body = match.Groups["body"].Value;
            if (!body.Contains("data-original", StringComparison.OrdinalIgnoreCase)) continue;
            if (!body.Contains("img_wrapper", StringComparison.OrdinalIgnoreCase)) continue;

            var href = Attribute(attrs, "href");
            var title = Text(Regex.Match(body, @"<div class=""c1_wz"">(?<v>.*?)</div>",
                RegexOptions.Singleline).Groups["v"].Value);
            if (title.Length == 0) title = Attribute(attrs, "title");
            var poster = Attribute(body, "data-original");
            if (poster.Length == 0) poster = Attribute(body, "data-src");
            Add(items, provider, href, poster, title, "热播");
            if (items.Count >= 48) break;
        }
        return items;
    }

    /// <summary>电影先生（silidm）新苹果 CMS 模板：结果项 div.module-search-item，详情链接 h3 a[href="/video/.."]，封面 img[data-src]，播放链接 a[href^="/play/"]。</summary>
    private static List<AnimeItem> ParseSilidm(string html, AnimeProvider provider)
    {
        var items = new List<AnimeItem>();
        var blockPattern = new Regex(@"<div\b[^>]*class=""[^""]*module-search-item[^""]*""[^>]*>(?<body>.*?)</div>\s*(?=<div\b[^>]*class=""[^""]*module-search-item|$)",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        foreach (Match block in blockPattern.Matches(html))
        {
            var body = block.Groups["body"].Value;
            var detailMatch = Regex.Match(body, @"<a\b(?<attrs>[^>]*href=""(?<href>/video/[^""]+)""[^>]*)>", RegexOptions.IgnoreCase);
            if (!detailMatch.Success) continue;
            var href = detailMatch.Groups["href"].Value;
            var detailAttrs = detailMatch.Groups["attrs"].Value;
            var title = Attribute(detailAttrs, "title");
            if (title.Length == 0) title = Text(Regex.Match(body, @"<h3[^>]*>(?<v>.*?)</h3>", RegexOptions.Singleline).Groups["v"].Value);
            if (title.Length == 0) continue;

            var poster = Attribute(body, "data-src");
            if (poster.Length == 0) poster = Attribute(body, "data-original");
            if (poster.Length == 0) poster = Attribute(body, "src");

            var playMatch = Regex.Match(body, @"<a\b[^>]*href=""(?<href>/play/[^""]+)""", RegexOptions.IgnoreCase);
            var play = playMatch.Success ? playMatch.Groups["href"].Value : string.Empty;

            var noteMatch = Regex.Match(body, @"<(?:a|div)[^>]*(?:video-serial|module-item-note)[^>]*>(?<v>.*?)</(?:a|div)>", RegexOptions.Singleline);
            var note = Text(noteMatch.Groups["v"].Value);
            Add(items, provider, href, poster, title, note, play);
            if (items.Count >= 48) break;
        }
        return items;
    }

    /// <summary>结构不固定的站点：从带图片的详情链接里做保守提取。</summary>
    private static List<AnimeItem> ParseGeneric(string html, AnimeProvider provider)
    {
        var items = new List<AnimeItem>();
        foreach (Match match in AnyAnchor.Matches(html))
        {
            var attrs = match.Groups["attrs"].Value;
            var body = match.Groups["body"].Value;
            if (!body.Contains("<img", StringComparison.OrdinalIgnoreCase)) continue;
            var href = Attribute(attrs, "href");
            if (href.Length == 0 || href.StartsWith('#') || href.StartsWith("javascript", StringComparison.OrdinalIgnoreCase))
                continue;
            var title = Attribute(attrs, "title");
            if (title.Length == 0) title = Text(Attribute(body, "alt"));
            if (title.Length < 2 || title.Length > 60) continue;
            var poster = Attribute(body, "data-original");
            if (poster.Length == 0) poster = Attribute(body, "data-src");
            if (poster.Length == 0) poster = Attribute(body, "src");
            if (poster.Contains("load", StringComparison.OrdinalIgnoreCase) ||
                poster.Contains("logo", StringComparison.OrdinalIgnoreCase)) continue;
            Add(items, provider, href, poster, title, string.Empty);
            if (items.Count >= 48) break;
        }
        return items;
    }

    /// <summary>樱花TV 的搜索接口返回 JSON，列表页本身只有 JS 模板。</summary>
    private static List<AnimeItem> ParseJsonSearch(string json, AnimeProvider provider)
    {
        var items = new List<AnimeItem>();
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("hits", out var hits) ||
                hits.ValueKind != JsonValueKind.Array) return items;

            foreach (var hit in hits.EnumerateArray())
            {
                var id = hit.TryGetProperty("id", out var idNode) ? idNode.ToString() : string.Empty;
                var cat = hit.TryGetProperty("cat", out var catNode) ? catNode.ToString() : "1";
                var title = hit.TryGetProperty("title", out var titleNode) ? titleNode.GetString() ?? string.Empty : string.Empty;
                var poster = hit.TryGetProperty("pic", out var picNode) ? picNode.GetString() ?? string.Empty : string.Empty;
                var note = hit.TryGetProperty("note", out var noteNode) ? noteNode.GetString() ?? string.Empty : string.Empty;
                if (id.Length == 0) continue;
                Add(items, provider, $"/v/{id}/{cat}", poster, title, note);
            }
        }
        catch
        {
            // 返回体不是预期 JSON 时按空结果处理。
        }
        return items;
    }

    /// <summary>自定义 JSON 接口：兼容 list / hits / data / result 数组，字段名做宽松匹配（title/name、pic/cover/poster、url/link/href）。</summary>
    private static List<AnimeItem> ParseCustomJson(string json, AnimeProvider provider)
    {
        var items = new List<AnimeItem>();
        try
        {
            using var document = JsonDocument.Parse(json);
            JsonElement array;
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array) array = root;
            else if (!root.TryGetProperty("list", out array) &&
                     !root.TryGetProperty("hits", out array) &&
                     !root.TryGetProperty("data", out array) &&
                     !root.TryGetProperty("result", out array))
                return items;
            if (array.ValueKind != JsonValueKind.Array) return items;

            foreach (var node in array.EnumerateArray())
            {
                var title = FirstString(node, "title", "name", "vod_name");
                var poster = FirstString(node, "pic", "cover", "poster", "vod_pic", "img");
                var href = FirstString(node, "url", "link", "href", "vod_url");
                var note = FirstString(node, "note", "remarks", "vod_remarks", "desc");
                var id = FirstString(node, "id", "vod_id");
                if (string.IsNullOrWhiteSpace(href))
                {
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    href = $"{provider.Home}?ac=videolist&ids={Uri.EscapeDataString(id)}";
                }
                Add(items, provider, href, poster, title, note);
            }
        }
        catch
        {
            // 返回体不是预期 JSON 时按空结果处理。
        }
        return items;
    }

    private static string FirstString(JsonElement node, params string[] names)
    {
        foreach (var name in names)
        {
            if (!node.TryGetProperty(name, out var value)) continue;
            var text = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? string.Empty,
                JsonValueKind.Number => value.ToString(),
                _ => string.Empty,
            };
            if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
        }
        return string.Empty;
    }

    private static List<AnimeItem> ParseStui(string html, AnimeProvider provider)    {
        var items = new List<AnimeItem>();
        foreach (Match match in StuiAnchor.Matches(html))
        {
            var tag = match.Groups["tag"].Value;
            var body = match.Groups["body"].Value;
            var href = Attribute(tag, "href");
            var title = Text(Attribute(tag, "title"));
            var poster = Attribute(tag, "data-original");
            if (poster.Length == 0) poster = Attribute(body, "data-original");
            if (poster.Length == 0) poster = Attribute(body, "src");

            var note = Text(Regex.Match(body, @"<span class=""pic-text[^""]*"">(?<v>.*?)</span>",
                RegexOptions.Singleline).Groups["v"].Value);
            Add(items, provider, href, poster, title, note);
        }
        return items;
    }

    private static void Add(List<AnimeItem> items, AnimeProvider provider, string href, string poster,
        string title, string note, string playUrl = "")
    {
        if (string.IsNullOrWhiteSpace(href) || string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(poster))
            return;

        string absoluteUrl;
        string absolutePoster;
        string absolutePlay;
        try
        {
            var baseUri = new Uri(provider.Home, UriKind.Absolute);
            absoluteUrl = new Uri(baseUri, href).ToString();
            absolutePoster = new Uri(baseUri, poster).ToString();
            absolutePlay = string.IsNullOrWhiteSpace(playUrl) ? absoluteUrl : new Uri(baseUri, playUrl).ToString();
        }
        catch
        {
            return;
        }

        if (!absoluteUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return;
        if (absolutePoster.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return;
        // 追番站的封面常混用 http 图床，升级到 https 可避开明文混合内容拦截。
        if (absolutePoster.StartsWith("http://lain.bgm.tv/", StringComparison.OrdinalIgnoreCase))
            absolutePoster = "https://" + absolutePoster[7..];
        items.Add(new AnimeItem
        {
            Title = title,
            Poster = absolutePoster,
            Url = absoluteUrl,
            PlayUrl = absolutePlay,
            Source = provider.Name,
            Note = note,
            Kind = provider.Kind,
            Region = provider.Region,
        });
    }

    private static string Attribute(string html, string name)
    {
        var match = Regex.Match(html, name + @"=""(?<v>[^""]*)""", RegexOptions.IgnoreCase);
        return match.Success ? WebUtility.HtmlDecode(match.Groups["v"].Value).Trim() : string.Empty;
    }

    private static string Text(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        var plain = TagPattern.Replace(html, " ");
        plain = WebUtility.HtmlDecode(plain);
        return SpacePattern.Replace(plain, " ").Trim();
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            // 部分第三方站点证书链不完整，聚合只读取公开页面，不提交任何账号信息。
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36");
        return client;
    }
}
