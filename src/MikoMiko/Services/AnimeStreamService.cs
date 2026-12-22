using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MikoMiko.Services;

/// <summary>一条可以直接交给播放器的视频流。</summary>
public sealed class AnimePlayback
{
    public string Title { get; set; } = string.Empty;
    public string Episode { get; set; } = "正片";
    public string StreamUrl { get; set; } = string.Empty;
    public string Referer { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string Poster { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Meta { get; set; } = string.Empty;
    public AnimeDetails? Details { get; set; }
    public AnimeSource? SelectedSource { get; set; }
    public AnimeEpisode? SelectedEpisode { get; set; }
    public AnimeItem? CatalogItem { get; set; }

    /// <summary>哔哩哔哩站内播放：选集在软件内解析，官方弹幕与评论一并载入。</summary>
    public bool IsBilibili { get; set; }

    /// <summary>MacCMS 采集接口直出：线路与选集都来自 JSON，不再回到站点网页兜底。</summary>
    public bool IsMaccms { get; set; }
    public List<(long TimeMs, string Text)> Danmaku { get; set; } = new();
    public List<BilibiliComment> Comments { get; set; } = new();

    public bool IsHls => StreamUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);
}

/// <summary>详情页里的一集。</summary>
public sealed class AnimeEpisode
{
    public string Name { get; init; } = "正片";
    public string PageUrl { get; init; } = string.Empty;
    public int Order { get; init; }

    /// <summary>MacCMS 接口直接给出的 m3u8 / mp4 地址；非空时不用再抓播放页。</summary>
    public string StreamUrl { get; init; } = string.Empty;
}

/// <summary>一个播放线路及其剧集。</summary>
public sealed class AnimeSource : System.ComponentModel.INotifyPropertyChanged
{
    public string Name { get; init; } = "默认线路";
    public List<AnimeEpisode> Episodes { get; init; } = new();
    public string EpisodeCountText => $"{Episodes.Count} 集";

    private bool _isUnavailable;

