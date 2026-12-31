using Microsoft.Win32.SafeHandles;
using MikoMiko.Models;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;

namespace MikoMiko.Services;

/// <summary>GitHub Releases 应用内更新检查与安装包下载。</summary>
public static class UpdateService
{
    private static readonly HttpClient Http = CreateClient();
    private static readonly HttpClient PageHttp = CreatePageClient();
    private static readonly HttpClient DownloadHttp = CreateDownloadClient();

    public enum CheckStatus
    {
        UpToDate,
        Available,
        Failed,
    }

    public sealed record CheckResult(CheckStatus Status, UpdateInfo? Info);

    public sealed record UpdateInfo(
        Version Version,
        string Tag,
        string Title,
        string Notes,
        string PageUrl,
        string AssetName,
        string AssetUrl);

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"MikoMiko/{AppInfo.Version}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static HttpClient CreatePageClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) MikoMiko/{AppInfo.Version}");
        client.DefaultRequestHeaders.Accept.ParseAdd("text/html");
        return client;
    }

    public static async Task<CheckResult> CheckAsync(CancellationToken ct = default)
    {
        Exception? apiError = null;
        try
        {
            // /releases/latest 只返回最新的稳定版，预发布（测试版）会被过滤掉；
            // 这里改取 /releases 列表，跳过草稿，在含预发布的版本里按版本号取最新。
            var json = await Http.GetStringAsync(
                "https://api.github.com/repos/Huiusto/MikoMiko/releases?per_page=30", ct);
            var result = ParseReleaseList(json);
            if (result is not null) return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            apiError = ex;
        }

        // GitHub 未登录 API 每小时只有 60 次额度。额度耗尽、证书错误或 API 临时异常时，
        // 改读 releases 列表页的网页标签链接，仍能拿到最新 tag，不会再把失败当成已是最新版本。
        var fallback = await CheckViaReleasePageAsync(ct);
        if (fallback is not null) return fallback;

        Debug.WriteLine($"Update check failed: {apiError?.Message ?? "invalid release data"}");
        return new CheckResult(CheckStatus.Failed, null);
    }

    private static CheckResult? ParseReleaseList(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Array) return BuildResult(root);

        Version? bestVersion = null;
        JsonElement bestRelease = default;
        foreach (var release in root.EnumerateArray())
        {
            if (release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True)
            {
                continue;
            }

            var tag = release.TryGetProperty("tag_name", out var tagElement)
                ? tagElement.GetString() ?? string.Empty
                : string.Empty;
            if (!TryParseVersion(tag, out var version)) continue;

            if (bestVersion is null || version > bestVersion)
            {
                bestVersion = version;
                bestRelease = release;
            }
        }

        return bestVersion is null ? null : BuildResult(bestRelease);
    }

    private static CheckResult? BuildResult(JsonElement root)
    {
        if (root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True)
        {
            return new CheckResult(CheckStatus.UpToDate, null);
        }

        var tag = root.TryGetProperty("tag_name", out var tagElement)
            ? tagElement.GetString() ?? string.Empty
            : string.Empty;
        if (!TryParseVersion(tag, out var version)) return null;
        if (version <= Version.Parse(AppInfo.Version))
        {
            return new CheckResult(CheckStatus.UpToDate, null);
        }

        var page = root.TryGetProperty("html_url", out var html)
            ? html.GetString() ?? string.Empty
            : string.Empty;
        var title = root.TryGetProperty("name", out var name) ? name.GetString() ?? tag : tag;
        var notes = root.TryGetProperty("body", out var body) ? body.GetString() ?? string.Empty : string.Empty;

        string assetName = string.Empty;
        string assetUrl = string.Empty;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var candidate = asset.TryGetProperty("name", out var assetNameElement)
                    ? assetNameElement.GetString() ?? string.Empty
                    : string.Empty;
                if (!candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                if (!candidate.Contains("Setup", StringComparison.OrdinalIgnoreCase)) continue;
                assetName = candidate;
                assetUrl = asset.TryGetProperty("browser_download_url", out var url)
                    ? url.GetString() ?? string.Empty
                    : string.Empty;
                break;
            }
        }

        return new CheckResult(CheckStatus.Available,
            new UpdateInfo(version, tag, title, notes, page, assetName, assetUrl));
    }

    private static async Task<CheckResult?> CheckViaReleasePageAsync(CancellationToken ct)
    {
        try
        {
            using var response = await PageHttp.GetAsync(
                $"{AppInfo.RepositoryUrl}/releases", HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) return null;

            var html = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            // /releases/latest 跳转同样会跳过预发布；直接解析列表页 HTML 里的 tag 链接，
            // 在所有非草稿版本里取版本号最高的一个（含预发布）。
            Version? bestVersion = null;
            string? bestTag = null;
            foreach (Match match in Regex.Matches(html, "/releases/tag/([^\"#?\\s]+)"))
            {
                var tag = Uri.UnescapeDataString(match.Groups[1].Value);
                if (!TryParseVersion(tag, out var version)) continue;
                if (bestVersion is null || version > bestVersion)
                {
                    bestVersion = version;
                    bestTag = tag;
                }
            }

            if (bestVersion is null || bestTag is null) return null;
            if (bestVersion <= Version.Parse(AppInfo.Version))
            {
                return new CheckResult(CheckStatus.UpToDate, null);
            }

            // 资产名沿用 tag 里的版本写法（如 v1.0.00 → MikoMiko-Setup-1.0.00.exe），不能用 Version.ToString() 会丢尾零变成 1.0.0。
            var tagVersion = bestTag.TrimStart('v', 'V');
            var assetName = $"MikoMiko-Setup-{tagVersion}.exe";
            var pageUrl = $"{AppInfo.RepositoryUrl}/releases/tag/{bestTag}";
            var assetUrl = $"{AppInfo.RepositoryUrl}/releases/download/{bestTag}/{assetName}";
            return new CheckResult(CheckStatus.Available,
                new UpdateInfo(bestVersion, bestTag, $"MikoMiko {tagVersion}", string.Empty, pageUrl, assetName, assetUrl));
        }
        catch
        {
            return null;
        }
    }

    private static bool TryParseVersion(string tag, out Version version)
    {
        version = new Version(0, 0);
        if (string.IsNullOrWhiteSpace(tag)) return false;

        var normalized = tag.Trim().TrimStart('v', 'V');
        var dash = normalized.IndexOf('-');
        if (dash >= 0) normalized = normalized[..dash];
        var plus = normalized.IndexOf('+');
        if (plus >= 0) normalized = normalized[..plus];
        normalized = normalized.Trim().Trim('.', ' ');

        if (Version.TryParse(normalized, out var parsed) && parsed is not null)
        {
            version = parsed;
            return true;
        }
        return false;
    }

    // ============================================================ 安装包下载

    /// <summary>整包下载专用：不设整体超时（大安装包会超过默认 15 秒），并按线程池上限放开并发。</summary>
    private static HttpClient CreateDownloadClient()
    {
        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 16,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"MikoMiko/{AppInfo.Version}");
        return client;
    }

    private const int ProbeBytes = 512 * 1024;
    private const int ChunkWorkers = 6;
    private const int DownloadBuffer = 256 * 1024;

    /// <summary>GitHub 直连在国内经常被限速到几乎不动，按序补几条公共加速线路。</summary>
    private static readonly string[] MirrorPrefixes =
    {
        "https://ghfast.top/",
        "https://gh-proxy.com/",
        "https://ghproxy.net/",
        "https://gh.llkk.cc/",
        "https://github.moeyy.xyz/",
    };

    private sealed record Source(string Url, bool SupportsRange, long Size, double Speed);

    private static List<string> BuildSources(string assetUrl)
    {
        var list = new List<string> { assetUrl };
        if (assetUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var prefix in MirrorPrefixes) list.Add(prefix + assetUrl);
        }
        return list;
    }

    /// <summary>拉前 512KB 试一下：能不能用、支不支持分段、大概多快。</summary>
    private static async Task<Source?> ProbeAsync(string url, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(0, ProbeBytes - 1);
            var watch = Stopwatch.StartNew();
            using var response = await DownloadHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            var ranged = response.StatusCode == HttpStatusCode.PartialContent;
            var size = ranged
                ? response.Content.Headers.ContentRange?.Length ?? -1
                : response.Content.Headers.ContentLength ?? -1;

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var buffer = new byte[64 * 1024];
            long got = 0;
            while (got < ProbeBytes)
            {
                var want = (int)Math.Min(buffer.Length, ProbeBytes - got);
                var read = await stream.ReadAsync(buffer.AsMemory(0, want), timeout.Token).ConfigureAwait(false);
                if (read <= 0) break;
                got += read;
            }
            watch.Stop();

            if (got < 64 * 1024) return null;
            var speed = got / Math.Max(0.05, watch.Elapsed.TotalSeconds);
            return new Source(url, ranged, size, speed);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<List<Source>> ProbeAllAsync(List<string> urls, CancellationToken ct)
    {
        var results = await Task.WhenAll(urls.Select(url => ProbeAsync(url, ct))).ConfigureAwait(false);
        return results.Where(item => item is not null)
            .Select(item => item!)
            .OrderByDescending(item => item.Speed)
            .ToList();
    }

    /// <summary>下载安装包到临时目录，返回本地路径。</summary>
    public static async Task<string?> DownloadAsync(UpdateInfo info, IProgress<double>? progress = null,
        CancellationToken ct = default, IProgress<(long Done, long Total)>? detail = null)
    {
        if (string.IsNullOrWhiteSpace(info.AssetUrl)) return null;

        var directory = Path.Combine(Path.GetTempPath(), "MikoMikoUpdate");
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, info.AssetName);
        var part = file + ".part";

        try
        {
            var sources = await ProbeAllAsync(BuildSources(info.AssetUrl), ct).ConfigureAwait(false);
            foreach (var source in sources)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var size = await DownloadFromAsync(source, part, progress, detail, ct).ConfigureAwait(false);
                    if (size > 0 && IsInstaller(part, size))
                    {
                        if (File.Exists(file)) File.Delete(file);
                        File.Move(part, file);
                        progress?.Report(1);
                        return file;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Update download failed on {source.Url}: {ex.Message}");
                }
            }
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            try { if (File.Exists(part)) File.Delete(part); } catch { }
        }
    }

    private static async Task<long> DownloadFromAsync(Source source, string path,
        IProgress<double>? progress, IProgress<(long Done, long Total)>? detail, CancellationToken ct)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }

        // 线路不支持分段（或不知道总长）时退回单流下载，但仍然用 1MB 缓冲和无限超时。
        if (!source.SupportsRange || source.Size <= 0)
        {
            using var response = await DownloadHttp.GetAsync(source.Url, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? -1;
            await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None,
                DownloadBuffer, FileOptions.Asynchronous);
            var buffer = new byte[DownloadBuffer];
            var report = CreateReporter(progress, total, detail);
            long readTotal = 0;
            while (true)
            {
                var read = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read <= 0) break;
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                readTotal += read;
                report(readTotal);
            }
            return readTotal;
        }

        // 分段落盘：6 条连接各拉一段，单连接被限速时也能吃满带宽。
        var size = source.Size;
        var chunkSize = Math.Max(4L * 1024 * 1024, (size + ChunkWorkers - 1) / ChunkWorkers);
        using var handle = File.OpenHandle(path, FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.None);
        RandomAccess.SetLength(handle, size);

        var counter = new long[1];
        var report2 = CreateReporter(progress, size, detail);
        Action<long> onBytes = count =>
        {
            var done = Interlocked.Add(ref counter[0], count);
            report2(done);
        };

        var tasks = new List<Task>();
        for (long start = 0; start < size; start += chunkSize)
        {
            var from = start;
            var to = Math.Min(size - 1, start + chunkSize - 1);
            tasks.Add(Task.Run(() => DownloadRangeAsync(source.Url, handle, from, to, onBytes, ct), ct));
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);
        return size;
    }

    private static async Task DownloadRangeAsync(string url, SafeFileHandle handle, long from, long to,
        Action<long> onBytes, CancellationToken ct)
    {
        var position = from;
        var attempts = 0;
        var buffer = new byte[DownloadBuffer];

        while (position <= to)
        {
            var before = position;
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stall.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Range = new RangeHeaderValue(position, to);
                using var response = await DownloadHttp
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.PartialContent)
                    throw new IOException("range not supported");

                await using var stream = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
                while (position <= to)
                {
                    var want = (int)Math.Min(buffer.Length, to - position + 1);
                    var read = await stream.ReadAsync(buffer.AsMemory(0, want), stall.Token).ConfigureAwait(false);
                    if (read <= 0) break;
                    RandomAccess.Write(handle, buffer.AsSpan(0, read), position);
                    position += read;
                    onBytes(read);
                    // 有数据就重置停滞计时，慢但不停时不会被误判为断线。
                    stall.CancelAfter(TimeSpan.FromSeconds(30));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 断线、限流、超时都在这里兜：同一段最多重试 4 次，从断点继续。
            }

            if (position <= to)
            {
                var progressed = position > before;
                if (!progressed) attempts++;
                if (attempts >= 4) throw new IOException("download stalled");
                await Task.Delay(TimeSpan.FromMilliseconds(progressed ? 200 : 700 * attempts), ct)
                    .ConfigureAwait(false);
            }
        }
    }

    private static Action<long> CreateReporter(IProgress<double>? progress, long total,
        IProgress<(long Done, long Total)>? detail = null)
    {
        if (progress is null && detail is null) return _ => { };
        var watch = Stopwatch.StartNew();
        var lastReport = -1.0;
        return done =>
        {
            var elapsed = watch.Elapsed.TotalSeconds;
            if (done < total && elapsed - lastReport < 0.1) return;
            lastReport = elapsed;
            progress.Report(total > 0 ? Math.Clamp(done / (double)total, 0, 1) : 0);
        };
    }

    private static bool IsInstaller(string path, long expectedSize)
    {
        try
        {
            if (new FileInfo(path).Length != expectedSize) return false;
            using var stream = File.OpenRead(path);
            var header = new byte[2];
            if (stream.Read(header, 0, 2) != 2) return false;
            return header[0] == (byte)'M' && header[1] == (byte)'Z';
        }
        catch
        {
            return false;
        }
    }

    public static bool RunInstaller(string path)
    {
        try
        {
            // 静默安装到当前运行目录，安装完成后由 NSIS 重新启动新版本。
            // /D= 必须是最后一个参数，且不能加引号（NSIS 会读取原始命令行）。
            var target = AppInfo.InstallDirectory.TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                Arguments = $"/S /D={target}",
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(path) ?? string.Empty,
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>手动或启动时检查；发现新版本时弹出应用内更新窗口。</summary>
    public static async Task<CheckResult> PromptIfAvailableAsync(Window? owner, AppSettings settings, bool manual,
        CancellationToken ct = default)
    {
        var result = await CheckAsync(ct);
        var info = result.Info;
        if (result.Status != CheckStatus.Available || info is null)
        {
            return result;
        }

        // 用户点过「取消」则忽略该版本；手动检查时不忽略，方便重新查看
        if (!manual && string.Equals(settings.IgnoredUpdateVersion, info.Tag, StringComparison.OrdinalIgnoreCase))
        {
            return result;
        }

        var window = new Views.UpdateWindow(info, settings) { Owner = owner };
        window.ShowDialog();
        return result;
    }
}
