using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MikoMiko.Services;

/// <summary>追番/影视下载任务状态。</summary>
public enum AnimeDownloadStatus
{
    Pending,
    Waiting,
    Downloading,
    Completed,
    Skipped,
    Failed,
    Cancelled,
}

/// <summary>
/// 一集的下载任务：选择界面勾选、下载进度 / 状态、失败原因都由本对象承载。
/// 目录、命名、续传、校验规则集中在 <see cref="AnimeDownloadService"/>。
/// </summary>
public sealed class AnimeDownloadTask : ObservableObject
{
    public AnimeEpisode Episode { get; }
    public AnimeSource Source { get; }
    public AnimeItem? CatalogItem { get; }
    public string ShowTitle { get; }
    /// <summary>集数序号（从 1 开始，与选集顺序对应）。</summary>
    public int OrderIndex { get; }
    /// <summary>中文集名，如「第十一集」。</summary>
    public string EpisodeLabel { get; }
    public string TargetPath { get; set; } = string.Empty;

    private bool _isSelected;
    /// <summary>选择界面是否勾选。</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    private AnimeDownloadStatus _status;
    public AnimeDownloadStatus Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    private double _progress;
    /// <summary>进度 0..100。</summary>
    public double Progress
    {
        get => _progress;
        set => SetProperty(ref _progress, value);
    }

    private string _statusText = string.Empty;
    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    private string? _error;
    public string? Error
    {
        get => _error;
        set => SetProperty(ref _error, value);
    }

    public CancellationTokenSource Cts { get; } = new();

    public AnimeDownloadTask(AnimeEpisode episode, AnimeSource source, AnimeItem? catalogItem,
        string showTitle, int orderIndex, string episodeLabel)
    {
        Episode = episode;
        Source = source;
        CatalogItem = catalogItem;
        ShowTitle = showTitle;
        OrderIndex = orderIndex;
        EpisodeLabel = episodeLabel;
    }
}

/// <summary>
/// 追番/影视剧集下载服务：
/// · 保存位置复用设置里的「下载位置」（<see cref="AppSettings.DownloadPath"/>，空则用 <see cref="AppInfo.DefaultDownloadDirectory"/>）；
/// · 目录：&lt;下载位置&gt;\&lt;剧名&gt;\；文件名：「第X集」+ 实际格式扩展名；
/// · HLS（m3u8）解析主播放列表 / 多码率选最高码率，分片依次下载并合并为单个 .ts；
/// · 直链 .mp4/.ts 用 .part 临时文件 + HTTP Range 断点续传；完成后校验长度，不完整则判失败；
/// · 并发数复用设置里的下载线程数（1~3），支持取消 / 暂停。
/// </summary>
public sealed class AnimeDownloadService
{
    private static readonly HttpClient Http = CreateClient();
    private readonly SemaphoreSlim _gate;
    private readonly AnimeStreamService _streams = new();
    private readonly BilibiliAnimeService _bilibili = new();

    public AnimeDownloadService()
    {
        var threads = Math.Clamp(App.SettingsService.Current.DownloadThreads, 1, 3);
        _gate = new SemaphoreSlim(threads);
    }

    /// <summary>下载根目录：复用设置里的下载位置，空则回落到默认下载目录。</summary>
    public static string ResolveRootDirectory() => DownloadService.ResolveDirectory(App.SettingsService.Current);