    /// <summary>这条线路首集实测拿不到可播流：标记为不可用（内部缓存与自动换站依据，列表上不再展示红 ✕）。</summary>
    public bool IsUnavailable
    {
        get => _isUnavailable;
        set
        {
            if (_isUnavailable == value) return;
            _isUnavailable = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsUnavailable)));
        }
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>详情页上可直接展示的剧集信息。</summary>
public sealed class AnimeDetails
{
    public string Title { get; init; } = string.Empty;
    public string Poster { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Meta { get; init; } = string.Empty;
    public List<AnimeSource> Sources { get; init; } = new();
}

/// <summary>
/// 从追番站点的公开详情/播放页提取真实视频地址和选集列表。
/// 支持 MacCMS 的 player_aaaa、页面内直链 m3u8/mp4，以及常见播放页跳转；
/// 只读取公开页面，不提交账号信息，也不再把站点网页展示给用户。
/// </summary>
public sealed class AnimeStreamService
{
    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly Regex PlayerPattern = new(
        @"player_aaaa\s*=\s*(?<json>\{.*?\})\s*</script>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly Regex PlayerFallbackPattern = new(
        @"player_aaaa\s*=\s*(?<json>\{[^\r\n]*\})",
        RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly Regex MediaPattern = new(
        @"(?:https?:)?//[^""'<>\s]+?\.(?:m3u8|mp4)(?:\?[^""'<>\s]*)?",
        RegexOptions.IgnoreCase);
    private static readonly Regex AnyAnchor = new(
        @"<a\b(?<attrs>[^>]*)>(?<body>.*?)</a>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly Regex TagPattern = new(@"<[^>]+>", RegexOptions.Singleline);
    private static readonly Regex SpacePattern = new(@"\s+");
    private static readonly Regex HrefPattern = new(
        @"href=""(?<href>[^""]+)""",
        RegexOptions.IgnoreCase);
    private static readonly Regex EpisodePattern = new(
        @"(?:/(?:p|play)/[^/?#]+-|/mhyskan/[^/?#]+-)(?<sid>\d+)-(?<nid>\d+)",
        RegexOptions.IgnoreCase);
    private static readonly Regex PlayHrefPattern = new(
        @"(?:/(?:p|play|mhyskan|vodplay)/)",
        RegexOptions.IgnoreCase);
    private static readonly Regex StatusPattern = new(
        @"(?:已完结|完结|全\s*\d+\s*集|更新(?:至|到)?\s*第?\s*\d+\s*[集话期]?|连载中|正片)",
        RegexOptions.IgnoreCase);
    private static readonly Regex YhdmtvPlayerPattern = new(
        @"Iyplayer\s*=\s*\{[^}]*?id\s*:\s*(?<id>\d+)",
        RegexOptions.IgnoreCase);

    public async Task<AnimePlayback?> ResolveAsync(AnimeItem item, CancellationToken cancellationToken = default)
    {
        if (item is null) return null;

        // MacCMS 采集接口的条目：详情、多线路、选集都能从 ids 接口一次拿到，直接出直链。
        var apiBase = item.ApiBase;
        var vodId = item.VodId;
        if (string.IsNullOrWhiteSpace(apiBase) || string.IsNullOrWhiteSpace(vodId))
        {
            if (AnimeCatalogService.TryParseMaccmsUrl(item.Url, out var parsedApi, out var parsedId))
            {
                apiBase = parsedApi;
                vodId = parsedId;
            }
        }
        if (!string.IsNullOrWhiteSpace(apiBase) && !string.IsNullOrWhiteSpace(vodId))
            return await ResolveMaccmsAsync(item, apiBase, vodId, cancellationToken).ConfigureAwait(false);

        var pageUrl = string.IsNullOrWhiteSpace(item.PlayUrl) ? item.Url : item.PlayUrl;
        if (string.IsNullOrWhiteSpace(pageUrl)) return null;

        try
        {
            var pageHtml = await FetchAsync(pageUrl, item.Url, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(pageHtml)) return null;

            var details = BuildDetails(pageHtml, pageUrl, item);

            // 详情页本身就是播放页时，直接取流。
            var direct = ParseHtml(pageHtml, pageUrl, item, details, null, null);
            if (direct is not null)
            {
                if (details.Sources.Count == 0)
                    details.Sources.Add(new AnimeSource
                    {
                        Name = "默认线路",
                        Episodes = new List<AnimeEpisode>
                        {
                            new() { Name = direct.Episode, PageUrl = pageUrl, Order = 1 },
                        },
                    });
                direct.Details = details;
                direct.SelectedEpisode = details.Sources.FirstOrDefault()?.Episodes.FirstOrDefault();
                direct.SelectedSource = details.Sources.FirstOrDefault();
                return direct;
            }

            if (details.Sources.Count == 0)
            {
                // 详情页没有播放数据时，按“第一播放源、第一集”取播放页。
                var candidates = FindPlayPages(pageHtml, pageUrl);
                foreach (var candidate in candidates.Take(3))
                {
                    var playHtml = await FetchAsync(candidate, pageUrl, cancellationToken).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(playHtml)) continue;
                    var fallback = ParseHtml(playHtml, candidate, item, details, null, null);
                    if (fallback is null) continue;
                    fallback.Details = details;
                    fallback.SelectedEpisode = new AnimeEpisode { Name = fallback.Episode, PageUrl = candidate, Order = 1 };
                    fallback.SelectedSource = new AnimeSource
                    {
                        Name = "默认线路",
                        Episodes = new List<AnimeEpisode> { fallback.SelectedEpisode },
                    };
                    details.Sources.Add(fallback.SelectedSource);
                    return fallback;
                }
                return null;
            }

            // 逐个线路尝试第一集，遇到源站限制时继续往后找。
            foreach (var source in details.Sources.Take(4))
            {
                foreach (var episode in source.Episodes.Take(2))
                {
                    var playback = await ResolveEpisodeAsync(details, source, episode, item, cancellationToken)
                        .ConfigureAwait(false);
                    if (playback is not null) return playback;
                }
            }
        }
        catch
        {
            // 网络失败或页面结构变化时返回空，由界面提示用户。
        }

        return null;
    }

    /// <summary>切换线路或选集时按对应播放页重新取流。</summary>
    public async Task<AnimePlayback?> ResolveEpisodeAsync(AnimeDetails details, AnimeSource source,
        AnimeEpisode episode, AnimeItem item, CancellationToken cancellationToken = default)
    {
        // MacCMS 线路的每一集都带着直链，切换线路 / 选集秒开，不用再请求。
        if (!string.IsNullOrWhiteSpace(episode.StreamUrl))
        {
            return new AnimePlayback
            {
                Title = string.IsNullOrWhiteSpace(details.Title) ? item.Title : details.Title,
                Episode = episode.Name,
                StreamUrl = episode.StreamUrl,
                Referer = string.Empty,
                Source = source.Name,
                Poster = !string.IsNullOrWhiteSpace(details.Poster) ? details.Poster : item.Poster,
                Description = details.Description,
                Meta = details.Meta,
                Details = details,
                SelectedSource = source,
                SelectedEpisode = episode,
                CatalogItem = item,
                IsMaccms = true,
            };
        }

        if (detailUrlInvalid(episode.PageUrl)) return null;
        try
        {
            var html = await FetchAsync(episode.PageUrl, item.Url, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(html)) return null;
            var yhdmtvStream = await ResolveYhdmtvStreamAsync(html, episode.PageUrl, cancellationToken)
                .ConfigureAwait(false);
            return ParseHtml(html, episode.PageUrl, item, details, source, episode, yhdmtvStream);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 走 MacCMS V10 的 `ac=videolist&ids=` 详情接口：vod_play_from 用 $$$ 分线路，
    /// vod_play_url 用 $$$ 对齐线路、用 # 分集、每集是 `名称$直链`。只保留 m3u8 / mp4 直链。
    /// </summary>
    private async Task<AnimePlayback?> ResolveMaccmsAsync(AnimeItem item, string apiBase, string vodId,
        CancellationToken cancellationToken)
    {
        try
        {
            var url = $"{apiBase}?ac=videolist&ids={Uri.EscapeDataString(vodId)}";
            var json = await FetchAsync(url, string.Empty, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json)) return null;

            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
                return null;

            JsonElement vod = default;
            foreach (var node in list.EnumerateArray())
            {
                vod = node;
                break;
            }
            if (vod.ValueKind != JsonValueKind.Object) return null;

            var title = NodeString(vod, "vod_name");
            if (title.Length == 0) title = item.Title;
            var poster = NodeString(vod, "vod_pic");
            if (poster.Length == 0) poster = item.Poster;

            var sources = ParseMaccmsSources(NodeString(vod, "vod_play_from"), NodeString(vod, "vod_play_url"));
            if (sources.Count == 0) return null;

            var metaParts = new List<string>();
            var remarks = NodeString(vod, "vod_remarks");
            if (remarks.Length > 0) metaParts.Add(remarks);
            var year = NodeString(vod, "vod_year");
            if (year.Length > 0 && year != "0") metaParts.Add(year + " 年");
            var area = NodeString(vod, "vod_area");
            if (area.Length > 0) metaParts.Add(area);
            var scoreText = NodeString(vod, "vod_score");
            if (double.TryParse(scoreText, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var score) && score > 0)
                metaParts.Add($"{score:0.0} 分");
            var typeName = NodeString(vod, "type_name");
            if (typeName.Length > 0) metaParts.Add(typeName);
            if (!string.IsNullOrWhiteSpace(item.Source)) metaParts.Add(item.Source);

            var description = Text(NodeString(vod, "vod_content"));
            if (description.Length == 0) description = Text(NodeString(vod, "vod_blurb"));
            if (description.Length == 0) description = item.Note;
            if (description.Length > 420) description = description[..420] + "…";

            var details = new AnimeDetails
            {
                Title = title,
                Poster = poster,
                Description = description,
                Meta = string.Join(" · ", metaParts),
                Sources = sources,
            };

            // 优先选带 m3u8 高清直链的线路，其次第一条可用线路。
            var preferred = sources.FirstOrDefault(s =>
                s.Episodes.Any(e => e.StreamUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))) ?? sources[0];
            var episode = preferred.Episodes.FirstOrDefault(e =>
                e.StreamUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)) ?? preferred.Episodes[0];

            return new AnimePlayback
            {
                Title = title,
                Episode = episode.Name,
                StreamUrl = episode.StreamUrl,
                Referer = string.Empty,
                Source = preferred.Name,
                Poster = poster,
                Description = description,
                Meta = details.Meta,
                Details = details,
                SelectedSource = preferred,
                SelectedEpisode = episode,
                CatalogItem = item,
                IsMaccms = true,
            };
        }
        catch
        {
            return null;
        }
    }

