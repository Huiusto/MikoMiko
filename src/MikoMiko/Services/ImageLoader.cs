using System.IO;
using System.Net.Http;
using System.Windows.Media.Imaging;

namespace MikoMiko.Services;

/// <summary>图片下载与内存缓存，避免在 UI 线程同步加载网络图。</summary>
public static class ImageLoader
{
    private static readonly HttpClient Http = CreateClient();
    private static readonly Dictionary<string, BitmapImage> Cache = new();
    private static readonly Dictionary<string, Task<BitmapImage?>> Pending = new();
    private static readonly object Gate = new();

    private static HttpClient CreateClient()
    {
        // 不吃系统代理残留（Clash 等会让图床连接长时间挂着），并限制并发在 10 个以内：
        // 角色页一次要拉几十张图鉴图标，图床并发太高反而集体超时。
        var handler = new System.Net.Http.SocketsHttpHandler
        {
            UseProxy = false,
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36");
        // 不携带固定 Referer：追番站的图床会拒绝来自米游社域名的外链请求。
        return client;
    }

    private static readonly SemaphoreSlim NetworkGate = new(10, 10);

    public static Task<BitmapImage?> LoadAsync(string url, string? referer = null)
        => LoadCore(url, referer, priority: false);

    /// <summary>
    /// 插队加载：不排队等 NetworkGate，用于角色详情页的大立绘。
    /// 百科词条一次要下几十张原图，会把并发位占满，大立绘排在后面就几十秒都上不了屏。
    /// </summary>
    public static Task<BitmapImage?> LoadPriorityAsync(string url, string? referer = null)
        => LoadCore(url, referer, priority: true);

    private static Task<BitmapImage?> LoadCore(string url, string? referer, bool priority)
    {
        if (string.IsNullOrWhiteSpace(url)) return Task.FromResult<BitmapImage?>(null);

        var key = string.IsNullOrWhiteSpace(referer) ? url : $"{url}|{referer}";
        lock (Gate)
        {
            if (Cache.TryGetValue(key, out var cached)) return Task.FromResult<BitmapImage?>(cached);
            if (Pending.TryGetValue(key, out var running) && !priority) return running;
            if (priority && Pending.TryGetValue(key, out var queued))
            {
                // 已经在队里但不一定抢得到图位：再开一条插队请求，谁先成就谁用。
                return Task.Run(() => DownloadAsync(url, key, referer, priority: true));
            }

            var task = Task.Run(() => DownloadAsync(url, key, referer, priority));
            Pending[key] = task;
            return task;
        }
    }

    private static async Task<BitmapImage?> DownloadAsync(string url, string key, string? referer, bool priority = false)
    {
        Trace($"START {url}");
        try
        {
            var persist = PersistPath(url);
            byte[]? bytes = null;

            // 1.1.60：角色图标的图床（Enka / 米游社图鉴）落到磁盘缓存，重启后不用重新下载，
            // 由运行期每 1 小时的缓存清理统一回收。
            if (persist is not null && File.Exists(persist))
            {
                try
                {
                    var info = new FileInfo(persist);
                    if (DateTime.UtcNow - info.LastWriteTimeUtc < TimeSpan.FromHours(24))
                    {
                        bytes = await File.ReadAllBytesAsync(persist).ConfigureAwait(false);
                    }
                }
                catch
                {
                    bytes = null;
                }
            }

            if (bytes is null)
            {
                var gated = !priority;
                if (gated) await NetworkGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    for (var attempt = 0; attempt < 2 && bytes is null; attempt++)
                    {
                        try
                        {
                            if (!string.IsNullOrWhiteSpace(referer))
                            {
                                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                                request.Headers.Referrer = new Uri(referer);
                                using var response = await Http.SendAsync(request).ConfigureAwait(false);
                                if (response.IsSuccessStatusCode)
                                    bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                            }
                            else
                            {
                                bytes = await Http.GetByteArrayAsync(url).ConfigureAwait(false);
                            }
                        }
                        catch (Exception ex) when (attempt == 0)
                        {
                            Trace($"RETRY {ex.GetType().Name}: {ex.Message} {url}");
                        }
                    }
                }
                finally
                {
                    if (gated) NetworkGate.Release();
                }
            }

            if (persist is not null && bytes.Length > 0)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(persist)!);
                    await File.WriteAllBytesAsync(persist, bytes).ConfigureAwait(false);
                }
                catch
                {
                    // 写缓存失败不影响显示
                }
            }

            var image = Create(bytes, 900);
            if (image is not null)
            {
                lock (Gate)
                {
                    Cache[key] = image;
                }
            }

            Trace($"OK {bytes.Length}B {url}");
            return image;
        }
        catch (Exception ex)
        {
            Trace($"ERR {ex.GetType().Name}: {ex.Message} {url}");
            return null;
        }
        finally
        {
            lock (Gate)
            {
                Pending.Remove(key);
            }
        }
    }

    private static bool TraceEnabled { get; } =
        string.Equals(Environment.GetEnvironmentVariable("MIKOMIKO_TRACE"), "1", StringComparison.Ordinal);

    private static void Trace(string message)
    {
        if (!TraceEnabled) return;
        try
        {
            File.AppendAllText(
                Path.Combine(Path.GetTempPath(), "img-trace.txt"),
                $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
            // 追踪失败不影响图片加载
        }
    }

    /// <summary>哪些图床的图片需要落盘缓存（角色 / 武器 / 圣遗物图标）。</summary>
    private static string? PersistPath(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var persistHost = url.Contains("enka.network", StringComparison.OrdinalIgnoreCase)
                          || url.Contains("yatta.moe", StringComparison.OrdinalIgnoreCase)
                          || url.Contains("upload-bbs.mihoyo.com", StringComparison.OrdinalIgnoreCase);
        if (!persistHost) return null;

        try
        {
            var hash = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(
                System.Text.Encoding.UTF8.GetBytes(url))).ToLowerInvariant();
            return Path.Combine(SettingsService.CacheDirectory, "img-cache", hash + ".png");
        }
        catch
        {
            return null;
        }
    }

    private static BitmapImage? Create(byte[] bytes, int decodeWidth)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.DecodePixelWidth = decodeWidth;
            bmp.StreamSource = stream;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
