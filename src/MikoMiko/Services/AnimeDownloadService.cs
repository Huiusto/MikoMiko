using System.Collections.Concurrent;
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
/// 一集的下载任务：选择界面勾选、集名 / 大小、下载进度 / 状态、失败原因都由本对象承载。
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
    /// <summary>原始集名（「正片」「第01话」「PV」等），没有原始名称时回落为「第X集」。</summary>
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

    private string _sizeText = "大小未知";
    /// <summary>选集大小文案，如「856 MB」「约 856 MB」「大小未知」。</summary>
    public string SizeText
    {
        get => _sizeText;
        private set => SetProperty(ref _sizeText, value);
    }

    /// <summary>已知（或估算）的字节数；0 表示未知。</summary>
    public long EstimatedBytes { get; private set; }

    /// <summary>大小是否为估算值（HLS 分片抽样）。</summary>
    public bool IsSizeEstimated { get; private set; }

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

    /// <summary>写入大小（未知时传 0）。</summary>
    public void SetSize(long bytes, bool estimated)
    {
        EstimatedBytes = bytes > 0 ? bytes : 0;
        IsSizeEstimated = estimated && bytes > 0;
        SizeText = bytes > 0
            ? (IsSizeEstimated ? "约 " + FormatMegabytes(bytes) : FormatMegabytes(bytes))
            : "大小未知";
    }

    /// <summary>字节数转 MB 文案（统一用 MB，保留一位小数）。</summary>
    public static string FormatMegabytes(long bytes)
    {
        var mb = bytes / 1048576.0;
        if (mb >= 1000) return $"{mb:0} MB";
        if (mb >= 100) return $"{mb:0.0} MB";
        return $"{mb:0.0} MB";
    }
}

/// <summary>
/// 追番/影视剧集下载服务：
/// · 保存位置复用设置里的「下载位置」（<see cref="AppSettings.DownloadPath"/>，空则用 <see cref="AppInfo.DefaultDownloadDirectory"/>）；
/// · 目录：&lt;下载位置&gt;\&lt;剧名&gt;\；文件名保留站点原始集名（「正片」「第01话」「PV」），未命名才用「第X集」；
/// · HLS（m3u8）解析主播放列表 / 多码率选最高码率，分片依次下载并合并为单个 .ts；
/// · 直链 .mp4/.ts 用 .part 临时文件 + HTTP Range 断点续传；写入完成后先关闭句柄再原子改名到目标文件；
/// · 目标文件被占用时自动重试，仍失败给出中文提示，不再抛出英文占用异常；
/// · 并发数复用设置里的下载线程数（1~3），支持取消 / 暂停。
/// </summary>
public sealed class AnimeDownloadService
{
    private static readonly HttpClient Http = CreateClient();

    /// <summary>同一目标文件的下载串行化：避免同名选集并发写同一个 .part / 目标文件。</summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PathLocks =
        new(StringComparer.OrdinalIgnoreCase);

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

    /// <summary>
    /// 按线路生成下载任务：集名保留站点原始名称，同名（多见于站点把每集都写成「正片」）
    /// 才退回「第X集」，仍冲突再追加序号。
    /// </summary>
    public static List<AnimeDownloadTask> CreateTasks(AnimeSource source, AnimeItem? catalogItem,
        string showTitle, string showDir)
    {
        var tasks = new List<AnimeDownloadTask>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var episodes = source.Episodes;
        for (var i = 0; i < episodes.Count; i++)
        {
            var ep = episodes[i];
            var order = ep.Order > 0 ? ep.Order : i + 1;
            var label = BuildEpisodeLabel(ep, order, used);
            used.Add(label);
            tasks.Add(new AnimeDownloadTask(ep, source, catalogItem, showTitle, order, label)
            {
                TargetPath = Path.Combine(showDir, label + ".mp4"),
                IsSelected = true,
            });
        }
        return tasks;
    }

    /// <summary>集名规则：有原始名称就用原始名称（正片 / 第01话 / PV / 预告），没有才用「第X集」。</summary>
    public static string BuildEpisodeLabel(AnimeEpisode episode, int order, ISet<string> used)
    {
        var fallback = $"第{ChineseNumeral(order)}集";
        var raw = NormalizeEpisodeName(episode.Name);
        var generic = raw.Length == 0 || raw is "播放" or "立即播放" or "在线播放" or "高清" or "无名称";
        var candidate = Sanitize(generic ? fallback : raw);
        if (candidate.Length == 0) candidate = fallback;

        if (used is null || !used.Contains(candidate)) return candidate;
        if (!used.Contains(fallback)) return fallback;

        var n = 2;
        var alt = $"{fallback} ({n})";
        while (used.Contains(alt))
        {
            n++;
            alt = $"{fallback} ({n})";
        }
        return alt;
    }