    private static List<AnimeSource> ParseMaccmsSources(string playFrom, string playUrl)
    {
        var sources = new List<AnimeSource>();
        if (string.IsNullOrWhiteSpace(playUrl)) return sources;

        var lineNames = (playFrom ?? string.Empty).Split("$$$", StringSplitOptions.None);
        var lineUrls = playUrl.Split("$$$", StringSplitOptions.None);
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var line = 0; line < lineUrls.Length; line++)
        {
            var episodes = new List<AnimeEpisode>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in lineUrls[line].Split('#'))
            {
                var segment = part.Trim();
                if (segment.Length == 0) continue;
                var name = string.Empty;
                var link = segment;
                var dollar = segment.IndexOf('$');
                if (dollar > 0 && segment[(dollar + 1)..].TrimStart().StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    name = segment[..dollar].Trim();
                    link = segment[(dollar + 1)..].Trim();
                }
                link = link.Replace("\\/", "/", StringComparison.Ordinal);
                if (!link.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
                if (!MediaPattern.IsMatch(link)) continue;
                if (!seen.Add(link)) continue;

                name = CleanLabel(name);
                if (name.Length == 0) name = $"第 {episodes.Count + 1} 集";
                if (name.Length > 32) name = name[..32];
                episodes.Add(new AnimeEpisode
                {
                    Name = name,
                    PageUrl = string.Empty,
                    Order = episodes.Count + 1,
                    StreamUrl = link,
                });
            }
            if (episodes.Count == 0) continue;

            var rawName = line < lineNames.Length ? lineNames[line] : string.Empty;
            var friendly = MaccmsLineName(rawName, line + 1);
            var unique = friendly;
            for (var suffix = 2; !usedNames.Add(unique); suffix++) unique = $"{friendly} {suffix}";
            sources.Add(new AnimeSource { Name = unique, Episodes = episodes });
        }
        return sources;
    }