    /// <summary>该剧独立文件夹：&lt;根目录&gt;\&lt;剧名&gt;\。</summary>
    public string ResolveShowDirectory(string showTitle)
    {
        var root = ResolveRootDirectory();
        var dir = Path.Combine(root, Sanitize(showTitle));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>开始下载所选任务；并发受信号量限制，单集失败不阻断其他集。</summary>
    public async Task StartAsync(IReadOnlyList<AnimeDownloadTask> tasks, AnimePlayback context, bool overwrite)
    {
        var jobs = tasks.Where(t => t.IsSelected).ToList();
        if (jobs.Count == 0) return;

        await Task.WhenAll(jobs.Select(async task =>
        {
            try
            {
                await _gate.WaitAsync(task.Cts.Token).ConfigureAwait(false);
                try
                {
                    await DownloadOneAsync(task, context, overwrite, task.Cts.Token).ConfigureAwait(false);
                }
                finally
                {
                    _gate.Release();
                }
            }
            catch (OperationCanceledException)
            {
                task.Status = AnimeDownloadStatus.Cancelled;
                task.StatusText = "已取消";
            }
            catch (Exception ex)
            {
                task.Status = AnimeDownloadStatus.Failed;
                task.Error = ex.Message;
                task.StatusText = $"失败：{ex.Message}";
            }
        }));
    }

    private async Task DownloadOneAsync(AnimeDownloadTask task, AnimePlayback context, bool overwrite, CancellationToken ct)
    {
        task.Status = AnimeDownloadStatus.Waiting;
        task.StatusText = "排队中…";

        var details = context.Details;
        var playback = context.IsBilibili
            ? await _bilibili.ResolveEpisodeAsync(context, task.Episode, ct).ConfigureAwait(false)
            : await _streams.ResolveEpisodeAsync(details!, task.Source, task.Episode, task.CatalogItem!, ct).ConfigureAwait(false);

        if (playback is null || string.IsNullOrWhiteSpace(playback.StreamUrl))
        {
            task.Status = AnimeDownloadStatus.Failed;
            task.Error = "未解析到可播放的视频地址";
            task.StatusText = "失败：未解析到视频地址";
            return;
        }

        var streamUrl = playback.StreamUrl;
        var referer = string.IsNullOrWhiteSpace(playback.Referer) ? context.Referer : playback.Referer;
        var isHls = streamUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);
        var ext = isHls ? ".ts" : GuessExtension(streamUrl);
        var dir = Path.GetDirectoryName(task.TargetPath)!;
        var finalPath = Path.Combine(dir, task.EpisodeLabel + ext);
        task.TargetPath = finalPath;

        // 已存在（同集数任意扩展名）：校验长度，完整则按「跳过 / 覆盖」处理；残留 .part 不视为完整文件。
        var existing = Directory.EnumerateFiles(dir, task.EpisodeLabel + ".*")
            .FirstOrDefault(f => !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(existing) && new FileInfo(existing).Length > 0)
        {
            if (!overwrite)
            {
                task.Status = AnimeDownloadStatus.Skipped;
                task.Progress = 100;
                task.StatusText = "已存在，跳过";
                return;
            }

            File.Delete(existing);
        }

        task.Status = AnimeDownloadStatus.Downloading;
        task.StatusText = "下载中…";

        if (isHls)
        {
            await DownloadHlsAsync(streamUrl, finalPath, referer, task, ct).ConfigureAwait(false);
        }
        else
        {
            await DownloadDirectAsync(streamUrl, finalPath, referer, task, ct).ConfigureAwait(false);
        }

        // 有效性校验：非空文件；HLS 合并后的 .ts 至少应包含一段分片数据。
        if (!File.Exists(finalPath) || new FileInfo(finalPath).Length <= 0)
        {
            task.Status = AnimeDownloadStatus.Failed;
            task.Error = "文件不完整（长度为 0）";
            task.StatusText = "失败：文件不完整";
            return;
        }

        task.Status = AnimeDownloadStatus.Completed;
        task.Progress = 100;
        task.StatusText = "已完成";
    }

    /// <summary>直链下载：.part 临时文件 + Range 断点续传，支持失败后继续未完成部分。</summary>
    private async Task DownloadDirectAsync(string url, string finalPath, string? referer,
        AnimeDownloadTask task, CancellationToken ct)
    {
        var partPath = finalPath + ".part";
        var existing = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (existing > 0)
            request.Headers.Range = new RangeHeaderValue(existing, null);
        if (!string.IsNullOrWhiteSpace(referer))
            request.Headers.Referrer = new Uri(referer);

        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode && response.StatusCode != System.Net.HttpStatusCode.PartialContent)
            throw new InvalidOperationException($"服务器返回 {response.StatusCode}");

        var total = response.Content.Headers.ContentLength.HasValue
            ? existing + response.Content.Headers.ContentLength.Value
            : 0;
        var resumed = response.StatusCode == System.Net.HttpStatusCode.PartialContent && existing > 0;

        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var output = new FileStream(partPath, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write);