    /// <summary>去掉集名里的多余空格（「第 1 集」→「第1集」），过长截断。</summary>
    private static string NormalizeEpisodeName(string? name)
    {
        var value = (name ?? string.Empty).Trim();
        if (value.Length == 0) return string.Empty;
        value = Regex.Replace(value, @"第\s*([0-9]+)\s*([集话回期])", "第$1$2");
        value = Regex.Replace(value, @"\s{2,}", " ");
        return value.Trim();
    }

    /// <summary>
    /// 探测每集大小用于选集弹窗展示（MB）：直链读 Content-Length / Content-Range，
    /// HLS 抽样分片大小后按分片数估算；拿不到就显示「大小未知」，不阻塞下载。
    /// </summary>
    public async Task ProbeSizesAsync(IReadOnlyList<AnimeDownloadTask> tasks, AnimePlayback context, CancellationToken ct)
    {
        var probeGate = new SemaphoreSlim(4);
        foreach (var task in tasks) task.SetSize(0, false);

        await Task.WhenAll(tasks.Select(async task =>
        {
            try
            {
                await probeGate.WaitAsync(ct);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    var playback = await ResolvePlaybackAsync(task, context, ct);
                    if (playback is null || string.IsNullOrWhiteSpace(playback.StreamUrl))
                    {
                        task.SetSize(0, false);
                        return;
                    }

                    var referer = string.IsNullOrWhiteSpace(playback.Referer) ? context.Referer : playback.Referer;
                    if (playback.StreamUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
                        await ProbeHlsSizeAsync(playback.StreamUrl, referer, task, ct);
                    else
                        task.SetSize(await GetRemoteLengthAsync(playback.StreamUrl, referer, ct), false);
                }
                finally
                {
                    probeGate.Release();
                }
            }
            catch (Exception ex)
            {
                task.SetSize(0, false);
            }
        }));
    }