    /// <summary>把 MacCMS 的线路代号（lzm3u8 / wjm3u8 / modum3u8 …）换成用户看得懂的名字。</summary>
    private static string MaccmsLineName(string raw, int ordinal)
    {
        var key = (raw ?? string.Empty).Trim().ToLowerInvariant();
        if (key.Length == 0) return $"线路 {ordinal}";
        if (key.Contains("wjm3u8") || key.Contains("wujin")) return "无尽线路";
        if (key.Contains("lzm3u8") || key.Contains("liangzi")) return "量子线路";
        if (key.Contains("modum3u8") || key.Contains("mdzy")) return "魔都线路";
        if (key.Contains("zuidam3u8") || key.Contains("zdm3u8") || key.Contains("zuida")) return "最大线路";
        if (key.Contains("hnm3u8") || key.Contains("hongniu")) return "红牛线路";
        if (key.Contains("jinying") || key.Contains("jym3u8")) return "金鹰线路";
        if (key.Contains("360")) return "360线路";
        if (key.Contains("hym3u8") || key.Contains("huya")) return "虎牙线路";
        if (key.Contains("nnm3u8") || key.Contains("niuniu")) return "牛牛线路";
        if (key.Contains("m3u8")) return $"高清线路 {ordinal}";
        return raw!.Trim().Length > 12 ? $"线路 {ordinal}" : raw.Trim();
    }

    private static string NodeString(JsonElement node, string name)
    {
        if (!node.TryGetProperty(name, out var value)) return string.Empty;
        return value.ValueKind switch
        {
            JsonValueKind.String => (value.GetString() ?? string.Empty).Trim(),
            JsonValueKind.Number => value.ToString().Trim(),
            _ => string.Empty,
        };
    }

    /// <summary>
    /// 樱花TV 的播放器不把 m3u8 写进 HTML，而是先用播放页里的线路 id 换取短期令牌，
    /// 再请求 /openapi/playline/{id} 取得真实直链。这里复刻同一套公开请求。
    /// </summary>
    private static async Task<string> ResolveYhdmtvStreamAsync(string html, string pageUrl,
        CancellationToken cancellationToken)
    {
        if (!SafeHost(pageUrl).Contains("yhdmtv", StringComparison.OrdinalIgnoreCase)) return string.Empty;

        var match = YhdmtvPlayerPattern.Match(html);
        if (!match.Success) return string.Empty;

        try
        {
            var host = new Uri(pageUrl).GetLeftPart(UriPartial.Authority);
            var tokenJson = await FetchAsync(host + "/openapi/playline/0", pageUrl, cancellationToken)
                .ConfigureAwait(false);
            using var tokenDocument = JsonDocument.Parse(tokenJson);
            if (!tokenDocument.RootElement.TryGetProperty("t", out var tokenNode)) return string.Empty;
            var token = tokenNode.GetString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(token)) return string.Empty;

            var lineUrl = $"{host}/openapi/playline/{match.Groups["id"].Value}?pt={Uri.EscapeDataString(token)}";
            var lineJson = await FetchAsync(lineUrl, pageUrl, cancellationToken).ConfigureAwait(false);
            using var lineDocument = JsonDocument.Parse(lineJson);
            if (!lineDocument.RootElement.TryGetProperty("info", out var info)) return string.Empty;
            if (!info.TryGetProperty("file", out var fileNode)) return string.Empty;
            var file = fileNode.GetString() ?? string.Empty;
            return MediaPattern.IsMatch(file) ? file : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool detailUrlInvalid(string url)
        => string.IsNullOrWhiteSpace(url) || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase);

    private static AnimePlayback? ParseHtml(string html, string pageUrl, AnimeItem item, AnimeDetails? details,
        AnimeSource? source, AnimeEpisode? episode, string? knownStream = null)
    {
        var stream = string.IsNullOrWhiteSpace(knownStream) ? ParsePlayerJson(html, pageUrl) : knownStream;
        if (string.IsNullOrWhiteSpace(stream))
            stream = ParseDirectMedia(html, pageUrl);
        if (string.IsNullOrWhiteSpace(stream)) return null;

        return new AnimePlayback
        {
            Title = details?.Title ?? item.Title,
            Episode = episode?.Name ?? ReadEpisode(pageUrl),
            StreamUrl = stream,
            Referer = pageUrl,
            Source = source?.Name ?? item.Source,
            Poster = !string.IsNullOrWhiteSpace(item.Poster)
                ? item.Poster
                : (string.IsNullOrWhiteSpace(details?.Poster) ? string.Empty : details.Poster),
            Description = details?.Description ?? string.Empty,
            Meta = details?.Meta ?? item.Note,
            Details = details,
            SelectedSource = source,
            SelectedEpisode = episode,
            CatalogItem = item,
        };
    }