        var buffer = new byte[81920];
        var copied = existing;
        int read;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            copied += read;
            if (total > 0)
                task.Progress = Math.Clamp(copied * 100.0 / total, 0, 99);
            ct.ThrowIfCancellationRequested();
        }

        await output.FlushAsync(ct).ConfigureAwait(false);
        if (total > 0 && copied < total)
            throw new InvalidOperationException($"文件不完整（已 {copied}/{total} 字节）");

        if (File.Exists(finalPath)) File.Delete(finalPath);
        File.Move(partPath, finalPath);
    }

    /// <summary>HLS：解析播放列表（主列表选最高码率），分片依次下载并按字节合并为单个 .ts。</summary>
    private async Task DownloadHlsAsync(string m3u8Url, string finalPath, string? referer,
        AnimeDownloadTask task, CancellationToken ct)
    {
        var playlist = await FetchTextAsync(m3u8Url, referer, ct).ConfigureAwait(false);

        // 主播放列表：选出 BANDWIDTH 最高的码率变体，再拉媒体播放列表。
        if (playlist.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
        {
            var variant = PickBestVariant(playlist, m3u8Url);
            if (string.IsNullOrWhiteSpace(variant)) throw new InvalidOperationException("未找到可用的码率线路");
            m3u8Url = variant;
            playlist = await FetchTextAsync(m3u8Url, referer, ct).ConfigureAwait(false);
        }

        var segments = ParseSegments(playlist, m3u8Url);
        if (segments.Count == 0) throw new InvalidOperationException("解析不到视频分片");

        var partPath = finalPath + ".part";
        await using var merged = new FileStream(partPath, FileMode.Create, FileAccess.Write);

        for (var i = 0; i < segments.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var segmentUrl = segments[i];
            using var request = new HttpRequestMessage(HttpMethod.Get, segmentUrl);
            if (!string.IsNullOrWhiteSpace(referer))
                request.Headers.Referrer = new Uri(referer);

            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"分片 {i + 1} 返回 {response.StatusCode}");

            await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await input.CopyToAsync(merged, ct).ConfigureAwait(false);
            task.Progress = Math.Clamp((i + 1) * 100.0 / segments.Count, 0, 99);
        }

        await merged.FlushAsync(ct).ConfigureAwait(false);
        if (File.Exists(finalPath)) File.Delete(finalPath);
        File.Move(partPath, finalPath);
    }

    private static async Task<string> FetchTextAsync(string url, string? referer, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(referer)) request.Headers.Referrer = new Uri(referer);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    /// <summary>主播放列表：按 BANDWIDTH 从高到低选第一条变体。</summary>
    private static string? PickBestVariant(string playlist, string baseUrl)
    {
        var lines = playlist.Split('\n');
        string? best = null;
        long bestBandwidth = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            if (!lines[i].Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase)) continue;
            var bwMatch = Regex.Match(lines[i], @"BANDWIDTH\s*=\s*(\d+)", RegexOptions.IgnoreCase);
            var bw = bwMatch.Success ? long.Parse(bwMatch.Groups[1].Value) : 0;
            var urlLine = lines.Skip(i + 1).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l) && !l.StartsWith("#"));
            if (string.IsNullOrWhiteSpace(urlLine)) continue;
            if (bw > bestBandwidth)
            {
                bestBandwidth = bw;
                best = ResolveUrl(baseUrl, urlLine.Trim());
            }
        }
        return best;
    }

    /// <summary>媒体播放列表：提取分片地址（跳过标签行与注释），相对路径补全为绝对地址。</summary>
    private static List<string> ParseSegments(string playlist, string baseUrl)
    {
        var result = new List<string>();
        foreach (var raw in playlist.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            result.Add(ResolveUrl(baseUrl, line));
        }
        return result;
    }

    private static string ResolveUrl(string baseUrl, string relative)
    {
        if (Uri.TryCreate(relative, UriKind.Absolute, out var absolute)) return absolute.ToString();
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri)) return relative;
        return new Uri(baseUri, relative).ToString();
    }

    private static string GuessExtension(string url)
    {
        var clean = url.Split('?')[0].ToLowerInvariant();
        if (clean.EndsWith(".mp4")) return ".mp4";
        if (clean.EndsWith(".ts")) return ".ts";
        if (clean.EndsWith(".m4s")) return ".m4s";
        return ".mp4";
    }

    private static readonly char[] Digits = { '零', '一', '二', '三', '四', '五', '六', '七', '八', '九' };
    private static readonly string[] Units = { "", "十", "百", "千" };

    /// <summary>中文数字集号：1→一，11→十一，20→二十，101→一百零一。</summary>
    public static string ChineseNumeral(int n)
    {
        if (n <= 0) return n.ToString();
        var digits = Digits;
        var units = Units;
        var s = n.ToString();
        var sb = new StringBuilder();
        var len = s.Length;
        var zeroPending = false;
        for (var i = 0; i < len; i++)
        {
            var d = s[i] - '0';
            var unitPow = len - i - 1;
            if (d == 0)
            {
                zeroPending = true;
                continue;
            }
            if (zeroPending && sb.Length > 0) sb.Append(digits[0]);
            sb.Append(digits[d]);
            sb.Append(units[unitPow]);
            zeroPending = false;
        }
        // 口语习惯：11~19 说「十一」而不是「一十一」。
        if (sb.Length >= 2 && sb[0] == digits[1] && sb[1] == units[1][0]) sb.Remove(0, 1);
        return sb.ToString();
    }

    /// <summary>文件名 / 标题非法字符替换为下划线。</summary>
    internal static string Sanitize(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = (value ?? string.Empty).Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        return new string(chars).Trim().Trim('.');
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromMinutes(15),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
        return client;
    }
}
