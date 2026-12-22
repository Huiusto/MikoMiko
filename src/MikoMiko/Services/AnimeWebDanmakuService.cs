using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MikoMiko.Services;

/// <summary>一条可在播放器里渲染的在线弹幕：时间轴（毫秒）、文本、颜色与模式（1/2/3 滚动、5 顶部、4 底部）。</summary>
public sealed class AnimeDanmakuItem
{
    public long TimeMs { get; init; }
    public string Text { get; init; } = string.Empty;
    public string Color { get; init; } = "#FFFFFF";
    public int Mode { get; init; } = 1;
}

/// <summary>
/// 追番/影视的弹幕同步服务：
/// 1) 哔哩哔哩直连播放已自带官方弹幕（<see cref="AnimePlayback.Danmaku"/>），直接沿用；
/// 2) 第三方 MacCMS / 采集站没有弹幕接口时，按作品名到哔哩哔哩番剧/影视库匹配同一部作品，
///    再按当前集数取对应 cid 的弹幕文件（dm/list.so），让换源播放也能看到同一条时间轴的弹幕。
/// 任何一步失败都返回空列表，绝不影响播放。
/// </summary>
public sealed class AnimeWebDanmakuService
{
    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly Regex DmPattern = new(
        @"<d\s+p=""(?<p>[^""]+)""[^>]*>(?<text>.*?)</d>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TagPattern = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex NormalizePattern = new(@"[\s\p{P}\p{S}]+", RegexOptions.Compiled);
    private static readonly Regex SeasonPattern = new(@"第[一二三四五六七八九十百0-9]+[季部]", RegexOptions.Compiled);
    private static readonly Regex EpisodeNumberPattern = new(@"第\s*(?<n>[0-9]+|[一二三四五六七八九十百]+)\s*[集话期]", RegexOptions.Compiled);
    private static readonly Regex UrlSsidPattern = new(@"/bangumi/play/ss(?<n>\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UrlEpidPattern = new(@"/bangumi/play/ep(?<n>\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        return client;
    }

    /// <summary>为一次播放取弹幕：优先用播放结果自带的官方弹幕，否则按片名到 B 站匹配后拉取。无结果返回空列表。</summary>
    public async Task<List<AnimeDanmakuItem>> FetchAsync(AnimePlayback playback, CancellationToken ct = default)
    {
        if (playback is null) return new List<AnimeDanmakuItem>();

        if (playback.Danmaku is { Count: > 0 })
        {
            return playback.Danmaku
                .Where(d => !string.IsNullOrWhiteSpace(d.Text))
                .Select(d => new AnimeDanmakuItem { TimeMs = Math.Max(0, d.TimeMs), Text = d.Text.Trim(), Color = "#FFFFFF", Mode = 1 })
                .OrderBy(d => d.TimeMs)
                .Take(3000)
                .ToList();
        }

        try
        {
            var title = CleanTitle(playback.Title);
            if (title.Length == 0) return new List<AnimeDanmakuItem>();

            var order = ResolveEpisodeOrder(playback);
            var encoded = Uri.EscapeDataString(title);

            // 先搜番剧库（media_bangumi），再搜影视库（media_ft）。
            foreach (var searchType in new[] { "media_bangumi", "media_ft" })
            {
                var match = await FindSeasonMatchAsync(searchType, encoded, title, ct).ConfigureAwait(false);
                if (match is null) continue;
                var cid = await ResolveSeasonEpisodeCidAsync(match.Value.SeasonId, match.Value.EpisodeId, order, ct)
                    .ConfigureAwait(false);
                if (cid <= 0) continue;
                var items = await FetchDmAsync(cid, ct).ConfigureAwait(false);
                if (items.Count > 0) return items;
            }

            // 番剧库没有时，再按普通视频（UGC）严格同名匹配一次。
            var bvid = await FindVideoMatchAsync(encoded, title, ct).ConfigureAwait(false);
            if (bvid.Length > 0)
            {
                var cid = await ResolveVideoCidAsync(bvid, order, ct).ConfigureAwait(false);
                if (cid > 0)
                {
                    var items = await FetchDmAsync(cid, ct).ConfigureAwait(false);
                    if (items.Count > 0) return items;
                }
            }
        }
        catch
        {
            // 弹幕同步失败只影响弹幕层，不影响播放。
        }

        return new List<AnimeDanmakuItem>();
    }

    /// <summary>按「作品名 + 集数」从 B 站公开接口实测取弹幕的调试入口（探针 / 截图用），返回弹幕条数与首个 cid。</summary>
    public async Task<(int Count, long Cid)> ProbeAsync(string title, int order = 1, CancellationToken ct = default)
    {
        try
        {
            var clean = CleanTitle(title);
            var encoded = Uri.EscapeDataString(clean);
            foreach (var searchType in new[] { "media_bangumi", "media_ft" })
            {
                var match = await FindSeasonMatchAsync(searchType, encoded, clean, ct).ConfigureAwait(false);
                if (match is null) continue;
                var cid = await ResolveSeasonEpisodeCidAsync(match.Value.SeasonId, match.Value.EpisodeId, order, ct)
                    .ConfigureAwait(false);
                if (cid <= 0) continue;
                var items = await FetchDmAsync(cid, ct).ConfigureAwait(false);
                if (items.Count > 0) return (items.Count, cid);
            }
        }
        catch
        {
            // 探针失败按 0 条处理。
        }
        return (0, 0);
    }

    private static string CleanTitle(string? raw)
    {
        var value = (raw ?? string.Empty).Trim();
        // 去掉「第X季」这类尾巴后再搜，命中率更高；原片名里有季数时仍保留季信息用于后续匹配。
        value = Regex.Replace(value, @"\s*[-_|·（(].*$", string.Empty);
        return value.Trim();
    }

    private static int ResolveEpisodeOrder(AnimePlayback playback)
    {
        var episode = playback.SelectedEpisode;
        if (episode is not null)
        {
            var m = EpisodeNumberPattern.Match(episode.Name ?? string.Empty);
            if (m.Success && TryParseNumber(m.Groups["n"].Value, out var n) && n > 0) return n;
            if (episode.Order > 0) return episode.Order;
        }
        return 1;
    }

    private static bool TryParseNumber(string text, out int value)
    {
        if (int.TryParse(text, out value)) return true;
        // 处理「一」「十二」这类简单中文数字。
        var map = "零一二三四五六七八九";
        var total = 0;
        var current = 0;
        foreach (var ch in text)
        {
            if (ch == '十')
            {
                total += (current == 0 ? 1 : current) * 10;
                current = 0;
            }
            else
            {
                var idx = map.IndexOf(ch);
                if (idx < 0) { value = 0; return false; }
                current = idx;
            }
        }
        value = total + current;
        return value > 0;
    }

    private async Task<(long SeasonId, long EpisodeId)?> FindSeasonMatchAsync(string searchType, string encoded,
        string title, CancellationToken ct)
    {
        using var doc = await GetJsonAsync(
            $"https://api.bilibili.com/x/web-interface/search/type?search_type={searchType}&keyword={encoded}", ct)
            .ConfigureAwait(false);
        if (doc is null) return null;
        var root = doc.RootElement;
        if (!root.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("result", out var list) ||
            list.ValueKind != JsonValueKind.Array) return null;

        var wanted = Normalize(title);
        var wantedSeason = SeasonToken(title);
        (long SeasonId, long EpisodeId, int Score)? best = null;

        foreach (var node in list.EnumerateArray())
        {
            var rawTitle = ReadString(node, "title");
            var candidateTitle = StripTags(rawTitle);
            var url = ReadString(node, "url");
            if (candidateTitle.Length == 0 || url.Length == 0) continue;

            var normalized = Normalize(candidateTitle);
            var season = SeasonToken(candidateTitle);
            if (wantedSeason.Length > 0 && season.Length > 0 && !string.Equals(wantedSeason, season, StringComparison.Ordinal))
                continue;

            int score;
            if (normalized == wanted) score = 100;
            else if (normalized.StartsWith(wanted, StringComparison.Ordinal) || wanted.StartsWith(normalized, StringComparison.Ordinal))
                score = 60 + Math.Min(20, 40 - Math.Abs(normalized.Length - wanted.Length) * 2);
            else continue;

            long seasonId = 0, episodeId = 0;
            var ss = UrlSsidPattern.Match(url);
            var ep = UrlEpidPattern.Match(url);
            if (ss.Success) long.TryParse(ss.Groups["n"].Value, out seasonId);
            else if (ep.Success) long.TryParse(ep.Groups["n"].Value, out episodeId);
            else if (long.TryParse(ReadString(node, "season_id"), out var sid)) seasonId = sid;
            if (seasonId <= 0 && episodeId <= 0) continue;

            if (best is null || score > best.Value.Score)
                best = (seasonId, episodeId, score);
        }

        return best is null ? null : (best.Value.SeasonId, best.Value.EpisodeId);
    }

    private async Task<long> ResolveSeasonEpisodeCidAsync(long seasonId, long episodeId, int order, CancellationToken ct)
    {
        var url = seasonId > 0
            ? $"https://api.bilibili.com/pgc/view/web/season?season_id={seasonId}"
            : $"https://api.bilibili.com/pgc/view/web/season?ep_id={episodeId}";
        using var doc = await GetJsonAsync(url, ct).ConfigureAwait(false);
        if (doc is null) return 0;
        var root = doc.RootElement;
        if (!root.TryGetProperty("code", out var code) || code.GetInt32() != 0) return 0;
        if (!root.TryGetProperty("result", out var result)) return 0;
        if (!result.TryGetProperty("episodes", out var episodes) || episodes.ValueKind != JsonValueKind.Array) return 0;

        var cids = new List<long>();
        foreach (var ep in episodes.EnumerateArray())
        {
            var cid = ReadLong(ep, "cid");
            if (cid > 0) cids.Add(cid);
        }
        if (cids.Count == 0) return 0;

        var index = Math.Clamp(order - 1, 0, cids.Count - 1);
        return cids[index];
    }

    private async Task<string> FindVideoMatchAsync(string encoded, string title, CancellationToken ct)
    {
        using var doc = await GetJsonAsync(
            $"https://api.bilibili.com/x/web-interface/search/type?search_type=video&keyword={encoded}", ct)
            .ConfigureAwait(false);
        if (doc is null) return string.Empty;
        var root = doc.RootElement;
        if (!root.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("result", out var list) ||
            list.ValueKind != JsonValueKind.Array) return string.Empty;
        var wanted = Normalize(title);
        foreach (var node in list.EnumerateArray())
        {
            var candidate = Normalize(StripTags(ReadString(node, "title")));
            if (candidate != wanted) continue;
            var bvid = ReadString(node, "bvid");
            if (bvid.Length > 0) return bvid;
        }
        return string.Empty;
    }

    private async Task<long> ResolveVideoCidAsync(string bvid, int order, CancellationToken ct)
    {
        using var doc = await GetJsonAsync($"https://api.bilibili.com/x/web-interface/view?bvid={bvid}", ct)
            .ConfigureAwait(false);
        if (doc is null) return 0;
        var root = doc.RootElement;
        if (!root.TryGetProperty("code", out var code) || code.GetInt32() != 0) return 0;
        if (!root.TryGetProperty("data", out var data)) return 0;
        if (data.TryGetProperty("pages", out var pages) && pages.ValueKind == JsonValueKind.Array)
        {
            var list = pages.EnumerateArray().Select(p => ReadLong(p, "cid")).Where(c => c > 0).ToList();
            if (list.Count > 0)
            {
                var idx = Math.Clamp(order - 1, 0, list.Count - 1);
                return list[idx];
            }
        }
        return ReadLong(data, "cid");
    }

    private async Task<List<AnimeDanmakuItem>> FetchDmAsync(long cid, CancellationToken ct)
        => await FetchByCidAsync(cid, ct).ConfigureAwait(false);

    /// <summary>
    /// 按 cid 取一集的弹幕（B 站直连播放与其他调用方复用）：
    /// 优先新式 protobuf 分段接口 x/v2/dm/web/seg.so（老式 list.so XML 对新番基本返回 0 条），
    /// 分段全空时再回退 list.so XML 兜底老视频。任何失败返回空列表。
    /// </summary>
    public static async Task<List<AnimeDanmakuItem>> FetchByCidAsync(long cid, CancellationToken ct = default)
    {
        if (cid <= 0) return new List<AnimeDanmakuItem>();
        var items = await FetchSegAsync(cid, ct).ConfigureAwait(false);
        if (items.Count == 0) items = await FetchXmlAsync(cid, ct).ConfigureAwait(false);
        return items;
    }

    private const int MaxSegments = 8; // 每段约 6 分钟，8 段足够覆盖 45 分钟以上的单集

    private static async Task<List<AnimeDanmakuItem>> FetchSegAsync(long cid, CancellationToken ct)
    {
        var result = new List<AnimeDanmakuItem>();
        try
        {
            for (var seg = 1; seg <= MaxSegments && result.Count < 3000; seg++)
            {
                using var response = await Http.GetAsync(
                        $"https://api.bilibili.com/x/v2/dm/web/seg.so?type=1&oid={cid}&segment_index={seg}", ct)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) break;
                var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                if (bytes.Length == 0) break;
                var before = result.Count;
                ParseDanmakuSeg(bytes, result);
                if (result.Count == before) break; // 空段：后面也不会再有
            }
        }
        catch
        {
            // protobuf 弹幕读取失败按空处理，交由 XML 兜底。
        }
        return result.OrderBy(i => i.TimeMs).Take(3000).ToList();
    }

    /// <summary>解析 DmSegMobileReply（外层 repeated 字段 1 = DanmakuElem）。</summary>
    private static void ParseDanmakuSeg(byte[] data, List<AnimeDanmakuItem> result)
    {
        var pos = 0;
        while (pos < data.Length && result.Count < 3000)
        {
            if (!TryReadVarint(data, ref pos, out var tag)) break;
            var field = (int)(tag >> 3);
            var wire = (int)(tag & 7);
            if (wire == 2)
            {
                if (!TryReadVarint(data, ref pos, out var lenU) || lenU > (ulong)(data.Length - pos)) break;
                var end = pos + (int)lenU;
                if (field == 1) ParseDanmakuElem(data, pos, end, result);
                pos = end;
            }
            else if (wire == 0)
            {
                if (!TryReadVarint(data, ref pos, out _)) break;
            }
            else if (wire == 1) pos += 8;
            else if (wire == 5) pos += 4;
            else break;
        }
    }

    /// <summary>解析 DanmakuElem：2=progress(毫秒) 3=mode 4=fontsize 5=color 7=content。</summary>
    private static void ParseDanmakuElem(byte[] data, int start, int end, List<AnimeDanmakuItem> result)
    {
        long progress = -1;
        var mode = 1;
        var color = 0xFFFFFF;
        var text = string.Empty;
        var pos = start;
        while (pos < end)
        {
            if (!TryReadVarint(data, ref pos, out var tag)) return;
            var field = (int)(tag >> 3);
            var wire = (int)(tag & 7);
            if (wire == 0)
            {
                if (!TryReadVarint(data, ref pos, out var v)) return;
                switch (field)
                {
                    case 2: progress = (long)v; break;
                    case 3: mode = (int)v; break;
                    case 5: color = (int)(v & 0xFFFFFF); break;
                }
            }
            else if (wire == 2)
            {
                if (!TryReadVarint(data, ref pos, out var lenU) || lenU > (ulong)(end - pos)) return;
                var len = (int)lenU;
                if (field == 7) text = System.Text.Encoding.UTF8.GetString(data, pos, len);
                pos += len;
            }
            else if (wire == 1) pos += 8;
            else if (wire == 5) pos += 4;
            else return;
        }
        if (progress < 0) return;
        text = text.Trim();
        if (text.Length == 0) return;
        if (text.Length > 60) text = text[..60];
        result.Add(new AnimeDanmakuItem
        {
            TimeMs = Math.Max(0, progress),
            Text = text,
            Color = $"#{color & 0xFFFFFF:X6}",
            Mode = mode,
        });
    }

    private static bool TryReadVarint(byte[] data, ref int pos, out ulong value)
    {
        value = 0;
        var shift = 0;
        while (pos < data.Length && shift < 64)
        {
            var b = data[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return true;
            shift += 7;
        }
        return false;
    }

    private static async Task<List<AnimeDanmakuItem>> FetchXmlAsync(long cid, CancellationToken ct)
    {
        var result = new List<AnimeDanmakuItem>();
        if (cid <= 0) return result;
        try
        {
            using var response = await Http.GetAsync($"https://api.bilibili.com/x/v1/dm/list.so?oid={cid}", ct)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return result;
            var xml = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            foreach (Match match in DmPattern.Matches(xml))
            {
                var p = match.Groups["p"].Value.Split(',');
                if (p.Length < 4) continue;
                if (!double.TryParse(p[0], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var seconds)) continue;
                var mode = int.TryParse(p[1], out var m) ? m : 1;
                var color = int.TryParse(p[3], out var c) ? c : 0xFFFFFF;
                var text = WebUtility.HtmlDecode(TagPattern.Replace(match.Groups["text"].Value, string.Empty)).Trim();
                if (text.Length == 0) continue;
                if (text.Length > 60) text = text[..60];
                result.Add(new AnimeDanmakuItem
                {
                    TimeMs = (long)Math.Round(Math.Max(0, seconds) * 1000),
                    Text = text,
                    Color = $"#{color & 0xFFFFFF:X6}",
                    Mode = mode,
                });
                if (result.Count >= 3000) break;
            }
        }
        catch
        {
            // 弹幕文件读取失败按无弹幕处理。
        }
        return result.OrderBy(i => i.TimeMs).ToList();
    }

    private static async Task<JsonDocument?> GetJsonAsync(string url, CancellationToken ct)
    {
        try
        {
            using var response = await Http.GetAsync(url, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json)) return null;
            return JsonDocument.Parse(json);
        }
        catch
        {
            return null;
        }
    }

    private static string Normalize(string? value)
        => NormalizePattern.Replace(value ?? string.Empty, string.Empty).ToLowerInvariant();

    private static string StripTags(string? value)
        => TagPattern.Replace(value ?? string.Empty, string.Empty).Trim();

    private static string SeasonToken(string? value)
    {
        var m = SeasonPattern.Match(value ?? string.Empty);
        if (!m.Success) return string.Empty;
        return m.Value.Replace("部", "季", StringComparison.Ordinal);
    }

    private static string ReadString(JsonElement node, string name)
    {
        if (!node.TryGetProperty(name, out var value)) return string.Empty;
        return value.ValueKind switch
        {
            JsonValueKind.String => (value.GetString() ?? string.Empty).Trim(),
            JsonValueKind.Number => value.ToString(),
            _ => string.Empty,
        };
    }

    private static long ReadLong(JsonElement node, string name)
    {
        if (!node.TryGetProperty(name, out var value)) return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n)) return n;
        return value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out var s) ? s : 0;
    }
}