    private static AnimeDetails BuildDetails(string html, string pageUrl, AnimeItem item)
    {
        var sources = ParseSources(html, pageUrl);
        return new AnimeDetails
        {
            Title = string.IsNullOrWhiteSpace(item.Title) ? ReadTitle(html) : item.Title,
            Poster = !string.IsNullOrWhiteSpace(item.Poster) ? item.Poster : ReadPoster(html),
            Description = ReadDescription(html, item.Note),
            Meta = BuildMeta(html, item),
            Sources = sources,
        };
    }

    private static List<AnimeSource> ParseSources(string html, string pageUrl)
    {
        var host = SafeHost(pageUrl);
        List<AnimeSource> sources;

        if (host.Contains("superpix", StringComparison.OrdinalIgnoreCase))
            sources = ParseSuperpixSources(html, pageUrl);
        else if (host.Contains("mh-ys", StringComparison.OrdinalIgnoreCase))
            sources = ParseMhysSources(html, pageUrl);
        else if (host.Contains("yhdmtv", StringComparison.OrdinalIgnoreCase))
            sources = ParseYhdmtvSources(html, pageUrl);
        else
            sources = ParseGenericSources(html, pageUrl);

        if (sources.Count == 0)
            sources = ParseGenericSources(html, pageUrl);
        return sources;
    }

    private static List<AnimeSource> ParseSuperpixSources(string html, string pageUrl)
    {
        var sources = new List<AnimeSource>();
        var sections = Regex.Matches(html,
            @"<h3[^>]*class=""title""[^>]*>(?<name>.*?)</h3>(?<body>.*?)(?=<h3[^>]*class=""title""|$)",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        foreach (Match section in sections)
        {
            var episodes = ParseAnchors(section.Groups["body"].Value, pageUrl);
            if (episodes.Count == 0) continue;
            var name = Text(section.Groups["name"].Value);
            if (name.Length == 0 || name is "剧情介绍" or "猜你喜欢") continue;
            sources.Add(new AnimeSource
            {
                Name = name.Contains("m3u8", StringComparison.OrdinalIgnoreCase) ? "高清线路" : name,
                Episodes = episodes,
            });
        }
        return sources;
    }

    private static List<AnimeSource> ParseMhysSources(string html, string pageUrl)
    {
        var tabNames = new Dictionary<int, string>();
        foreach (Match match in Regex.Matches(html,
                     @"switch=""tab_con_playlist_(?<n>\d+)""[^>]*>(?<body>.*?)</li>",
                     RegexOptions.Singleline | RegexOptions.IgnoreCase))
        {
            var index = int.TryParse(match.Groups["n"].Value, out var n) ? n : 0;
            var name = Text(match.Groups["body"].Value);
            if (name.Length > 0) tabNames[index] = name;
        }

        var groups = new Dictionary<int, List<AnimeEpisode>>();
        foreach (Match anchor in AnyAnchor.Matches(html))
        {
            var href = Attribute(anchor.Groups["attrs"].Value, "href");
            if (!IsPlayHref(href)) continue;
            var route = PlayRoute(href);
            if (route.Nid < 0) continue;
            var label = Text(anchor.Groups["body"].Value);
            if (label.Length == 0) label = Attribute(anchor.Groups["attrs"].Value, "title");
            var episode = CreateEpisode(label, href, route.Nid, pageUrl);
            if (episode is null) continue;
            if (!groups.TryGetValue(route.Sid, out var list))
                groups[route.Sid] = list = new List<AnimeEpisode>();
            if (list.All(e => !string.Equals(e.PageUrl, episode.PageUrl, StringComparison.OrdinalIgnoreCase)))
                list.Add(episode);
        }

        var sources = new List<AnimeSource>();
        var sortIndex = 0;
        foreach (var pair in groups.OrderBy(g => g.Key))
        {
            var sorted = SortEpisodes(pair.Value);
            if (sorted.Count == 0) continue;
            sortIndex++;
            sources.Add(new AnimeSource
            {
                Name = tabNames.TryGetValue(pair.Key, out var name) ? name : $"线路 {sortIndex}",
                Episodes = sorted,
            });
        }
        return sources;
    }

    private static List<AnimeSource> ParseYhdmtvSources(string html, string pageUrl)
    {
        var episodes = new List<AnimeEpisode>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match anchor in AnyAnchor.Matches(html))
        {
            var href = Attribute(anchor.Groups["attrs"].Value, "href");
            if (!Regex.IsMatch(href, @"/p/\d+/\d+/\d+", RegexOptions.IgnoreCase)) continue;
            var absolute = Normalize(href, pageUrl);
            if (string.IsNullOrWhiteSpace(absolute) || !seen.Add(absolute)) continue;
            var route = PlayRoute(href);
            if (route.Nid < 0) continue;
            var label = Text(anchor.Groups["body"].Value);
            if (label.Length == 0) label = Attribute(anchor.Groups["attrs"].Value, "title");
            var episode = CreateEpisode(label, href, route.Nid, pageUrl);
            if (episode is not null) episodes.Add(episode);
        }

        var sorted = SortEpisodes(episodes);
        if (sorted.Count == 0) return new List<AnimeSource>();
        // 樱花TV 的链接 ID 是内部长编号，按真实顺序生成用户可读的集数。
        var ordered = new List<AnimeEpisode>();
        for (var i = 0; i < sorted.Count; i++)
        {
            ordered.Add(new AnimeEpisode
            {
                Name = $"第 {i + 1} 集",
                PageUrl = sorted[i].PageUrl,
                Order = i + 1,
            });
        }
        return new List<AnimeSource>
        {
            new() { Name = "优选云", Episodes = ordered },
        };
    }

