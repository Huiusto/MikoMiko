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
    /// <summary>临时分块文件不完整，按 Range 断点续传。</summary>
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
    public List<string> ChunksDone { get; set; } = new();
}

/// <summary>某款游戏的下载断点状态（按游戏 key 持久化到数据目录 download-state）。</summary>
public sealed class DownloadStateFile
{
    public string GameKey { get; set; } = "";
    public string Version { get; set; } = "";
    public DateTime UpdatedUtc { get; set; }
    public Dictionary<string, DownloadStateEntry> Files { get; set; } = new();
}

/// <summary>
/// 下载断点状态持久化 + 本地文件校验，供安装（散文件）、预下载等所有下载入口共用。
/// 状态文件写到数据目录下的 download-state/&lt;gameKey&gt;.json，原子替换、及时落盘；
/// 校验以服务端清单给出的大小 / MD5 为准，损坏或不完整的残留会被剔除后重下。
/// </summary>
public static class GameDownloadState
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, DownloadStateFile> Cache = new();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };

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
                    if (loaded is not null) file = loaded;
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

    /// <summary>手动清除（用户点「清除」）：删除状态文件与内存缓存。</summary>
    public static void Clear(string gameKey)
    {
        lock (Gate)
        {
            Cache.Remove(gameKey);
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
