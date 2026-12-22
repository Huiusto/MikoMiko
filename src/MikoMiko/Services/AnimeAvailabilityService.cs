using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MikoMiko.Services;

/// <summary>
/// 追番/影视资源可用性探测：对查询结果里的条目真实发起 HTTP 请求，播不了的条目标记为不可用（内部缓存与自动换站依据，卡片上不再标红）。
/// 规则：MacCMS 条目走 ids 接口拿各线路直链后探测线路首集；HTML 条目走现有解析器取流后探测；
/// B 站条目走 BilibiliAnimeService 解析；m3u8 必须返回 #EXTM3U，mp4 必须 200/206 且有字节。
/// 结果带内存 + 本地缓存（可用 12 小时，不可用 30 分钟），避免反复请求。
/// </summary>
public sealed class AnimeAvailabilityService
{
    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly ConcurrentDictionary<string, CacheEntry> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object FileLock = new();
    private static bool _loaded;
    private static DateTime _lastSave = DateTime.MinValue;

    private static string CacheFile => Path.Combine(SettingsService.CacheDirectory, "anime-availability.json");

    private readonly record struct CacheEntry(bool Ok, DateTime At);

    public static string KeyOf(AnimeItem item) => $"{item.Source}|{item.Url}";

    public static string KeyOf(string source, string url) => $"{source}|{url}";

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 6,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36");
        return client;
    }

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        lock (FileLock)
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                if (!File.Exists(CacheFile)) return;
                using var doc = JsonDocument.Parse(File.ReadAllText(CacheFile, Encoding.UTF8));
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (!prop.Value.TryGetProperty("ok", out var ok) || !ok.GetBoolean()) continue;
                    var ticks = prop.Value.TryGetProperty("at", out var at) && at.TryGetInt64(out var t) ? t : 0;
                    if (ticks <= 0) continue;
                    Cache[prop.Name] = new CacheEntry(true, new DateTime(ticks, DateTimeKind.Utc));
                }
            }
            catch
            {
                // 缓存损坏时忽略，重新探测即可。
            }
        }
    }

    private static void SaveThrottled()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastSave).TotalSeconds < 20) return;
        _lastSave = now;
        try
        {
            lock (FileLock)
            {
                Directory.CreateDirectory(SettingsService.CacheDirectory);
                var expired = DateTime.UtcNow - TimeSpan.FromDays(3);
                var map = new Dictionary<string, object>();
                foreach (var pair in Cache)
                {
                    if (pair.Value.At < expired) continue;
                    map[pair.Key] = new { ok = pair.Value.Ok, at = pair.Value.At.Ticks };
                }
                var tmp = CacheFile + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(map), Encoding.UTF8);
                File.Move(tmp, CacheFile, true);
            }
        }
        catch
        {
            // 写缓存失败不影响探测结果。
        }
    }

    /// <summary>读取缓存：命中返回 true/false，过期或没记录返回 null。</summary>
    public static bool? GetCached(string key)
    {
        EnsureLoaded();
        if (!Cache.TryGetValue(key, out var entry)) return null;
        var ttl = entry.Ok ? TimeSpan.FromHours(12) : TimeSpan.FromMinutes(30);
        if (DateTime.UtcNow - entry.At > ttl) return null;
        return entry.Ok;
    }

    public static void Remember(string key, bool ok)
    {
        EnsureLoaded();
        Cache[key] = new CacheEntry(ok, DateTime.UtcNow);
        SaveThrottled();
    }

    /// <summary>探测单个条目；超时或网络异常返回 null（表示「未知」，不标记不可用）。</summary>
    public async Task<bool?> CheckAsync(AnimeItem item, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var key = KeyOf(item);
        if (GetCached(key) is bool cached) return cached;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            bool ok;
            if (IsBilibili(item))
            {
                var bilibili = new BilibiliAnimeService();
                var playback = await bilibili.ResolveAsync(item.Url, item.Title, cts.Token).ConfigureAwait(false);
                ok = playback is not null && !string.IsNullOrWhiteSpace(playback.StreamUrl);
                if (ok && !string.IsNullOrWhiteSpace(playback!.StreamUrl))
                    ok = await ProbeStreamAsync(playback.StreamUrl, cts.Token).ConfigureAwait(false);
            }
            else if (item.IsMaccms || AnimeCatalogService.TryParseMaccmsUrl(item.Url, out _, out _))
            {
                ok = await CheckMaccmsAsync(item, cts.Token).ConfigureAwait(false);
            }
            else
            {
                var streams = new AnimeStreamService();
                var playback = await streams.ResolveAsync(item, cts.Token).ConfigureAwait(false);
                ok = playback is not null && !string.IsNullOrWhiteSpace(playback.StreamUrl);
                if (ok) ok = await ProbeStreamAsync(playback!.StreamUrl, cts.Token).ConfigureAwait(false);
            }
            Remember(key, ok);
            return ok;
        }
        catch (OperationCanceledException)
        {
            // 超时：结果未知，不写入缓存也不标记不可用。
            if (cancellationToken.IsCancellationRequested) throw;
            return null;
        }
        catch
        {
            Remember(key, false);
            return false;
        }
    }

    private static bool IsBilibili(AnimeItem item)
        => item.Url.Contains("bilibili.com", StringComparison.OrdinalIgnoreCase)
           || item.Url.Contains("b23.tv", StringComparison.OrdinalIgnoreCase)
           || string.Equals(item.Source, "哔哩哔哩", StringComparison.Ordinal);

    /// <summary>MacCMS：ids 接口拿线路直链 → 依次探测（m3u8 优先，最多试 4 条线路的首集）。</summary>
    private static async Task<bool> CheckMaccmsAsync(AnimeItem item, CancellationToken ct)
    {
        var apiBase = item.ApiBase;
        var vodId = item.VodId;
        if (string.IsNullOrWhiteSpace(apiBase) || string.IsNullOrWhiteSpace(vodId))
        {
            if (!AnimeCatalogService.TryParseMaccmsUrl(item.Url, out apiBase, out vodId)) return false;
        }
        var detailUrl = apiBase.Contains('?', StringComparison.Ordinal)
            ? apiBase.TrimEnd('&') + "&ac=videolist&ids=" + Uri.EscapeDataString(vodId)
            : apiBase.TrimEnd('/') + "/?ac=videolist&ids=" + Uri.EscapeDataString(vodId);
        using var request = new HttpRequestMessage(HttpMethod.Get, detailUrl);
        request.Headers.Accept.ParseAdd("application/json, text/plain, */*");
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return false;
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array) return false;
        var node = list.EnumerateArray().FirstOrDefault();
        if (node.ValueKind != JsonValueKind.Object) return false;

        var froms = JsonString(node, "vod_play_from").Split("$$$", StringSplitOptions.None);
        var lines = JsonString(node, "vod_play_url").Split("$$$", StringSplitOptions.None);
        var candidates = new List<string>();
        var mp4Candidates = new List<string>();
        for (var i = 0; i < lines.Length; i++)
        {
            string? first = null;
            foreach (var episode in lines[i].Split('#', StringSplitOptions.RemoveEmptyEntries))
            {
                var sep = episode.LastIndexOf('$');
                var url = (sep >= 0 ? episode[(sep + 1)..] : episode).Trim();
                if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase) &&
                    Regex.IsMatch(url, @"\.(?:m3u8|mp4)(?:\?|$)", RegexOptions.IgnoreCase))
                {
                    first = url;
                    break;
                }
            }
            if (first is null) continue;
            if (first.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)) candidates.Add(first);
            else mp4Candidates.Add(first);
        }
        candidates.AddRange(mp4Candidates);
        if (candidates.Count == 0) return false;

        var tried = 0;
        foreach (var url in candidates)
        {
            if (tried++ >= 4) break;
            try
            {
                if (await ProbeStreamAsync(url, ct).ConfigureAwait(false)) return true;
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested) throw;
            }
            catch
            {
                // 单条线路失败继续试下一条。
            }
        }
        return false;
    }

    /// <summary>真实探测一个视频地址是否可播。m3u8 必须能取到 #EXTM3U；mp4 必须 200/206 且有数据。</summary>
    public static async Task<bool> ProbeStreamAsync(string url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(7));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Range", "bytes=0-4095");
            request.Headers.TryAddWithoutValidation("Accept", "*/*");
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            var code = (int)response.StatusCode;
            if (code != 200 && code != 206) return false;

            var isHls = url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)
                        || (response.Content.Headers.ContentType?.MediaType?.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) ?? false);
            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            var buffer = new byte[1024];
            var read = await stream.ReadAsync(buffer, 0, buffer.Length, cts.Token).ConfigureAwait(false);
            if (read <= 0) return false;
            if (isHls)
            {
                var head = Encoding.UTF8.GetString(buffer, 0, read);
                return head.Contains("#EXTM3U", StringComparison.OrdinalIgnoreCase);
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            return mediaType.StartsWith("video", StringComparison.OrdinalIgnoreCase)
                   || mediaType.Contains("octet-stream", StringComparison.OrdinalIgnoreCase)
                   || read > 0;
        }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested) throw;
            return false;
        }
        catch
        {
            return false;
        }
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
}