    private static List<AnimeSource> ParseGenericSources(string html, string pageUrl)
    {
        var groups = new Dictionary<int, List<AnimeEpisode>>();
        foreach (Match anchor in AnyAnchor.Matches(html))
        {
            var href = Attribute(anchor.Groups["attrs"].Value, "href");
            if (!IsPlayHref(href)) continue;
            var route = PlayRoute(href);
            if (route.Nid < 0) continue;
            var label = Text(anchor.Groups["body"].Value);
            if (label.Length == 0) label = Attribute(anchor.Groups["attrs"].Value, "title");
            var episode = CreateEpisode(label, href, route.Nid, pageUrl);
            if (episode is null) continue;
            if (!groups.TryGetValue(route.Sid, out var list))
                groups[route.Sid] = list = new List<AnimeEpisode>();
            if (list.All(e => !string.Equals(e.PageUrl, episode.PageUrl, StringComparison.OrdinalIgnoreCase)))
                list.Add(episode);
        }

        if (groups.Count == 0) return new List<AnimeSource>();

        // 只有一条线路时用站点常见的默认名称，避免用户看到没有意义的“线路 9”。
        if (groups.Count == 1)
        {
            var host = SafeHost(pageUrl);
            var name = host.Contains("zhuidm", StringComparison.OrdinalIgnoreCase) ? "极速线路" : "默认线路";
            var episodes = SortEpisodes(groups.Values.First());
            return episodes.Count == 0
                ? new List<AnimeSource>()
                : new List<AnimeSource> { new() { Name = name, Episodes = episodes } };
        }

        var sources = new List<AnimeSource>();
        var index = 0;
        foreach (var pair in groups.OrderBy(g => g.Key))
        {
            var episodes = SortEpisodes(pair.Value);
            if (episodes.Count == 0) continue;
            index++;
            sources.Add(new AnimeSource { Name = $"线路 {index}", Episodes = episodes });
        }
        return sources;
    }

    private static List<AnimeEpisode> ParseAnchors(string html, string pageUrl)
    {
        var episodes = new List<AnimeEpisode>();
        foreach (Match anchor in AnyAnchor.Matches(html))
        {
            var href = Attribute(anchor.Groups["attrs"].Value, "href");
            if (!IsPlayHref(href)) continue;
            var route = PlayRoute(href);
            if (route.Nid < 0) continue;
            var label = Text(anchor.Groups["body"].Value);
            if (label.Length == 0) label = Attribute(anchor.Groups["attrs"].Value, "title");
            var episode = CreateEpisode(label, href, route.Nid, pageUrl);
            if (episode is null) continue;
            if (episodes.All(e => !string.Equals(e.PageUrl, episode.PageUrl, StringComparison.OrdinalIgnoreCase)))
                episodes.Add(episode);
        }
        return SortEpisodes(episodes);
    }

    private static AnimeEpisode? CreateEpisode(string label, string href, int nid, string pageUrl)
    {
        var absolute = Normalize(href, pageUrl);
        if (string.IsNullOrWhiteSpace(absolute)) return null;
        label = CleanLabel(label);
        if (label.Length == 0 || label is "立即播放" or "播放")
        {
            label = nid > 0 && nid < 10000 ? $"第 {nid} 集" : (nid == 0 ? "正片" : "正片");
            if (label.Length > 28) label = "正片";
        }
        if (label.Length > 32) label = label[..32];
        return new AnimeEpisode { Name = label, PageUrl = absolute, Order = nid };
    }

