using System.IO;

namespace MikoMiko.Services;

/// <summary>
/// 缓存自动清理：软件运行期间每 10 分钟自动清理一次缓存（视频缓存、启动页壁纸、WebView2 网页缓存、
/// 图片缓存与临时文件），启动后约 15 秒先跑一次、之后按固定周期持续运行，不依赖任何页面是否打开。
/// 只清理「最近一段时间没有改动过」的文件，正在使用的文件被系统占用时直接跳过，不会删坏正在用的内容。
/// </summary>
public static class CacheJanitor
{
    /// <summary>自动清理周期：每 10 分钟。</summary>
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    /// <summary>启动后首次清理的延迟：启动即开始计时，15 秒后先清一次历史缓存。</summary>
    private static readonly TimeSpan FirstRunDelay = TimeSpan.FromSeconds(15);

    /// <summary>静默期：只清理最近 20 分钟内没有改动过的缓存文件，避免删除正在写入 / 正在播放的文件。</summary>
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromMinutes(20);

    private static Timer? _timer;
    private static int _running;
    private static DateTime _startedAt = DateTime.Now;

    /// <summary>最近一次自动清理完成的时间。</summary>
    public static DateTime? LastRunAt { get; private set; }

    /// <summary>最近一次自动清理删除的文件数。</summary>
    public static int LastDeletedFiles { get; private set; }

    /// <summary>最近一次自动清理释放的字节数。</summary>
    public static long LastFreedBytes { get; private set; }

    /// <summary>每完成一次自动清理（含删除 0 个文件的情况）触发一次，供设置页刷新显示。</summary>
    public static event Action? Completed;

    /// <summary>启动期间清理计时器（应用启动时调用一次，重复调用无副作用）。</summary>
    public static void Start()
    {
        if (_timer is not null) return;
        _startedAt = DateTime.Now;
        // 启动即计时：FirstRunDelay 后跑第一次，此后每 Interval 一次；系统休眠唤醒后由下一次周期继续。
        _timer = new Timer(_ => Cleanup(), null, FirstRunDelay, Interval);
    }

    /// <summary>执行一次清理并记录结果（并发调用时后到的直接返回）。</summary>
    public static void Cleanup()
    {
        if (Interlocked.Exchange(ref _running, 1) == 1) return;
        var deleted = 0;
        long freed = 0;
        try
        {
            var root = SettingsService.CacheDirectory;
            if (Directory.Exists(root))
            {
                // 静默期从「应用启动时间」与「当前时间往前 20 分钟」里取更早的那个，
                // 保证刚启动时不会把本次会话正在写入的缓存当成旧文件删掉。
                var quietCutoff = DateTime.Now - QuietPeriod;
                if (_startedAt < quietCutoff) quietCutoff = _startedAt;

                foreach (var file in EnumerateFilesSafe(root))
                {
                    try
                    {
                        var info = new FileInfo(file);
                        if (!info.Exists) continue;
                        if (info.LastWriteTime > quietCutoff) continue;
                        if (!IsCleanable(root, file)) continue;
                        var size = info.Length;
                        info.Delete();
                        deleted++;
                        freed += size;
                    }
                    catch
                    {
                        // 文件正在使用 / 无权限：跳过，绝不影响软件正常运行。
                    }
                }
            }
        }
        catch
        {
            // 清理失败不影响主流程。
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }

        LastRunAt = DateTime.Now;
        LastDeletedFiles = deleted;
        LastFreedBytes = freed;
        WriteLog(deleted, freed);
        try { Completed?.Invoke(); } catch { }
    }

    /// <summary>缓存目录下哪些文件属于「可清理的缓存」。</summary>
    private static bool IsCleanable(string root, string path)
    {
        string relative;
        try { relative = Path.GetRelativePath(root, path); }
        catch { return false; }
        var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var ext = Path.GetExtension(path).ToLowerInvariant();

        // 已安装的追番/影视模块与其它非缓存内容永不清理。
        if (parts.Length > 1 && parts[0].Equals("modules", StringComparison.OrdinalIgnoreCase)) return false;

        // 临时 / 下载残留文件随时可删。
        if (ext is ".tmp" or ".part" or ".crdownload" or ".download") return true;

        // 缓存的 JSON 状态（启动器 UI 状态、追番可用性等）保留，避免把用户状态一起清掉。
        if (ext == ".json") return false;

        // WebView2 用户数据目录：只清真正的缓存子目录，登录态 / Cookie 所在的 Default 其它文件不动。
        if (parts.Length > 1 && parts[0].StartsWith("webview", StringComparison.OrdinalIgnoreCase))
        {
            var inner = string.Join('/', parts, 1, parts.Length - 1).ToLowerInvariant();
            return inner.Contains("cache") || inner.Contains("service worker") || inner.Contains("blob_storage");
        }

        // 其余缓存（video / launch-bg / 图片等）整体可清。
        return true;
    }

    /// <summary>遍历缓存目录，遇到无权限的子目录直接跳过而不是抛异常中断整轮清理。</summary>
    private static IEnumerable<string> EnumerateFilesSafe(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            string[] files;
            string[] dirs;
            try
            {
                files = Directory.GetFiles(dir);
                dirs = Directory.GetDirectories(dir);
            }
            catch
            {
                continue;
            }

            foreach (var file in files) yield return file;
            foreach (var child in dirs) stack.Push(child);
        }
    }

    /// <summary>把每次自动清理写进数据目录的 cache-janitor.log，便于核对清理周期与清理量。</summary>
    private static void WriteLog(int deleted, long freed)
    {
        try
        {
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} auto-clean interval=10min deleted={deleted} freed={freed}B" +
                       Environment.NewLine;
            File.AppendAllText(Path.Combine(SettingsService.DataDirectory, "cache-janitor.log"), line);
        }
        catch
        {
            // 日志写不进去不影响清理本身。
        }
    }
}