    /// <summary>HLS 大小估算：抽 3 个分片取平均字节数，乘以分片总数。</summary>
    private async Task ProbeHlsSizeAsync(string m3u8Url, string? referer, AnimeDownloadTask task, CancellationToken ct)
    {
        var playlist = await FetchTextAsync(m3u8Url, referer, ct);
        if (playlist.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
        {
            var variant = PickBestVariant(playlist, m3u8Url);
            if (string.IsNullOrWhiteSpace(variant)) return;
            m3u8Url = variant;
            playlist = await FetchTextAsync(m3u8Url, referer, ct);
        }

        var segments = ParseSegments(playlist, m3u8Url);
        if (segments.Count == 0) return;

        var sampleIndexes = new[] { 0, segments.Count / 2, segments.Count - 1 }
            .Distinct()
            .Where(i => i >= 0 && i < segments.Count)
            .ToList();
        long sum = 0;
        var counted = 0;
        foreach (var index in sampleIndexes)
        {
            var length = await GetRemoteLengthAsync(segments[index], referer, ct);
            if (length <= 0) continue;
            sum += length;
            counted++;
        }
        if (counted == 0) return;
        task.SetSize((long)(sum / (double)counted * segments.Count), true);
    }

    /// <summary>读远端文件大小：先 HEAD，取不到再用 Range 0-0 读 Content-Range。</summary>
    private static async Task<long> GetRemoteLengthAsync(string url, string? referer, CancellationToken ct)
    {
        try
        {
            using var head = new HttpRequestMessage(HttpMethod.Head, url);
            if (!string.IsNullOrWhiteSpace(referer)) head.Headers.Referrer = new Uri(referer);
            using var response = await Http.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var length = response.Content.Headers.ContentLength ?? 0;
                if (length > 0) return length;
            }
        }
        catch
        {
            // 探测失败不报错，继续用 Range 试一次
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(0, 0);
            if (!string.IsNullOrWhiteSpace(referer)) request.Headers.Referrer = new Uri(referer);
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.Content.Headers.ContentRange?.Length is long total && total > 0) return total;
            if (response.IsSuccessStatusCode)
            {
                var length = response.Content.Headers.ContentLength ?? 0;
                if (length > 0) return length;
            }
        }
        catch
        {
            // 忽略：大小未知
        }
        return 0;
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
                var message = DescribeFailure(ex);
                task.Status = AnimeDownloadStatus.Failed;
                task.Error = message;
                task.StatusText = $"失败：{message}";
            }
        }));
    }

    /// <summary>把异常翻译成用户能看懂的中文提示，不再暴露英文系统原文。</summary>
    public static string DescribeFailure(Exception ex)
    {
        switch (ex)
        {
            case TaskCanceledException:
                return "下载超时或已取消，请稍后重试";
            case OperationCanceledException:
                return "已取消";
            case UnauthorizedAccessException:
                return "没有写入权限，请更换下载位置或在设置里重新选择目录";
            case IOException io when IsSharingViolation(io):
                return "目标文件正被其他程序占用（可能正在播放或被资源管理器预览），请关闭占用后重试";
            case IOException io:
                return $"写入文件失败：{io.Message}";
            case HttpRequestException:
                return "网络请求失败，请检查网络或稍后重试";
            default:
                return ex.Message;
        }
    }

    /// <summary>是否为「文件被其他进程占用」类错误（中英文系统消息都覆盖）。</summary>
    private static bool IsSharingViolation(IOException ex)
    {
        var code = ex.HResult & 0xFFFF;
        if (code is 32 or 33) return true; // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION
        var message = ex.Message ?? string.Empty;
        return message.Contains("being used by another process", StringComparison.OrdinalIgnoreCase)
            || message.Contains("正由另一进程使用", StringComparison.Ordinal)
            || message.Contains("另一个程序", StringComparison.Ordinal)
            || message.Contains("被占用", StringComparison.Ordinal);
    }

    private async Task<AnimePlayback?> ResolvePlaybackAsync(AnimeDownloadTask task, AnimePlayback context, CancellationToken ct)
    {
        var details = context.Details;
        if (context.IsBilibili)
            return await _bilibili.ResolveEpisodeAsync(context, task.Episode, ct).ConfigureAwait(false);
        if (details is null || task.CatalogItem is null) return null;
        return await _streams.ResolveEpisodeAsync(details, task.Source, task.Episode, task.CatalogItem, ct)
            .ConfigureAwait(false);
    }

    private async Task DownloadOneAsync(AnimeDownloadTask task, AnimePlayback context, bool overwrite, CancellationToken ct)
    {
        task.Status = AnimeDownloadStatus.Waiting;
        task.StatusText = "排队中…";

        var playback = await ResolvePlaybackAsync(task, context, ct).ConfigureAwait(false);
        if (playback is null || string.IsNullOrWhiteSpace(playback.StreamUrl))
        {
            task.Status = AnimeDownloadStatus.Failed;
            task.Error = "未解析到视频地址";
            task.StatusText = "失败：未解析到视频地址";
            return;
        }

        var streamUrl = playback.StreamUrl;
        var referer = string.IsNullOrWhiteSpace(playback.Referer) ? context.Referer : playback.Referer;
        var isHls = streamUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);
        var ext = isHls ? ".ts" : GuessExtension(streamUrl);
        var dir = Path.GetDirectoryName(task.TargetPath) ?? ResolveShowDirectory(task.ShowTitle);
        Directory.CreateDirectory(dir);
        var finalPath = Path.Combine(dir, task.EpisodeLabel + ext);
        task.TargetPath = finalPath;

        // 同一目标文件只允许一个下载任务写入（重复点「下载」或同名选集时不会互相占用）。
        var pathLock = PathLocks.GetOrAdd(finalPath, _ => new SemaphoreSlim(1, 1));
        await pathLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 已存在（同集名任意扩展名）：完整则按「跳过 / 覆盖」处理；残留 .part 不视为完整文件。
            var existing = FindExistingFile(dir, task.EpisodeLabel);
            if (!string.IsNullOrWhiteSpace(existing) && new FileInfo(existing).Length > 0 && !overwrite)
            {
                task.Status = AnimeDownloadStatus.Skipped;
                task.Progress = 100;
                task.SetSize(new FileInfo(existing).Length, false);
                task.StatusText = "已存在，跳过";
                return;
            }

            task.Status = AnimeDownloadStatus.Downloading;
            task.StatusText = "下载中…";

            if (isHls)
                await DownloadHlsAsync(streamUrl, finalPath, referer, task, ct).ConfigureAwait(false);
            else
                await DownloadDirectAsync(streamUrl, finalPath, referer, task, ct).ConfigureAwait(false);

            // 有效性校验：非空文件；HLS 合并后的 .ts 至少应包含一段分片数据。
            if (!File.Exists(finalPath) || new FileInfo(finalPath).Length <= 0)
            {
                task.Status = AnimeDownloadStatus.Failed;
                task.Error = "文件不完整（长度为 0）";
                task.StatusText = "失败：文件不完整";
                return;
            }

            task.SetSize(new FileInfo(finalPath).Length, false);
            task.Status = AnimeDownloadStatus.Completed;
            task.Progress = 100;
            task.StatusText = "已完成";
        }
        finally
        {
            pathLock.Release();
        }
    }

    /// <summary>查找同名已完成文件（排除 .part 临时文件与探测用的 0 字节文件）。</summary>
    private static string? FindExistingFile(string dir, string label)
    {
        try
        {
            return Directory.EnumerateFiles(dir, label + ".*")
                .FirstOrDefault(f => !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>直链下载：.part 临时文件 + Range 断点续传；写完关闭句柄后再原子改名。</summary>
    private async Task DownloadDirectAsync(string url, string finalPath, string? referer,
        AnimeDownloadTask task, CancellationToken ct)
    {
        var partPath = finalPath + ".part";
        long existing;
        try
        {
            existing = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
        }
        catch
        {
            existing = 0;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (existing > 0)
            request.Headers.Range = new RangeHeaderValue(existing, null);
        if (!string.IsNullOrWhiteSpace(referer))
            request.Headers.Referrer = new Uri(referer);

        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode && response.StatusCode != System.Net.HttpStatusCode.PartialContent)
            throw new InvalidOperationException($"服务器返回 {(int)response.StatusCode}");

        var total = response.Content.Headers.ContentLength.HasValue
            ? existing + response.Content.Headers.ContentLength.Value
            : 0;
        var resumed = response.StatusCode == System.Net.HttpStatusCode.PartialContent && existing > 0;

        await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        {
            // 关键：FileStream 放在独立作用域里，改名之前一定已经释放句柄，
            // 否则 File.Move 会报「文件正由另一进程使用」。
            await using (var output = new FileStream(partPath, resumed ? FileMode.Append : FileMode.Create,
                             FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                var copied = resumed ? existing : 0;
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
            }
        }

        await MoveIntoPlaceAsync(partPath, finalPath, ct).ConfigureAwait(false);
    }

    /// <summary>HLS：解析播放列表（主列表选最高码率），分片依次下载并按字节合并为单个 .ts；整集失败自动重试一次。</summary>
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
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await DownloadSegmentsAsync(segments, partPath, referer, task, ct).ConfigureAwait(false);
                break;
            }
            catch (Exception ex) when (attempt < 2 && ex is not OperationCanceledException)
            {
                // 单次失败（网络抖动 / 分片超时）重来一次：先清掉落了一半的临时文件。
                task.StatusText = "网络波动，正在重试…";
                TryDeleteFile(partPath);
                await Task.Delay(600, ct).ConfigureAwait(false);
            }
        }

        try
        {
            await MoveIntoPlaceAsync(partPath, finalPath, ct).ConfigureAwait(false);
        }
        catch
        {
            // 改名彻底失败（目标被占用等）：清掉临时文件，避免留下半成品。
            TryDeleteFile(partPath);
            throw;
        }
    }

    /// <summary>把分片按顺序写进 .part 文件；单个分片失败重试 3 次。</summary>
    private async Task DownloadSegmentsAsync(IReadOnlyList<string> segments, string partPath, string? referer,
        AnimeDownloadTask task, CancellationToken ct)
    {
        // 同样把合并流放进独立作用域：分片合并结束、句柄释放后再改名。
        await using var merged = new FileStream(partPath, FileMode.Create, FileAccess.Write,
            FileShare.None, 81920, useAsync: true);

        for (var i = 0; i < segments.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var bytes = await FetchSegmentAsync(segments[i], referer, ct).ConfigureAwait(false);
            await merged.WriteAsync(bytes, ct).ConfigureAwait(false);
            task.Progress = Math.Clamp((i + 1) * 100.0 / segments.Count, 0, 99);
        }

        await merged.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>下载单个分片（失败重试 3 次，退避 250ms / 500ms）。</summary>
    private static async Task<byte[]> FetchSegmentAsync(string url, string? referer, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrWhiteSpace(referer))
                    request.Headers.Referrer = new Uri(referer);
                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException($"分片返回 {(int)response.StatusCode}");
                return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            }
            catch (Exception) when (attempt < 3)
            {
                await Task.Delay(250 * attempt, ct).ConfigureAwait(false);
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 忽略：删不掉就留给下次续传 / 覆盖
        }
    }

    /// <summary>
    /// 原子改名：目标文件被占用时按 150ms 递增退避重试 6 次，
    /// 仍失败则抛中文可读错误（不让英文系统消息冒到界面）。
    /// </summary>
    private static async Task MoveIntoPlaceAsync(string tempPath, string finalPath, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var dir = Path.GetDirectoryName(finalPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.Move(tempPath, finalPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var sharing = ex is UnauthorizedAccessException || IsSharingViolation((IOException)ex);
                if (attempt >= 6)
                {
                    throw new IOException(sharing
                        ? $"目标文件「{Path.GetFileName(finalPath)}」正被其他程序占用，无法保存。请关闭正在播放或预览该文件的其他程序后重试。"
                        : $"保存文件「{Path.GetFileName(finalPath)}」失败，请检查下载目录是否可写。", ex);
                }
                await Task.Delay(150 * attempt, ct).ConfigureAwait(false);
            }
        }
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