    private static List<AnimeEpisode> SortEpisodes(IEnumerable<AnimeEpisode> episodes)
    {
        return episodes
            .GroupBy(e => e.PageUrl, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(e => e.Order <= 0 ? 999999 : e.Order)
            .ThenBy(e => NumericLabel(e.Name))
            .ToList();
    }

    private static int NumericLabel(string label)
    {
        var match = Regex.Match(label ?? string.Empty, @"\d+");
        return match.Success && int.TryParse(match.Value, out var value) ? value : 999999;
    }

    private static string CleanLabel(string value)
    {
        value = Text(value);
        value = value.Replace("立即播放", string.Empty, StringComparison.Ordinal).Trim();
        return value;
    }

    private static (int Sid, int Nid) PlayRoute(string href)
    {
        if (string.IsNullOrWhiteSpace(href)) return (-1, -1);
        var path = href;
        try { path = new Uri(href, UriKind.RelativeOrAbsolute).IsAbsoluteUri ? new Uri(href).AbsolutePath : href; }
        catch { }
        path = Regex.Replace(path, @"\.html?$", string.Empty, RegexOptions.IgnoreCase);
        var numbers = Regex.Matches(path, @"\d+");
        if (numbers.Count == 0) return (-1, -1);
        var nid = int.TryParse(numbers[^1].Value, out var n) ? n : -1;
        var sid = numbers.Count >= 2 && int.TryParse(numbers[^2].Value, out var s) ? s : 0;
        return (sid, nid);
    }

    private static bool IsPlayHref(string href)
        => !string.IsNullOrWhiteSpace(href) && PlayHrefPattern.IsMatch(href);

    private static string ParsePlayerJson(string html, string pageUrl)
    {
        var match = PlayerPattern.Match(html);
        if (!match.Success) match = PlayerFallbackPattern.Match(html);
        if (!match.Success) return string.Empty;

        try
        {
            using var document = JsonDocument.Parse(match.Groups["json"].Value);
            var root = document.RootElement;
            var encryptValue = 0;
            if (root.TryGetProperty("encrypt", out var encrypt))
            {
                encryptValue = encrypt.ValueKind switch
                {
                    JsonValueKind.Number => encrypt.GetInt32(),
                    JsonValueKind.String => int.TryParse(encrypt.GetString(), out var n) ? n : 0,
                    _ => 0,
                };
            }

            foreach (var key in new[] { "url", "url_next" })
            {
                if (!root.TryGetProperty(key, out var urlNode)) continue;
                var url = urlNode.GetString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(url)) continue;
                if (encryptValue > 0)
                {
                    url = DecodeMacCmsUrl(url, encryptValue);
                    if (string.IsNullOrWhiteSpace(url)) continue;
                    // 加密字段多数是另一个播放页，只有直链才直接当视频流返回。
                    if (!MediaPattern.IsMatch(url)) continue;
                }
                return Normalize(url, pageUrl);
            }
        }
        catch
        {
            // 页面数据不是完整 JSON 时继续尝试直链。
        }
        return string.Empty;
    }

