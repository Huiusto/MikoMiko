using MikoMiko.Models;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;

namespace MikoMiko.Services;

/// <summary>GitHub Releases 应用内更新检查与安装包下载。</summary>
public static class UpdateService
{
    private static readonly HttpClient Http = CreateClient();
    private static readonly HttpClient PageHttp = CreatePageClient();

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
            var json = await Http.GetStringAsync("https://api.github.com/repos/Huiusto/MikoMiko/releases/latest", ct);
            var result = ParseApiResult(json);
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
        // 改读 releases/latest 的网页跳转，仍能拿到最新 tag，不会再把失败当成已是最新版本。
        var fallback = await CheckViaReleasePageAsync(ct);
        if (fallback is not null) return fallback;

        Debug.WriteLine($"Update check failed: {apiError?.Message ?? "invalid release data"}");
        return new CheckResult(CheckStatus.Failed, null);
    }

    private static CheckResult? ParseApiResult(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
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
                $"{AppInfo.RepositoryUrl}/releases/latest", HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) return null;

            var finalUri = response.RequestMessage?.RequestUri;
            if (finalUri is null) return null;
            var path = finalUri.AbsolutePath.TrimEnd('/');
            const string marker = "/releases/tag/";
            var markerIndex = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (markerIndex < 0) return null;

            var tag = Uri.UnescapeDataString(path[(markerIndex + marker.Length)..]);
            if (string.IsNullOrWhiteSpace(tag)) return null;
            if (!TryParseVersion(tag, out var version)) return null;
            if (version <= Version.Parse(AppInfo.Version))
            {
                return new CheckResult(CheckStatus.UpToDate, null);
            }

            var assetName = $"MikoMiko-Setup-{version}.exe";
            var pageUrl = $"{AppInfo.RepositoryUrl}/releases/tag/{tag}";
            var assetUrl = $"{AppInfo.RepositoryUrl}/releases/download/{tag}/{assetName}";
            return new CheckResult(CheckStatus.Available,
                new UpdateInfo(version, tag, $"MikoMiko {version}", string.Empty, pageUrl, assetName, assetUrl));
        }
        catch
        {
            return null;
        }
    }

    private static bool TryParseVersion(string tag, out Version version)
    {
        var normalized = tag.Trim().TrimStart('v', 'V').Split('-')[0];
        if (Version.TryParse(normalized, out var parsed) && parsed is not null)
        {
            version = parsed;
            return true;
        }

        version = new Version(0, 0);
        return false;
    }

    /// <summary>下载安装包到临时目录，返回本地路径。</summary>
    public static async Task<string?> DownloadAsync(UpdateInfo info, IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.AssetUrl)) return null;
        try
        {
            var directory = Path.Combine(Path.GetTempPath(), "MikoMikoUpdate");
            Directory.CreateDirectory(directory);
            var file = Path.Combine(directory, info.AssetName);
            using var response = await Http.GetAsync(info.AssetUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? -1;
            await using var input = await response.Content.ReadAsStreamAsync(ct);
            await using var output = File.Create(file);
            var buffer = new byte[81920];
            long readTotal = 0;
            while (true)
            {
                var read = await input.ReadAsync(buffer, ct);
                if (read <= 0) break;
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                readTotal += read;
                if (total > 0) progress?.Report(Math.Clamp(readTotal / (double)total, 0, 1));
            }

            progress?.Report(1);
            return file;
        }
        catch
        {
            return null;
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
