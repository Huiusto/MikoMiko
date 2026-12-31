using System.IO;

namespace MikoMiko.Services;

/// <summary>
/// 缓存自动清理：软件运行期间每 1 小时自动执行一次与设置页「清理缓存」按钮完全相同的清理动作，
/// 把缓存目录（视频缓存、启动页壁纸、WebView2 网页缓存、图片缓存与临时文件）清空，
/// 启动后约 15 秒先跑一次、之后按固定周期持续运行，不依赖任何页面是否打开。
/// 正在使用的文件被系统占用时直接跳过，不会删坏正在用的内容。
/// </summary>
public static class CacheJanitor
{
    /// <summary>自动清理周期：每 1 小时。</summary>
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    /// <summary>启动后首次清理的延迟：启动即开始计时，15 秒后先清一次历史缓存。</summary>
    private static readonly TimeSpan FirstRunDelay = TimeSpan.FromSeconds(15);

    private static Timer? _timer;
    private static int _running;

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
        // 启动即计时：FirstRunDelay 后跑第一次，此后每 Interval 一次；系统休眠唤醒后由下一次周期继续。
        _timer = new Timer(_ => Cleanup(), null, FirstRunDelay, Interval);
    }

    /// <summary>
    /// 执行一次「清理缓存」并记录结果（并发调用时后到的直接返回）。
    /// 设置页「清理缓存」按钮与每小时自动清理共用这一份实现，动作完全一致。
    /// </summary>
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
                foreach (var file in EnumerateFilesSafe(root))
                {
                    try
                    {
                        var info = new FileInfo(file);
                        if (!info.Exists) continue;
                        // 「我的 → 角色管理」的账号数据 / 角色明细缓存不是可丢的临时文件：
                        // 清掉以后战绩接口一旦风控（1034）就没法再把角色列表补回来，所以永远保留。
                        if (IsRoleCenterCache(root, file)) continue;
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

    /// <summary>角色管理（账号数据 / 角色明细）的落盘缓存：属于数据而不是临时缓存，清理时整体跳过。</summary>
    private static bool IsRoleCenterCache(string root, string path)
    {
        string relative;
        try { relative = Path.GetRelativePath(root, path); }
        catch { return false; }
        return relative.StartsWith("role-center" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
               || relative.StartsWith("role-center-others" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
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
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} auto-clean (same as button) interval=60min deleted={deleted} freed={freed}B" +
                       Environment.NewLine;
            File.AppendAllText(Path.Combine(SettingsService.DataDirectory, "cache-janitor.log"), line);
        }
        catch
        {
            // 日志写不进去不影响清理本身。
        }
    }
}