    private static string DecodeMacCmsUrl(string value, int encrypt)
    {
        try
        {
            var text = value.Trim();
            if (encrypt == 2)
            {
                // MacCMS encrypt=2：base64 后的百分号编码地址，可能连续编码两次。
                var bytes = Convert.FromBase64String(text);
                text = Encoding.UTF8.GetString(bytes);
            }
            for (var i = 0; i < 3 && text.Contains('%'); i++)
            {
                var decoded = WebUtility.UrlDecode(text);
                if (decoded == text) break;
                text = decoded;
            }
            return text.Trim();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string ParseDirectMedia(string html, string pageUrl)
    {
        var normalized = html.Replace("\\/", "/", StringComparison.Ordinal);
        foreach (Match match in MediaPattern.Matches(normalized))
        {
            var value = Normalize(WebUtility.HtmlDecode(match.Value), pageUrl);
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        return string.Empty;
    }

    private static List<string> FindPlayPages(string html, string pageUrl)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<(string Url, int Sid, int Nid)>();
        foreach (Match match in HrefPattern.Matches(html))
        {
            var href = WebUtility.HtmlDecode(match.Groups["href"].Value).Trim();
            if (href.Length == 0 || href.StartsWith('#') ||
                href.StartsWith("javascript", StringComparison.OrdinalIgnoreCase)) continue;
            if (!IsPlayHref(href)) continue;

            var absolute = Normalize(href, pageUrl);
            if (string.IsNullOrWhiteSpace(absolute) || !seen.Add(absolute)) continue;

            var episode = EpisodePattern.Match(href);
            var sid = episode.Success ? int.TryParse(episode.Groups["sid"].Value, out var s) ? s : 999 : 999;
            var nid = episode.Success ? int.TryParse(episode.Groups["nid"].Value, out var n) ? n : 999 : 999;
            // 0-0 / 1-0 通常是预告或播放器壳页，放在真正剧集之后。
            if (nid == 0) sid += 1000;
            candidates.Add((absolute, sid, nid));
        }

        return candidates
            .OrderBy(c => c.Sid)
            .ThenBy(c => c.Nid)
            .Select(c => c.Url)
            .ToList();
    }

    private static string Normalize(string raw, string baseUrl)
    {
        raw = WebUtility.HtmlDecode(raw ?? string.Empty).Trim();
        if (raw.Length == 0) return string.Empty;
        raw = raw.Replace("\\/", "/", StringComparison.Ordinal);
        if (raw.StartsWith("//", StringComparison.Ordinal)) raw = "https:" + raw;
        try
        {
            var absolute = new Uri(new Uri(baseUrl, UriKind.Absolute), raw).ToString();
            return absolute.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? absolute : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string ReadEpisode(string pageUrl)
    {
        var episode = EpisodePattern.Match(pageUrl);
        if (!episode.Success) return "第 1 集";
        if (!int.TryParse(episode.Groups["nid"].Value, out var nid) || nid <= 0) return "第 1 集";
        return $"第 {nid} 集";
    }

    private static string ReadPoster(string html)
    {
        var poster = Attribute(html, "content", "og:image");
        if (!string.IsNullOrWhiteSpace(poster)) return poster;
        var match = Regex.Match(html,
            @"class=""module-info-poster"">.*?data-original=""(?<url>https?://[^""]+)""",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        return match.Success ? match.Groups["url"].Value : string.Empty;
    }

    private static string ReadTitle(string html)
    {
        var match = Regex.Match(html, @"<title[^>]*>(?<t>.*?)</title>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        var title = Text(match.Groups["t"].Value);
        title = Regex.Split(title, @"(?:详情介绍|在线观看|免费在线| - )")[0].Trim();
        return title.Length > 0 ? title : "追番 / 影视";
    }

    private static string ReadDescription(string html, string fallback)
    {
        var description = WebUtility.HtmlDecode(Attribute(html, "content", "og:description")).Trim();

        // 有些站点把 og:description 写成 webkit 之类的前端占位，不能直接展示。
        if (!LooksLikeDescription(description))
        {
            var meta = Regex.Match(html,
                @"<meta[^>]+name=""(?:description|Description)""[^>]+content=""(?<v>[^""]*)""",
                RegexOptions.IgnoreCase);
            if (!meta.Success)
            {
                meta = Regex.Match(html,
                    @"<meta[^>]+content=""(?<v>[^""]*)""[^>]+name=""(?:description|Description)""",
                    RegexOptions.IgnoreCase);
            }
            description = meta.Success ? WebUtility.HtmlDecode(meta.Groups["v"].Value).Trim() : string.Empty;
        }

        if (!LooksLikeDescription(description))
        {
            var intro = Regex.Match(html,
                @"<(?:div|p)[^>]*(?:introduction-content|yplx_c3|desc)[^>]*>(?<body>.*?)</(?:div|p)>",
                RegexOptions.Singleline | RegexOptions.IgnoreCase);
            description = intro.Success ? Text(intro.Groups["body"].Value) : string.Empty;
        }

        if (!LooksLikeDescription(description)) return fallback;
        for (var i = 0; i < 2; i++)
        {
            description = WebUtility.HtmlDecode(description).Replace("&nbsp;", " ", StringComparison.OrdinalIgnoreCase);
        }
        description = Regex.Replace(description, @"\s+", " ").Trim();
        description = Regex.Replace(description, @"^\s*(?:剧情)?[:：]\s*", string.Empty);
        return description.Length > 420 ? description[..420] + "…" : description;
    }

    private static bool LooksLikeDescription(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var text = value.Trim();
        if (text.Length < 12) return false;
        var lower = text.ToLowerInvariant();
        return !lower.Contains("webkit") && !lower.Contains("width=device") &&
               !lower.Contains("initial-scale") && !lower.Contains("text/html") &&
               !lower.Contains("<!doctype");
    }

    private static string BuildMeta(string html, AnimeItem item)
    {
        var status = StatusPattern.Match(html);
        var parts = new List<string>();
        if (status.Success)
        {
            var value = Text(status.Value);
            if (value.Length > 0) parts.Add(value);
        }
        if (!string.IsNullOrWhiteSpace(item.Note) && !parts.Contains(item.Note)) parts.Add(item.Note);
        if (!string.IsNullOrWhiteSpace(item.Kind)) parts.Add(item.Kind);
        if (!string.IsNullOrWhiteSpace(item.Region) && item.Region != "其他") parts.Add(item.Region);
        if (!string.IsNullOrWhiteSpace(item.Source)) parts.Add(item.Source);
        return string.Join(" · ", parts);
    }

    private static string Attribute(string html, string name, string? nearToken = null)
    {
        if (!string.IsNullOrWhiteSpace(nearToken))
        {
            var tokenIndex = html.IndexOf(nearToken, StringComparison.OrdinalIgnoreCase);
            if (tokenIndex >= 0)
            {
                var tagStart = html.LastIndexOf('<', tokenIndex);
                var tagEnd = html.IndexOf('>', tokenIndex);
                if (tagStart >= 0 && tagEnd > tagStart)
                {
                    var snippet = html[tagStart..(tagEnd + 1)];
                    var nested = Regex.Match(snippet, name + @"=""(?<v>[^""]*)""", RegexOptions.IgnoreCase);
                    if (nested.Success) return WebUtility.HtmlDecode(nested.Groups["v"].Value).Trim();
                }
            }
        }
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

    private static string SafeHost(string url)
    {
        try { return new Uri(url).Host; } catch { return string.Empty; }
    }

    private static async Task<string> FetchAsync(string url, string referer, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        request.Headers.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9");
        if (!string.IsNullOrWhiteSpace(referer))
            request.Headers.Referrer = new Uri(referer, UriKind.Absolute);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return string.Empty;
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(18) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36");
        return client;
    }
}
