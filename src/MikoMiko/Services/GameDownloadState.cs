using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;

namespace MikoMiko.Services;

/// <summary>本地已存在文件的可恢复状态判定结果。</summary>
public enum ResumeKind
{
    /// <summary>没有任何残留，从头下载。</summary>
    Missing,
    /// <summary>临时分块文件不完整，按 Range 续传。</summary>
    Partial,
    /// <summary>临时文件已完整且校验通过，直接转正。</summary>
    PartValid,
    /// <summary>正式文件已完整且校验通过，跳过不重下。</summary>
    FinalValid,
    /// <summary>残留损坏 / 长度异常，需要删除后重下。</summary>
    Corrupt,
}

public sealed record ResumeCheck(ResumeKind Kind, long ExistingBytes, string Reason);

/// <summary>单个文件在下载状态文件里的记录。</summary>
public sealed class DownloadStateEntry
{
    public long Size { get; set; }
    public string Md5 { get; set; } = "";
    public bool Done { get; set; }
    public long PartSize { get; set; }
    /// <summary>已写入并按清单 MD5 校验通过的分块数量（从文件头开始的连续前缀）。</summary>
    public int DoneChunks { get; set; }
    public List<string> ChunksDone { get; set; } = new();
}

/// <summary>某款游戏的下载断点状态（按游戏 key 持久化到数据目录 download-state）。</summary>
public sealed class DownloadStateFile
{
    public string GameKey { get; set; } = "";
    public string Version { get; set; } = "";
    /// <summary>本次下载任务的安装目录；重新进入时据此自动定位上次未完成的目录。</summary>
    public string TargetDir { get; set; } = "";
    public string Language { get; set; } = "";
    /// <summary>install / update / predownload。</summary>
    public string Mode { get; set; } = "";
    public long TotalBytes { get; set; }
    public long TotalInstallBytes { get; set; }
    public long DoneBytes { get; set; }
    public long InstallDoneBytes { get; set; }
    public bool Completed { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public Dictionary<string, DownloadStateEntry> Files { get; set; } = new();
}

/// <summary>未完成下载任务的摘要，供启动页 / 安装弹窗判断“继续安装”。</summary>
public sealed class PendingTaskInfo
{
    public string GameKey { get; init; } = "";
    public string Version { get; init; } = "";
    public string TargetDir { get; init; } = "";
    public string Language { get; init; } = "";
    public string Mode { get; init; } = "";
    public long TotalBytes { get; init; }
    public long TotalInstallBytes { get; init; }
    public long DoneBytes { get; init; }
    public long InstallDoneBytes { get; init; }
    public int FilesDone { get; init; }
    public int FilesTotal { get; init; }
    public DateTime UpdatedUtc { get; init; }
}

/// <summary>
/// 下载断点状态持久化 + 本地文件校验，供安装（分块 / 散文件）、预下载等所有下载入口共用。
/// 状态文件写到数据目录下的 download-state/&lt;gameKey&gt;.json，原子替换、及时落盘；
/// 校验以服务端清单给出的大小 / MD5 为准，损坏或不完整的残留会被剔除后重下。
/// 状态文件只是“进度展示与快速定位”的辅助，真正的恢复依据永远是本地文件 + 服务端清单校验。
/// </summary>
public static class GameDownloadState
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, DownloadStateFile> Cache = new();
    private static readonly Dictionary<string, long> LastSaveTicks = new();
    private static readonly Dictionary<string, bool> Dirty = new();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };
    /// <summary>下载过程中进度落盘的最小间隔：及时 flush，又不至于每个分块都重写整份状态。</summary>
    private const long ProgressSaveIntervalMs = 400;

    public static string StateDir => Path.Combine(SettingsService.DataDirectory, "download-state");

    private static string StatePath(string gameKey) =>
        Path.Combine(StateDir, $"{SafeKey(gameKey)}.json");

    public static DownloadStateFile Load(string gameKey)
    {
        lock (Gate)
        {
            if (Cache.TryGetValue(gameKey, out var cached)) return cached;
            var file = new DownloadStateFile { GameKey = gameKey };
            try
            {
                var path = StatePath(gameKey);
                if (File.Exists(path))
                {
                    var json = File.ReadAllText(path);
                    var loaded = JsonSerializer.Deserialize<DownloadStateFile>(json, JsonOpts);
                    if (loaded is not null)
                    {
                        loaded.GameKey = string.IsNullOrEmpty(loaded.GameKey) ? gameKey : loaded.GameKey;
                        loaded.Files ??= new Dictionary<string, DownloadStateEntry>();
                        file = loaded;
                    }
                }
            }
            catch
            {
                // 状态文件损坏按空处理，不阻断下载。
            }
            Cache[gameKey] = file;
            return file;
        }
    }

    /// <summary>原子落盘：先写 .tmp 再 Move 覆盖，避免中途断电留下半截 JSON。</summary>
    public static void Save(string gameKey, DownloadStateFile file)
    {
        lock (Gate)
        {
            Cache[gameKey] = file;
            SaveLocked(gameKey, file);
        }
    }

    private static void SaveLocked(string gameKey, DownloadStateFile file)
    {
        file.UpdatedUtc = DateTime.UtcNow;
        Dirty[gameKey] = false;
        LastSaveTicks[gameKey] = Environment.TickCount64;
        try
        {
            Directory.CreateDirectory(StateDir);
            var path = StatePath(gameKey);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(file, JsonOpts));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // 落盘失败不阻断下载流程。
        }
    }

    /// <summary>节流落盘：距上次写盘不足 300ms 时只记脏标记，等下一次或 Flush 时补写。</summary>
    private static void SaveThrottledLocked(string gameKey, DownloadStateFile file)
    {
        var now = Environment.TickCount64;
        Dirty[gameKey] = true;
        if (LastSaveTicks.TryGetValue(gameKey, out var last) && now - last < ProgressSaveIntervalMs) return;
        SaveLocked(gameKey, file);
    }

    /// <summary>把当前 gameKey 的脏进度立即落盘（取消 / 异常 / 退出时调用）。</summary>
    public static void Flush(string gameKey)
    {
        lock (Gate)
        {
            if (Dirty.TryGetValue(gameKey, out var dirty) && dirty && Cache.TryGetValue(gameKey, out var file))
                SaveLocked(gameKey, file);
        }
    }

    /// <summary>进程退出前把所有游戏的脏进度立即落盘。</summary>
    public static void FlushAll()
    {
        lock (Gate)
        {
            foreach (var (key, file) in Cache)
            {
                if (Dirty.TryGetValue(key, out var dirty) && dirty)
                    SaveLocked(key, file);
            }
        }
    }

    // ---------------- 下载任务（断点续传） ----------------

    /// <summary>
    /// 开始 / 继续一次安装任务：把目标目录、清单版本、语言、模式写入状态文件。
    /// 目录或清单版本变化时视为新任务，清空旧的完成文件清单；同一目录同一版本则保留断点记录。
    /// </summary>
    public static DownloadStateFile BeginTask(
        string gameKey, string version, string targetDir, string language, string mode)
    {
        lock (Gate)
        {
            var file = Load(gameKey);
            var sameTask =
                string.Equals(file.TargetDir, targetDir, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(file.Version, version, StringComparison.Ordinal);
            if (!sameTask)
            {
                file.Files.Clear();
                file.DoneBytes = 0;
                file.InstallDoneBytes = 0;
            }
            file.Version = version;
            file.TargetDir = targetDir;
            file.Language = language;
            file.Mode = mode;
            file.Completed = false;
            SaveLocked(gameKey, file);
            return file;
        }
    }

    /// <summary>累计进度落盘（下载页进度条 / 已下载大小 / 退出再进时的“继续安装 x%”）。</summary>
    public static void RecordProgress(
        string gameKey, long doneBytes, long installDoneBytes, long totalBytes, long totalInstallBytes)
    {
        lock (Gate)
        {
            var file = Load(gameKey);
            file.DoneBytes = Math.Max(0, doneBytes);
            file.InstallDoneBytes = Math.Max(0, installDoneBytes);
            if (totalBytes > 0) file.TotalBytes = totalBytes;
            if (totalInstallBytes > 0) file.TotalInstallBytes = totalInstallBytes;
            file.Completed = false;
            // 内存里的进度立即更新，落盘按 400ms 节流；Flush / 下一次 RecordProgress 会补写。
            SaveThrottledLocked(gameKey, file);
        }
    }

    /// <summary>立即把当前进度写入磁盘（开始任务时调用，避免 400ms 节流窗口内被杀导致状态文件还是空的）。</summary>
    public static void PersistProgress(
        string gameKey, long doneBytes, long installDoneBytes, long totalBytes, long totalInstallBytes)
    {
        lock (Gate)
        {
            var file = Load(gameKey);
            file.DoneBytes = Math.Max(0, doneBytes);
            file.InstallDoneBytes = Math.Max(0, installDoneBytes);
            if (totalBytes > 0) file.TotalBytes = totalBytes;
            if (totalInstallBytes > 0) file.TotalInstallBytes = totalInstallBytes;
            file.Completed = false;
            SaveLocked(gameKey, file);
        }
    }

    /// <summary>记录某个未完成文件已写入（并已按分块 MD5 校验）的字节数与分块数。</summary>
    public static void MarkChunkPart(
        string gameKey, string rel, long size, string md5, long partSize, int doneChunks)
    {
        lock (Gate)
        {
            var file = Load(gameKey);
            if (!file.Files.TryGetValue(rel, out var entry))
            {
                entry = new DownloadStateEntry();
                file.Files[rel] = entry;
            }
            else if (entry.Done)
            {
                return;
            }
            entry.Size = size;
            entry.Md5 = md5 ?? "";
            entry.Done = false;
            entry.PartSize = partSize;
            entry.DoneChunks = doneChunks;
            // 每个分块写完立即落盘：进程被强制结束（任务管理器 / 断电 / 崩溃）时状态文件里也保留了已写进度，
            // 重启后 GetUnfinishedTask 才能识别出未完成任务并显示「继续安装 x%」。
            SaveLocked(gameKey, file);
        }
    }

    /// <summary>整个安装任务完成：状态标为已完成（不再作为“继续安装”提示）。</summary>
    public static void CompleteTask(string gameKey)
    {
        lock (Gate)
        {
            var file = Load(gameKey);
            file.Completed = true;
            if (file.TotalBytes > 0) file.DoneBytes = file.TotalBytes;
            if (file.TotalInstallBytes > 0) file.InstallDoneBytes = file.TotalInstallBytes;
            SaveLocked(gameKey, file);
        }
    }

    /// <summary>
    /// 读取某款游戏尚未完成的安装任务（目标目录仍在、且确实有已下载内容）。
    /// 没有未完成任务时返回 null。
    /// </summary>
    public static PendingTaskInfo? GetUnfinishedTask(string gameKey)
    {
        DownloadStateFile file;
        lock (Gate) file = Load(gameKey);
        if (file.Completed) return null;
        if (string.IsNullOrWhiteSpace(file.TargetDir) || !Directory.Exists(file.TargetDir)) return null;
        if (file.DoneBytes <= 0 && file.InstallDoneBytes <= 0 && file.Files.Count == 0) return null;
        int done = 0, total = 0;
        lock (Gate)
        {
            foreach (var kv in file.Files)
            {
                total++;
                if (kv.Value.Done) done++;
            }
        }
        return new PendingTaskInfo
        {
            GameKey = gameKey,
            Version = file.Version,
            TargetDir = file.TargetDir,
            Language = file.Language,
            Mode = file.Mode,
            TotalBytes = file.TotalBytes,
            TotalInstallBytes = file.TotalInstallBytes,
            DoneBytes = file.DoneBytes,
            InstallDoneBytes = file.InstallDoneBytes,
            FilesDone = done,
            FilesTotal = total,
            UpdatedUtc = file.UpdatedUtc,
        };
    }

    // 注意：散文件 / 分块文件是 8 路并行下载的，状态字典的读写必须在同一把锁里完成，
    // 否则并发写 Dictionary 会破坏内部结构。三个 Mark* 全部在 Gate 内修改并立即落盘。

    public static void MarkDone(string gameKey, string rel, long size, string md5)
    {
        lock (Gate)
        {
            var file = Load(gameKey);
            file.Files[rel] = new DownloadStateEntry { Size = size, Md5 = md5, Done = true, PartSize = 0 };
            SaveLocked(gameKey, file);
        }
    }

    public static void MarkPart(string gameKey, string rel, long size, string md5, long partSize)
    {
        lock (Gate)
        {
            var file = Load(gameKey);
            file.Files[rel] = new DownloadStateEntry
            {
                Size = size,
                Md5 = md5,
                Done = false,
                PartSize = partSize,
            };
            SaveLocked(gameKey, file);
        }
    }

    public static void RemoveEntry(string gameKey, string rel)
    {
        lock (Gate)
        {
            var file = Load(gameKey);
            if (file.Files.Remove(rel)) SaveLocked(gameKey, file);
        }
    }

    /// <summary>删除状态文件与内存缓存（用户点「清除」、或切换安装目录时使用）。</summary>
    public static void Clear(string gameKey)
    {
        lock (Gate)
        {
            Cache.Remove(gameKey);
            Dirty.Remove(gameKey);
            LastSaveTicks.Remove(gameKey);
            try { File.Delete(StatePath(gameKey)); } catch { }
        }
    }

    /// <summary>
    /// 校验散文件 / 整包的正式文件与临时分块文件，决定是跳过、转正、断点续传还是重下。
    /// expectedMd5 为空时只比对大小（部分官方清单不带 MD5）。
    /// </summary>
    public static async Task<ResumeCheck> CheckLooseFileAsync(
        string finalPath, string partPath, long expectedSize, string expectedMd5, CancellationToken ct)
    {
        if (File.Exists(finalPath))
        {
            if (await SizeAndMd5MatchAsync(finalPath, expectedSize, expectedMd5, ct).ConfigureAwait(false))
            {
                // 正式文件已完整：清理可能残留的旧 .part。
                try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                return new ResumeCheck(ResumeKind.FinalValid, expectedSize, "本地文件完整");
            }
            try { File.Delete(finalPath); } catch { }
        }

        if (File.Exists(partPath))
        {
            var len = new FileInfo(partPath).Length;
            if (len == expectedSize)
            {
                if (string.IsNullOrEmpty(expectedMd5) ||
                    await Md5MatchesAsync(partPath, expectedMd5, ct).ConfigureAwait(false))
                    return new ResumeCheck(ResumeKind.PartValid, len, "临时文件完整，直接转正");
                try { File.Delete(partPath); } catch { }
                return new ResumeCheck(ResumeKind.Corrupt, 0, "临时文件校验失败，重新下载");
            }
            if (len < expectedSize)
                return new ResumeCheck(ResumeKind.Partial, len, "断点续传");
            try { File.Delete(partPath); } catch { }
            return new ResumeCheck(ResumeKind.Corrupt, 0, "临时文件长度异常，重新下载");
        }

        return new ResumeCheck(ResumeKind.Missing, 0, "新下载");
    }

    public static async Task<bool> SizeAndMd5MatchAsync(
        string path, long expectedSize, string expectedMd5, CancellationToken ct)
    {
        var info = new FileInfo(path);
        if (info.Length != expectedSize) return false;
        if (string.IsNullOrEmpty(expectedMd5)) return true;
        return await Md5MatchesAsync(path, expectedMd5, ct).ConfigureAwait(false);
    }

    public static async Task<bool> Md5MatchesAsync(string path, string expectedMd5, CancellationToken ct)
    {
        await using var fs = File.OpenRead(path);
        var hash = await MD5.HashDataAsync(fs, ct).ConfigureAwait(false);
        var actual = Convert.ToHexString(hash).ToLowerInvariant();
        return actual.Equals(expectedMd5, StringComparison.OrdinalIgnoreCase);
    }

    public static string ComputeMd5(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(MD5.HashData(fs)).ToLowerInvariant();
    }

    private static string SafeKey(string key) =>
        string.Concat((key ?? "").Select(c => char.IsLetterOrDigit(c) ? c : '_'));
}