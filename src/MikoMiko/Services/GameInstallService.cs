using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MikoMiko.Services;

/// <summary>
/// 软件内安装游戏，优先走官方 Sophon chunk 清单：
/// 直接按官方文件清单把压缩块解压写入目标文件，和官方启动器一致，不下载整包、不落临时大包。
/// 每次写入都会校验块和文件 MD5；停止时删除本次已写入的文件，可随时卸载掉半成品。
/// 只有拿不到 chunk 清单时才回退到旧散文件清单或分卷包。
/// </summary>
public static class GameInstallService
{
    private const int ParallelDownloads = 8;
    private const string JournalName = ".MikoNest-install-journal";

    /// <summary>探针/测试专用：跳过收尾的游戏主程序查找（本地镜像没有真实游戏 exe）。</summary>
    internal static bool ProbeSkipFinalCheck;

    /// <summary>探针/测试专用：替换官方 chunk 清单获取，返回本地镜像构造的构建信息；正式运行保持 null。</summary>
    internal static Func<string, string, Task<GameInstallApi.ChunkBuildInfo?>>? ProbeBuildProvider;

    private static async Task<GameInstallApi.ChunkBuildInfo?> FetchChunkBuildAsync(string gameKey, string language)
    {
        if (ProbeBuildProvider is not null)
            return await ProbeBuildProvider(gameKey, language).ConfigureAwait(false);
        return await GameInstallApi.GetChunkBuildAsync(gameKey, language).ConfigureAwait(false);
    }

    private static readonly HttpClient Http = CreateClient();

    // 更新清单 + 增量计划缓存：启动页刷新状态时后台预取，点击「更新游戏」直接复用，
    // 避免点完再等清单请求与逐文件预检计算。条目绑定清单自身版本号并带失效时间；
    // 版本变化、安装目录不一致或过期后丢弃旧计划，重新实时拉取/预检。
    private static readonly object BuildCacheGate = new();
    private static readonly TimeSpan BuildCacheTtl = TimeSpan.FromMinutes(10);

    private sealed class PreparedPlan
    {
        public List<ChunkEntry> Entries = new();
        public List<string> Folders = new();
        public List<ChunkEntry> Pending = new();
        /// <summary>预检已一致（本地完整、无需下载）的压缩块总量。</summary>
        public long RestoredDownload;
        /// <summary>预检已一致（本地完整、无需下载）的文件总大小。</summary>
        public long RestoredInstall;
        /// <summary>待下载文件的压缩块总量。</summary>
        public long PendingDownload;
        /// <summary>待下载文件的解压后总大小。</summary>
        public long PendingInstallSize;
        /// <summary>还需写入磁盘的字节数（已有 .part 的按剩余未写入部分算）。</summary>
        public long PendingInstallBytes;
        public string? SnapshotDir;
    }

    private sealed class BuildCacheEntry
    {
        public GameInstallApi.ChunkBuildInfo Build = null!;
        public string BuildVersion = "";
        public DateTime CachedUtc;
        public PreparedPlan? Plan;
    }

    private static readonly Dictionary<string, BuildCacheEntry> BuildCache = new();

    /// <summary>后台预取某款游戏的 chunk 清单，并（在已知安装目录时）解析增量计划与待下载/待安装总量；
    /// 失败静默，不阻断启动页。</summary>
    public static async Task PrefetchChunkBuildAsync(
        string gameKey, string language, string? destDir, CancellationToken token = default)
    {
        try
        {
            var build = await FetchChunkBuildAsync(gameKey, language).ConfigureAwait(false);
            if (build is null || build.Manifests.Count == 0) return;
            PreparedPlan? plan = null;
            if (!string.IsNullOrWhiteSpace(destDir) && Directory.Exists(destDir))
                plan = await PreparePlanAsync(build, destDir, true, token).ConfigureAwait(false);
            lock (BuildCacheGate)
            {
                BuildCache[gameKey] = new BuildCacheEntry
                {
                    Build = build,
                    BuildVersion = build.Version,
                    CachedUtc = DateTime.UtcNow,
                    Plan = plan,
                };
            }
        }
        catch
        {
            // 预取失败不影响启动页；点击更新时会再实时拉取、预检。
        }
    }

    private static async Task<BuildCacheEntry?> GetCachedBuildAsync(
        string gameKey, string language, CancellationToken token)
    {
        lock (BuildCacheGate)
        {
            if (BuildCache.TryGetValue(gameKey, out var cached) &&
                DateTime.UtcNow - cached.CachedUtc < BuildCacheTtl)
            {
                return cached;
            }
            BuildCache.Remove(gameKey);
        }

        var build = await FetchChunkBuildAsync(gameKey, language).ConfigureAwait(false);
        if (build is null || build.Manifests.Count == 0) return null;
        var entry = new BuildCacheEntry
        {
            Build = build,
            BuildVersion = build.Version,
            CachedUtc = DateTime.UtcNow,
            Plan = null,
        };
        lock (BuildCacheGate) BuildCache[gameKey] = entry;
        return entry;
    }

    private static HttpClient CreateClient()
    {
        var c = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true })
        {
            Timeout = TimeSpan.FromMinutes(30),
        };
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "MikoNest-Installer/0.1.28");
        return c;
    }

    public sealed record Progress(string Stage, long Done, long Total, double BytesPerSecond,
        long InstallDone = 0, long InstallTotal = 0);

    /// <summary>
    /// 可暂停的安装闸门：暂停时新的 chunk 会停在下载前，已经在下载的少量 chunk 会先完成；
    /// 恢复后从原位置继续，不取消任务，也不会触发清理。
    /// </summary>
    public sealed class PauseController
    {
        private volatile bool _paused;

        public bool IsPaused => _paused;
        public void Pause() => _paused = true;
        public void Resume() => _paused = false;

        public async Task WaitAsync(CancellationToken token)
        {
            while (_paused)
            {
                token.ThrowIfCancellationRequested();
                await Task.Delay(120, token).ConfigureAwait(false);
            }
        }
    }

    private sealed class PkgFile
    {
        public string RemoteName { get; init; } = "";
        public long Size { get; init; }
    }

    public static async Task<string> InstallAsync(
        string gameKey, string destDir, string language, IProgress<Progress>? progress, CancellationToken token,
        PauseController? pause = null, bool isUpdate = false)
    {
        var existedBefore = Directory.Exists(destDir);
        Directory.CreateDirectory(destDir);

        // 官方启动器当前使用的安装方式：getGameBranches + getBuild + Sophon chunk。
        // 优先复用启动页状态刷新时预取并缓存的清单与增量计划，点击更新后立即进入下载；
        // 缓存过期、目录/版本不一致或未命中时再实时拉取、预检。
        var cached = await GetCachedBuildAsync(gameKey, language, token).ConfigureAwait(false);
        if (cached is not null)
            return await InstallFromChunksAsync(gameKey, cached, destDir, existedBefore, language, isUpdate, progress, token, pause).ConfigureAwait(false);

        // 老接口兜底。注意 getGamePackages 的版本可能落后于当前正式版本。
        var pkg = await GameInstallApi.GetInstallPackageAsync(gameKey, language)
                  ?? throw new InvalidOperationException("官方安装清单获取失败，请检查网络后重试。");

        if (!string.IsNullOrEmpty(pkg.ResListUrl))
            return await InstallFromResListAsync(gameKey, pkg, destDir, language, existedBefore, progress, token, isUpdate).ConfigureAwait(false);

        return await InstallFromArchivesAsync(gameKey, pkg, destDir, existedBefore, progress, token).ConfigureAwait(false);
    }

    // ---------------- 官方 Sophon chunk 直装 ----------------

    private sealed class ChunkEntry
    {
        public string Rel = "";
        public long Size;
        public string Md5 = "";
        public List<SophonChunk> Chunks = new();
        public string UrlPrefix = "";
        public string UrlSuffix = "";
        public bool Compressed = true;
        /// <summary>更新预检：本地已存在且大小与 MD5 均一致，无需下载/写入。</summary>
        public bool AlreadyMatched;

        public long CompressedTotal => Chunks.Sum(c => c.CompressedSize);
    }

/// <summary>
    /// 和官方启动器一致：清单里的每个文件按 chunk 顺序下载、解压、写到目标文件对应偏移。
    /// 先写 *.miNest.part，校验完整文件 MD5 后再替换正式文件；停止时保留已校验的正式文件与 .part 供下次断点续传。
    /// 进度按整份清单累计：已校验通过的正式文件、上次写入并通过分块 MD5 校验的 .part 前缀都计入已下载，
    /// 退出进程重新进入后进度条从累计进度继续，而不是从 0 重新开始。
    /// </summary>
    private static async Task<string> InstallFromChunksAsync(
        string gameKey, BuildCacheEntry cachedEntry, string destDir, bool existedBefore, string language,
        bool isUpdate, IProgress<Progress>? progress, CancellationToken token, PauseController? pause)
    {
        var build = cachedEntry.Build;

        // 命中预取计划：复用已解析的清单、预检结果与待下载/待安装总量，直接进入下载；
        // 仅当清单版本、安装目录与预取快照一致时才复用，否则回退到实时解析 + 预检。
        // 预取阶段若算出空增量（全部命中或预检异常），不复用该空计划，进入时重新实时预检，
        // 避免把「待下载/待安装总量」一直停在 0B/0B 的假更新状态。
        PreparedPlan? cachedPlan = null;
        if (cachedEntry.Plan is not null &&
            cachedEntry.Plan.Pending.Count > 0 &&
            string.Equals(cachedEntry.Plan.SnapshotDir, destDir, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(cachedEntry.BuildVersion, build.Version, StringComparison.Ordinal))
        {
            cachedPlan = cachedEntry.Plan;
        }

        PreparedPlan plan;
        if (cachedPlan is not null)
        {
            plan = cachedPlan;
        }
        else
        {
            progress?.Report(new Progress("正在校验本地文件…", 0, 0, 0));
            long verifiedReport = 0;
            plan = await PreparePlanAsync(build, destDir, existedBefore, token, (verified, total) =>
            {
                if (verified < total && verified - Interlocked.Read(ref verifiedReport) < 8) return;
                Interlocked.Exchange(ref verifiedReport, verified);
                progress?.Report(new Progress($"正在校验本地文件… {verified}/{total}", 0, 0, 0));
            }).ConfigureAwait(false);
        }

        var folders = plan.Folders;
        var pending = plan.Pending;

        // 全新安装：进度按整份清单累计（含此前已校验通过的文件与分块）；
        // 更新：进度只按本次待更新的增量算，避免把已经装好的 100+ G 算成“已下载”。
        var cumulative = !isUpdate;
        var totalDownload = cumulative ? plan.RestoredDownload + plan.PendingDownload : plan.PendingDownload;
        var totalInstall = cumulative ? plan.RestoredInstall + plan.PendingInstallSize : plan.PendingInstallSize;
        var done = cumulative ? plan.RestoredDownload : 0L;
        var installed = cumulative ? plan.RestoredInstall : 0L;

        // 把任务（目标目录 / 清单版本 / 累计进度）写入 download-state，退出进程后据此恢复 UI 进度与目录。
        GameDownloadState.BeginTask(gameKey, build.Version, destDir, language, isUpdate ? "update" : "install");
        GameDownloadState.PersistProgress(gameKey, done, installed, totalDownload, totalInstall);
        if (totalDownload > 0)
            progress?.Report(new Progress(isUpdate ? "正在准备更新…" : "正在准备安装…",
                Math.Min(done, totalDownload), totalDownload, 0,
                Math.Min(installed, totalInstall), totalInstall));

        // 预检后本地与清单完全一致：没有需要下载/写入的增量，直接收尾，不要进入空的安装循环。
        if (pending.Count == 0)
        {
            GameDownloadState.CompleteTask(gameKey);
            progress?.Report(new Progress("已是最新版本", 0, 0, 0, 0, 0));
            WriteConfig(destDir, build.Version, build.GameBiz);
            return FinishInstall(gameKey, destDir);
        }

        foreach (var rel in folders)
            Directory.CreateDirectory(SafeFullPath(destDir, rel)!);
        // 需要写入的空间只算剩余部分：已校验的正式文件、.part 里已写好的前缀不重复计入。
        EnsureSpace(destDir, Math.Max(0, plan.PendingInstallBytes), "安装目录");

        var journal = Path.Combine(destDir, JournalName);
        // 上次异常退出留下的日记：正式文件缺失的从 .bak 还原；已写入且通过校验的新文件保留，旧备份清掉。
        RecoverChunkJournal(destDir, journal);

        var sw = Stopwatch.StartNew();
        var sync = new object();
        var journalLock = new object();
        var lastReport = 0L;

        void Report(string stage, long delta, long installDelta)
        {
            long value;
            long installValue;
            lock (sync)
            {
                done += delta;
                value = done;
            }
            Interlocked.Add(ref installed, Math.Max(0, installDelta));
            installValue = Interlocked.Read(ref installed);
            var clampedDownload = Math.Min(value, totalDownload);
            var clampedInstall = Math.Min(installValue, totalInstall);
            // 进度状态每个分块都更新（内部 400ms 节流落盘），不跟 UI 上报的 4MB 节流绑定：
            // 这样随时被结束进程，download-state 里也留着接近实时的累计进度。
            GameDownloadState.RecordProgress(gameKey, clampedDownload, clampedInstall, totalDownload, totalInstall);
            if (value - Interlocked.Read(ref lastReport) < 4 * 1024 * 1024 && value < totalDownload)
                return;
            Interlocked.Exchange(ref lastReport, value);
            var speed = sw.Elapsed.TotalSeconds > 1 ? value / sw.Elapsed.TotalSeconds : 0;
            progress?.Report(new Progress(stage, clampedDownload, totalDownload, speed, clampedInstall, totalInstall));
        }

        void Journal(string line)
        {
            lock (journalLock)
            {
                try { File.AppendAllText(journal, line + "\n", new UTF8Encoding(false)); }
                catch { }
            }
        }

        void EnsureJournal()
        {
            lock (journalLock)
            {
                try
                {
                    if (!File.Exists(journal))
                        File.WriteAllText(journal, "# MikoNest chunk install journal\n", new UTF8Encoding(false));
                }
                catch { }
            }
        }

        EnsureJournal();
        var tasks = new List<Task>(pending.Count);
        try
        {
            var gate = new SemaphoreSlim(ParallelDownloads);
            foreach (var entry in pending)
            {
                token.ThrowIfCancellationRequested();
                if (pause != null) await pause.WaitAsync(token).ConfigureAwait(false);
                await gate.WaitAsync(token).ConfigureAwait(false);
                if (pause != null)
                {
                    try { await pause.WaitAsync(token).ConfigureAwait(false); }
                    catch { gate.Release(); throw; }
                }
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var stage = $"正在写入 {Path.GetFileName(entry.Rel)}";
                        var written = await InstallOneChunkFileAsync(gameKey,
                            destDir, entry, journal, Journal, token,
                            (delta, installDelta) => Report(stage, delta, installDelta), pause).ConfigureAwait(false);
                        if (written) Journal("F " + entry.Rel);
                    }
                    finally
                    {
                        gate.Release();
                    }
                }, token));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);

            progress?.Report(new Progress("正在校验安装结果…", totalDownload, totalDownload, 0, totalInstall, totalInstall));
            WriteConfig(destDir, build.Version, build.GameBiz);
            CommitChunkJournal(destDir, journal);
            var finalDir = FinishInstall(gameKey, destDir);
            GameDownloadState.CompleteTask(gameKey);
            GameDownloadState.Flush(gameKey);
            progress?.Report(new Progress("安装完成", totalDownload, totalDownload, 0, totalInstall, totalInstall));
            return finalDir;
        }
        catch (OperationCanceledException)
        {
            try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { }
            CleanupChunkJournal(destDir, journal, existedBefore);
            GameDownloadState.Flush(gameKey);
            throw;
        }
        catch
        {
            try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { }
            CleanupChunkJournal(destDir, journal, existedBefore);
            GameDownloadState.Flush(gameKey);
            throw;
        }
    }

    /// <summary>解析清单、并行预检本地已一致文件，并算出已恢复 / 待下载 / 待写入总量。
    /// 可在启动页后台预取阶段先跑完，点击更新时直接复用结果。</summary>
    private static async Task<PreparedPlan> PreparePlanAsync(
        GameInstallApi.ChunkBuildInfo build, string destDir, bool existedBefore, CancellationToken token,
        Action<int, int>? onVerify = null)
    {
        var entries = new List<ChunkEntry>();
        var folders = new List<string>();
        foreach (var manifest in build.Manifests)
        {
            token.ThrowIfCancellationRequested();
            var bytes = await DownloadManifestBytesAsync(manifest, token).ConfigureAwait(false);
            var files = SophonManifest.Parse(bytes);
            foreach (var f in files)
            {
                var rel = NormalizeRel(f.File);
                if (string.IsNullOrEmpty(rel)) continue;
                if (f.IsFolder)
                {
                    folders.Add(rel);
                    continue;
                }
                entries.Add(new ChunkEntry
                {
                    Rel = rel,
                    Size = f.Size,
                    Md5 = f.Md5,
                    Chunks = f.Chunks,
                    UrlPrefix = manifest.ChunkUrlPrefix,
                    UrlSuffix = manifest.ChunkUrlSuffix,
                    Compressed = manifest.ChunkCompressed,
                });
            }
        }

        if (entries.Count == 0)
            throw new InvalidOperationException("官方文件清单为空，请稍后重试。");

        // 更新（目录已存在）场景：先并行预检，标记本地已存在且大小 + MD5 一致的
        // 文件。统计时把它们计入“已恢复”，其余计入待下载，重启后进度条直接反映累计进度。
        // 全新安装（目录原本不存在）仍按整份清单统计。
        long restoredDownload = 0;
        long restoredInstall = 0;
        if (existedBefore)
        {
            var preGate = new SemaphoreSlim(ParallelDownloads);
            var verified = 0;
            await Task.WhenAll(entries.Select(async entry =>
            {
                await preGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    token.ThrowIfCancellationRequested();
                    var full = SafeFullPath(destDir, entry.Rel);
                    if (full != null && await LocalFileMatchesAsync(full, entry.Size, entry.Md5, token).ConfigureAwait(false))
                    {
                        entry.AlreadyMatched = true;
                        Interlocked.Add(ref restoredDownload, Math.Max(0, entry.CompressedTotal));
                        Interlocked.Add(ref restoredInstall, Math.Max(0, entry.Size));
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // 预检失败按未匹配处理，安装循环沿用现有跳过/校验逻辑兜底。
                }
                finally
                {
                    preGate.Release();
                    var doneCount = Interlocked.Increment(ref verified);
                    try { onVerify?.Invoke(doneCount, entries.Count); } catch { }
                }
            })).ConfigureAwait(false);
        }

        var pending = entries.Where(x => !x.AlreadyMatched).ToList();
        long pendingDownload = 0, pendingInstallSize = 0, pendingInstallBytes = 0;
        foreach (var entry in pending)
        {
            pendingDownload += Math.Max(0, entry.CompressedTotal);
            var size = Math.Max(0, entry.Size);
            pendingInstallSize += size;
            long partLen = 0;
            try
            {
                var full = SafeFullPath(destDir, entry.Rel);
                var part = full + ".miNest.part";
                if (part != null && File.Exists(part)) partLen = Math.Min(new FileInfo(part).Length, size);
            }
            catch
            {
                // 读不到 .part 长度时按完整大小预留空间
            }
            pendingInstallBytes += Math.Max(0, size - partLen);
        }
        return new PreparedPlan
        {
            Entries = entries,
            Folders = folders,
            Pending = pending,
            RestoredDownload = restoredDownload,
            RestoredInstall = restoredInstall,
            PendingDownload = pendingDownload,
            PendingInstallSize = pendingInstallSize,
            PendingInstallBytes = pendingInstallBytes,
            SnapshotDir = destDir,
        };
    }

    private static async Task<byte[]> DownloadManifestBytesAsync(
        GameInstallApi.ChunkManifestInfo info, CancellationToken token)
    {
        var url = JoinUrl(info.ManifestUrlPrefix, info.ManifestUrlSuffix, info.ManifestId);
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var raw = await resp.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        var data = info.ManifestCompressed ? MaybeUnwrapZstd(raw) : raw;
        if (!string.IsNullOrEmpty(info.ManifestChecksum))
        {
            var md5 = Convert.ToHexString(MD5.HashData(data)).ToLowerInvariant();
            if (!md5.Equals(info.ManifestChecksum, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"文件清单校验失败：{info.MatchingField}");
        }
        return data;
    }

    private sealed record PartPrefix(long Bytes, int Chunks, long Compressed);

    /// <summary>
    /// 逐块校验 .part 已经写入的连续前缀：分块大小完整、且分块 MD5 与清单一致才计入；
    /// 遇到第一块不完整 / 损坏即停止（其后全部视为未完成，截断后重下）。
    /// 清单不带分块 MD5 时退回按已写长度信任（原行为）。
    /// </summary>
    private static async Task<PartPrefix> VerifyPartPrefixAsync(string part, ChunkEntry entry, CancellationToken token)
    {
        if (!File.Exists(part)) return new PartPrefix(0, 0, 0);
        long len;
        try { len = new FileInfo(part).Length; } catch { return new PartPrefix(0, 0, 0); }
        if (len <= 0) return new PartPrefix(0, 0, 0);
        if (entry.Size >= 0 && len > entry.Size) len = 0;   // 超长残留不可信，整块重下

        await using var fs = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[1024 * 1024];
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        long bytes = 0, compressed = 0;
        int chunks = 0;
        foreach (var chunk in entry.Chunks)
        {
            token.ThrowIfCancellationRequested();
            if (chunk.Offset < 0 || chunk.UncompressedSize < 0) break;
            if (chunk.Offset != bytes) break;   // 只接受从文件头开始首尾相接的分块
            var end = chunk.Offset + chunk.UncompressedSize;
            if (end > len) break;
            var ok = true;
            if (!string.IsNullOrEmpty(chunk.UncompressedMd5) && chunk.UncompressedSize > 0)
            {
                fs.Position = chunk.Offset;
                md5.GetHashAndReset();
                long remain = chunk.UncompressedSize;
                while (remain > 0)
                {
                    var read = await fs.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remain)), token)
                        .ConfigureAwait(false);
                    if (read <= 0) { ok = false; break; }
                    md5.AppendData(buffer, 0, read);
                    remain -= read;
                }
                if (ok)
                {
                    var actual = Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant();
                    ok = actual.Equals(chunk.UncompressedMd5, StringComparison.OrdinalIgnoreCase);
                }
            }
            if (!ok) break;
            bytes = end;
            compressed += Math.Max(0, chunk.CompressedSize);
            chunks++;
        }
        return new PartPrefix(bytes, chunks, compressed);
    }

    private static async Task<bool> InstallOneChunkFileAsync(
        string gameKey, string destRoot, ChunkEntry entry, string journal, Action<string> journalWrite,
        CancellationToken token, Action<long, long> onDelta, PauseController? pause)
    {
        var full = SafeFullPath(destRoot, entry.Rel)
                   ?? throw new InvalidOperationException("安装清单包含越界路径：" + entry.Rel);
        var part = full + ".miNest.part";
        var bak = full + ".miNest.bak";
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);

        // 已安装且大小、MD5 均一致，跳过整个文件；缺哈希时不据此跳过，交给下载后校验兜底。
        if (await LocalFileMatchesAsync(full, entry.Size, entry.Md5, token).ConfigureAwait(false))
        {
            GameDownloadState.MarkDone(gameKey, entry.Rel, entry.Size, entry.Md5 ?? "");
            onDelta(entry.CompressedTotal, entry.Size);
            return false;
        }

        // 上次已经完整下载到 part，只差替换。
        if (File.Exists(part) && new FileInfo(part).Length == entry.Size
            && await FileMd5EqualsAsync(part, entry.Md5, token).ConfigureAwait(false))
        {
            ReplaceFileWithBackup(full, part, bak, entry.Rel, journalWrite);
            GameDownloadState.MarkDone(gameKey, entry.Rel, entry.Size, entry.Md5 ?? "");
            onDelta(entry.CompressedTotal, entry.Size);
            return true;
        }
        if (File.Exists(part) && entry.Size >= 0 && new FileInfo(part).Length > entry.Size)
            try { File.Delete(part); } catch { }

        // 断点续传 + 分块校验：对已写入的 .part 只保留“逐块 MD5 与清单一致”的连续前缀，
        // 不完整 / 损坏的分块截断后重新下载；文件写完后整体 MD5 不符时也只补损坏块，
        // 不再把整个文件删掉从头下。
        for (var attempt = 0; ; attempt++)
        {
            var prefix = await VerifyPartPrefixAsync(part, entry, token).ConfigureAwait(false);
            // 首次进入：把校验通过、无需重下的分块计入累计进度（重试轮不重复计数）。
            if (attempt == 0 && prefix.Compressed > 0) onDelta(prefix.Compressed, prefix.Bytes);

            await using (var fs = new FileStream(part, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                             FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                if (fs.Length > entry.Size) fs.SetLength(0);
                if (fs.Length != prefix.Bytes) fs.SetLength(prefix.Bytes);   // 截掉未通过校验的尾巴
                fs.Position = prefix.Bytes;

                long chunksDone = prefix.Chunks;
                foreach (var chunk in entry.Chunks)
                {
                    token.ThrowIfCancellationRequested();
                    if (pause != null) await pause.WaitAsync(token).ConfigureAwait(false);
                    var end = chunk.Offset + chunk.UncompressedSize;
                    if (end <= prefix.Bytes)
                    {
                        continue;   // 已在前面按分块 MD5 校验通过并计入进度
                    }
                    if (fs.Length > chunk.Offset) fs.SetLength(chunk.Offset);
                    else if (fs.Length < chunk.Offset) fs.SetLength(chunk.Offset);

                    var url = JoinUrl(entry.UrlPrefix, entry.UrlSuffix, chunk.Id);
                    var payload = await DownloadChunkBytesAsync(url, entry.Compressed, chunk, token).ConfigureAwait(false);
                    fs.Position = chunk.Offset;
                    await fs.WriteAsync(payload.AsMemory(), token).ConfigureAwait(false);
                    // 每个分块写完立即 flush 到系统缓存：进程被强制结束后已写分块仍完整，
                    // 下次进入逐块 MD5 校验命中后直接跳过，不重复下载。
                    await fs.FlushAsync(token).ConfigureAwait(false);
                    chunksDone++;
                    onDelta(chunk.CompressedSize, payload.Length);
                    GameDownloadState.MarkChunkPart(gameKey, entry.Rel, entry.Size, entry.Md5 ?? "",
                        fs.Position, (int)Math.Min(chunksDone, int.MaxValue));
                }

                if (fs.Length != entry.Size)
                    throw new IOException($"文件大小不一致：{entry.Rel}");
            }

            if (await FileMd5EqualsAsync(part, entry.Md5, token).ConfigureAwait(false))
                break;

            if (attempt >= 1)
            {
                try { File.Delete(part); } catch { }
                throw new IOException($"文件校验失败：{entry.Rel}");
            }
            // 整体 MD5 不符：下一轮逐块校验定位损坏分块，只重下那一块（其余前缀继续复用）。
        }

        ReplaceFileWithBackup(full, part, bak, entry.Rel, journalWrite);
        GameDownloadState.MarkDone(gameKey, entry.Rel, entry.Size, entry.Md5 ?? "");
        return true;
    }

    private static async Task<byte[]> DownloadChunkBytesAsync(
        string url, bool compressedHint, SophonChunk chunk, CancellationToken token)
    {
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var raw = await resp.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);

        if (!string.IsNullOrEmpty(chunk.CompressedMd5))
        {
            var md5 = Convert.ToHexString(MD5.HashData(raw)).ToLowerInvariant();
            if (!md5.Equals(chunk.CompressedMd5, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"压缩块校验失败：{chunk.Id}");
        }

        var data = LooksLikeZstd(raw) || compressedHint ? MaybeUnwrapZstd(raw, strict: compressedHint) : raw;
        if (chunk.UncompressedSize >= 0 && data.Length != chunk.UncompressedSize)
            throw new IOException($"文件块大小不一致：{chunk.Id}");
        if (!string.IsNullOrEmpty(chunk.UncompressedMd5))
        {
            var md5 = Convert.ToHexString(MD5.HashData(data)).ToLowerInvariant();
            if (!md5.Equals(chunk.UncompressedMd5, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"文件块校验失败：{chunk.Id}");
        }
        return data;
    }

    private static byte[] MaybeUnwrapZstd(byte[] raw, bool strict = false)
    {
        if (!LooksLikeZstd(raw))
        {
            if (strict) return raw;
            return raw;
        }
        try
        {
            using var decompressor = new ZstdSharp.Decompressor();
            return decompressor.Unwrap(raw).ToArray();
        }
        catch when (!strict)
        {
            return raw;
        }
    }

    private static bool LooksLikeZstd(byte[] data)
        => data.Length >= 4 && data[0] == 0x28 && data[1] == 0xB5 && data[2] == 0x2F && data[3] == 0xFD;

    /// <summary>
    /// 判断本地文件是否与清单一致，可安全跳过。必须同时满足：存在、大小一致、
    /// 清单携带非空 MD5 且哈希一致；清单没有 MD5 时不做大小猜测式跳过，避免把
    /// 需要更新的文件误判为一致而漏写增量。
    /// </summary>
    private static async Task<bool> LocalFileMatchesAsync(string path, long size, string expectedMd5, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(expectedMd5)) return false;
        if (!File.Exists(path)) return false;
        try
        {
            if (new FileInfo(path).Length != size) return false;
        }
        catch
        {
            return false;
        }
        return await FileMd5EqualsAsync(path, expectedMd5, token).ConfigureAwait(false);
    }

    private static async Task<bool> FileMd5EqualsAsync(string path, string expected, CancellationToken token)
    {
        if (string.IsNullOrEmpty(expected)) return true;
        try
        {
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var actual = Convert.ToHexString(await MD5.HashDataAsync(fs, token).ConfigureAwait(false))
                .ToLowerInvariant();
            return actual.Equals(expected, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void ReplaceFileWithBackup(
        string full, string part, string backup, string rel, Action<string> journalWrite)
    {
        if (File.Exists(full))
        {
            journalWrite("B " + rel);
            try { File.Move(full, backup, true); }
            catch { try { File.Delete(full); } catch { } }
        }
        File.Move(part, full, true);
    }

    private static void CommitChunkJournal(string destDir, string journal)
    {
        try
        {
            // 先删日志：登录/断电时若备份还没删完，下次启动也不会把已完成的安装回滚掉。
            var lines = File.Exists(journal) ? File.ReadAllLines(journal) : Array.Empty<string>();
            try { File.Delete(journal); } catch { }
            foreach (var line in lines)
            {
                if (!line.StartsWith("B ", StringComparison.Ordinal)) continue;
                var rel = line[2..].Trim();
                var full = SafeFullPath(destDir, rel);
                if (full != null)
                {
                    try { File.Delete(full + ".miNest.bak"); } catch { }
                }
            }
        }
        catch
        {
            // 清理备份失败不影响游戏文件本身
        }
    }

    private static void CleanupChunkJournal(string destDir, string journal, bool removeCreatedRoot)
    {
        var backups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var created = new List<string>();
        try
        {
            if (File.Exists(journal))
            {
                foreach (var line in File.ReadAllLines(journal))
                {
                    if (line.Length < 3) continue;
                    var kind = line[0];
                    var rel = line[2..].Trim();
                    if (string.IsNullOrEmpty(rel)) continue;
                    if (kind == 'B') backups.Add(rel);
                    else if (kind == 'F') created.Add(rel);
                }
            }

            // 断点续传：已写完的正式文件（F 记录）都经过整文件 MD5 校验，一律保留，
            // 下次进入由 PreparePlanAsync / InstallOneChunkFileAsync 重新校验后直接跳过。
            // 被替换过的旧文件（B 记录）：只有新文件确实缺失（替换被打断）才从 .bak 还原；
            // 新文件已在就保留新文件并删掉旧备份，不再把已完成的更新进度回滚掉。
            foreach (var rel in backups)
            {
                var full = SafeFullPath(destDir, rel);
                if (full == null) continue;
                var bak = full + ".miNest.bak";
                if (!File.Exists(bak)) continue;
                try
                {
                    if (File.Exists(full)) File.Delete(bak);
                    else File.Move(bak, full, true);
                }
                catch { }
            }
            // 未完成的 *.miNest.part 保留：下一次进入逐块校验通过的前缀直接跳过，只补损坏 / 未完成的分块。
            try { File.Delete(journal); } catch { }
        }
        catch
        {
            // 尽力清理
        }

        if (removeCreatedRoot)
        {
            try
            {
                if (Directory.Exists(destDir) && !Directory.EnumerateFileSystemEntries(destDir).Any())
                    Directory.Delete(destDir, true);
            }
            catch { }
        }
    }

    private static void RecoverChunkJournal(string destDir, string journal)
    {
        if (File.Exists(journal))
            CleanupChunkJournal(destDir, journal, false);
    }

    private static string NormalizeRel(string path)
    {
        var rel = (path ?? "").Replace('\\', '/').Trim();
        while (rel.StartsWith("/", StringComparison.Ordinal)) rel = rel[1..];
        if (rel.Length == 0) return "";
        var parts = rel.Split('/');
        if (parts.Any(p => p == ".." || p.Contains(':')))
            throw new InvalidOperationException("安装清单包含非法路径：" + path);
        return string.Join('/', parts.Where(p => p.Length > 0));
    }

    private static string? SafeFullPath(string root, string rel)
    {
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
        return full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    private static string JoinUrl(string prefix, string suffix, string id)
    {
        var p = (prefix ?? "").TrimEnd('/');
        var s = suffix ?? "";
        return p + "/" + id + (s.Length > 0 ? s : "");
    }

    // ---------------- 官方散文件直装 ----------------

    private static async Task<string> InstallFromResListAsync(
        string gameKey, GameInstallApi.InstallPackage pkg, string destDir, string language,
        bool existedBefore, IProgress<Progress>? progress, CancellationToken token, bool isUpdate = false)
    {
        var baseUrl = pkg.ResListUrl.TrimEnd('/');
        progress?.Report(new Progress("正在读取官方安装清单…", 0, 0, 0));

        var files = await ReadManifestAsync($"{baseUrl}/pkg_version", token);
        if (files.Count == 0)
            throw new InvalidOperationException("官方安装清单为空，请稍后重试。");

        // 语音包：官方散文件目录里通常有 Audio_Chinese_pkg_version 等独立清单。
        List<PkgFile> audioFiles = new();
        var audioNames = language switch
        {
            "en-us" => new[] { "English(US)", "English" },
            "ja-jp" => new[] { "Japanese" },
            "ko-kr" => new[] { "Korean" },
            _ => new[] { "Chinese" },
        };
        foreach (var audioName in audioNames)
        {
            try
            {
                audioFiles = await ReadManifestAsync($"{baseUrl}/Audio_{audioName}_pkg_version", token);
                if (audioFiles.Count > 0) break;
            }
            catch (OperationCanceledException) { throw; }
            catch { /* 没有散文件语音清单时，最后再回退到语音压缩包 */ }
        }

        var all = files.Concat(audioFiles).ToList();
        var total = all.Sum(f => f.Size);
        EnsureSpace(destDir, total, "安装目录");
        progress?.Report(new Progress("正在校验已下载文件…", 0, total, 0));
        GameDownloadState.BeginTask(gameKey, pkg.Version, destDir, language, isUpdate ? "update" : "install");
        GameDownloadState.PersistProgress(gameKey, 0, 0, total, total);

        var journal = Path.Combine(destDir, JournalName);
        if (!File.Exists(journal)) File.WriteAllText(journal, "# MikoNest 安装记录\n", new UTF8Encoding(false));

        long done = 0;
        var sw = Stopwatch.StartNew();
        var sync = new object();
        var lastReport = 0L;

        void Report(string stage, long delta)
        {
            long value;
            lock (sync)
            {
                done += delta;
                value = done;
            }
            // 进度状态每个文件都更新（内部 400ms 节流落盘），不跟 UI 上报的 2MB 节流绑定。
            var clampedNow = Math.Min(value, total);
            GameDownloadState.RecordProgress(gameKey, clampedNow, clampedNow, total, total);
            if (value - Interlocked.Read(ref lastReport) < 2 * 1024 * 1024 && value < total)
                return;
            Interlocked.Exchange(ref lastReport, value);
            var speed = sw.Elapsed.TotalSeconds > 1 ? value / sw.Elapsed.TotalSeconds : 0;
            progress?.Report(new Progress(stage, clampedNow, total, speed));
        }

        try
        {
            var tasks = new List<Task>(all.Count);
            var gate = new SemaphoreSlim(ParallelDownloads);
            foreach (var f in all)
            {
                token.ThrowIfCancellationRequested();
                await gate.WaitAsync(token);
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        var stage = $"正在写入 {Path.GetFileName(f.RemoteName)}";
                        var written = await DownloadOneAsync(gameKey, baseUrl, f, destDir, token,
                            delta => Report(stage, delta));
                        if (written)
                            lock (sync)
                            {
                                try { File.AppendAllText(journal, f.RemoteName + "\n"); }
                                catch { }
                            }
                    }
                    finally
                    {
                        gate.Release();
                    }
                }, token));
            }

            await Task.WhenAll(tasks);

            // 星铁的中文语音已经包含在基础清单里，不需要再下载整包语音压缩包。
            if (audioFiles.Count == 0 && pkg.AudioParts.Count > 0
                && !(gameKey == "starrail" && language == "zh-cn"))
            {
                progress?.Report(new Progress("正在安装语音包…", total, total, 0));
                await ExtractAudioArchivesAsync(pkg, destDir, token);
            }

            WriteConfig(destDir, pkg);
            try { File.Delete(journal); } catch { }

            progress?.Report(new Progress("正在校验安装结果…", total, total, 0));
            var finalDir = FinishInstall(gameKey, destDir);
            GameDownloadState.CompleteTask(gameKey);
            GameDownloadState.Flush(gameKey);
            progress?.Report(new Progress("安装完成", total, total, 0));
            return finalDir;
        }
        catch (OperationCanceledException)
        {
            CleanupPartial(destDir, journal, existedBefore);
            GameDownloadState.Flush(gameKey);
            throw;
        }
        catch
        {
            GameDownloadState.Flush(gameKey);
            throw;
        }
    }

    /// <summary>测试 / 本地镜像专用入口：给定散文件清单基地址，走与正式安装相同的断点续传 + 校验逻辑。</summary>
    internal static Task<string> InstallFromManifestAsync(
        string gameKey, string baseUrl, string destDir, string language,
        IProgress<Progress>? progress, CancellationToken token)
    {
        ProbeSkipFinalCheck = true;
        var pkg = new GameInstallApi.InstallPackage
        {
            Version = "probe",
            GameBiz = gameKey,
            ResListUrl = baseUrl,
        };
        return InstallFromResListAsync(gameKey, pkg, destDir, language, false, progress, token);
    }

    private static async Task<List<PkgFile>> ReadManifestAsync(string url, CancellationToken token)
    {
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        if (resp.StatusCode == HttpStatusCode.NotFound) return new List<PkgFile>();
        resp.EnsureSuccessStatusCode();

        var list = new List<PkgFile>();
        await using var stream = await resp.Content.ReadAsStreamAsync(token);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (!reader.EndOfStream)
        {
            token.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(token);
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var name = root.TryGetProperty("remoteName", out var n) ? n.GetString() : null;
                if (string.IsNullOrWhiteSpace(name)) continue;
                name = name.Replace('\\', '/').TrimStart('/');
                if (name.Contains("../", StringComparison.Ordinal) || name.StartsWith("..", StringComparison.Ordinal))
                    continue;
                long size = 0;
                if (root.TryGetProperty("fileSize", out var s))
                {
                    if (s.ValueKind == JsonValueKind.Number) size = s.GetInt64();
                    else if (s.ValueKind == JsonValueKind.String && long.TryParse(s.GetString(), out var parsed))
                        size = parsed;
                }
                list.Add(new PkgFile { RemoteName = name, Size = size });
            }
            catch (JsonException) { /* 忽略坏行 */ }
        }
        return list;
    }

    /// <summary>下载一个散文件；以本地校验结果决定跳过 / 转正 / 断点续传 / 重下，完成后持久化断点状态。</summary>
    private static async Task<bool> DownloadOneAsync(string gameKey, string baseUrl, PkgFile file, string destRoot,
        CancellationToken token, Action<long> onDelta)
    {
        var rootFull = Path.GetFullPath(destRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(destRoot, file.RemoteName.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("安装清单包含越界路径：" + file.RemoteName);
        var part = full + ".miNest.part";
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);

        var check = await GameDownloadState.CheckLooseFileAsync(full, part, file.Size, "", token).ConfigureAwait(false);
        switch (check.Kind)
        {
            case ResumeKind.FinalValid:
                onDelta(file.Size);
                GameDownloadState.MarkDone(gameKey, file.RemoteName, file.Size, "");
                return false;
            case ResumeKind.PartValid:
                File.Move(part, full, true);
                onDelta(file.Size);
                GameDownloadState.MarkDone(gameKey, file.RemoteName, file.Size, "");
                return true;
            case ResumeKind.Partial:
                break;
            default:
                break;
        }

        long existing = check.Kind == ResumeKind.Partial ? check.ExistingBytes : 0;

        var url = BuildFileUrl(baseUrl, file.RemoteName);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (existing > 0) req.Headers.Range = new RangeHeaderValue(existing, null);
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token);
        if (resp.StatusCode == HttpStatusCode.OK) existing = 0;
        resp.EnsureSuccessStatusCode();

        await using var src = await resp.Content.ReadAsStreamAsync(token);
        await using var dst = new FileStream(part, existing > 0 ? FileMode.Append : FileMode.Create,
            FileAccess.Write, FileShare.Read, 81920, true);

        if (existing > 0) onDelta(existing);

        var buffer = new byte[81920];
        long totalRead = existing;
        long lastDelta = existing;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var read = await src.ReadAsync(buffer, token);
                if (read <= 0) break;
                await dst.WriteAsync(buffer.AsMemory(0, read), token);
                totalRead += read;
                if (totalRead - lastDelta >= 4 * 1024 * 1024)
                {
                    onDelta(totalRead - lastDelta);
                    lastDelta = totalRead;
                }
            }
            onDelta(totalRead - lastDelta);
            await dst.FlushAsync(token);
            dst.Dispose();

            if (file.Size > 0 && totalRead != file.Size)
                throw new IOException($"文件大小不一致：{file.RemoteName}");

            File.Move(part, full, true);
            GameDownloadState.MarkDone(gameKey, file.RemoteName, file.Size, "");
            return true;
        }
        catch (OperationCanceledException)
        {
            KeepPartForResume(gameKey, file.RemoteName, file.Size, part);
            throw;
        }
        catch
        {
            KeepPartForResume(gameKey, file.RemoteName, file.Size, part);
            throw;
        }
    }

    private static void KeepPartForResume(string gameKey, string rel, long size, string part)
    {
        try
        {
            var len = File.Exists(part) ? new FileInfo(part).Length : 0;
            GameDownloadState.MarkPart(gameKey, rel, size, "", len);
        }
        catch { }
    }

    private static string BuildFileUrl(string baseUrl, string remoteName)
    {
        var escaped = string.Join("/", remoteName.Split('/').Select(Uri.EscapeDataString));
        return baseUrl + "/" + escaped;
    }

    // ---------------- 分卷包回退（崩坏3） ----------------

    private static async Task<string> InstallFromArchivesAsync(
        string gameKey, GameInstallApi.InstallPackage pkg, string destDir,
        bool existedBefore, IProgress<Progress>? progress, CancellationToken token)
    {
        var temp = Path.Combine(Path.GetTempPath(), "MikoNest-install-" + gameKey);
        Directory.CreateDirectory(temp);
        var files = pkg.Parts.Concat(pkg.AudioParts).ToList();
        var total = files.Sum(x => x.Size);
        EnsureSpace(destDir, pkg.TotalDiskBytes, "安装目录");
        EnsureSpace(temp, total, "临时目录");

        long done = 0;
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < files.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var part = files[i];
            var name = FileName(part.Url);
            var file = Path.Combine(temp, name);
            await DownloadArchiveAsync(part.Url, file, part.Size, token, delta =>
            {
                var current = done + delta;
                var speed = sw.Elapsed.TotalSeconds > 0.5 ? current / sw.Elapsed.TotalSeconds : 0;
                progress?.Report(new Progress($"下载 {name}（{i + 1}/{files.Count}）", current, total, speed));
            });
            done += part.Size;
        }

        progress?.Report(new Progress("正在解压安装包…", total, total, 0));
        var seven = await Ensure7ZipAsync(token)
                    ?? throw new InvalidOperationException("未找到 7-Zip 解压组件，且自动下载失败。");
        if (pkg.Parts.Count > 0)
            await ExtractAsync(seven, Path.Combine(temp, FileName(pkg.Parts[0].Url)), destDir, token);
        foreach (var audio in pkg.AudioParts)
            await ExtractAsync(seven, Path.Combine(temp, FileName(audio.Url)), destDir, token);

        try { Directory.Delete(temp, true); } catch { }
        WriteConfig(destDir, pkg);
        return FinishInstall(gameKey, destDir);
    }

    private static async Task ExtractAudioArchivesAsync(
        GameInstallApi.InstallPackage pkg, string destDir, CancellationToken token)
    {
        var seven = await Ensure7ZipAsync(token)
                    ?? throw new InvalidOperationException("未找到 7-Zip 解压组件，且自动下载失败。");
        var temp = Path.Combine(Path.GetTempPath(), "MikoNest-audio-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            foreach (var audio in pkg.AudioParts)
            {
                token.ThrowIfCancellationRequested();
                var file = Path.Combine(temp, FileName(audio.Url));
                await DownloadArchiveAsync(audio.Url, file, audio.Size, token, _ => { });
                await ExtractAsync(seven, file, destDir, token);
            }
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    private static async Task ExtractAsync(string seven, string archive, string destDir, CancellationToken token)
    {
        if (!File.Exists(archive)) throw new InvalidOperationException($"安装包缺失：{Path.GetFileName(archive)}");
        var psi = new ProcessStartInfo(seven, $"x \"{archive}\" -o\"{destDir}\" -y -bso0 -bsp0")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动解压进程。");
        await proc.WaitForExitAsync(token);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"解压失败（7-Zip 退出码 {proc.ExitCode}）。");
    }

    // ---------------- 收尾 / 清理 ----------------

    private static string FinishInstall(string gameKey, string destDir)
    {
        if (ProbeSkipFinalCheck) return destDir;
        MikoNestBridge.SetLocalGamePath(gameKey, destDir);
        var exe = MikoNestBridge.FindGameExe(gameKey);
        if (exe == null)
        {
            foreach (var sub in Directory.GetDirectories(destDir))
            {
                try
                {
                    MikoNestBridge.SetLocalGamePath(gameKey, sub);
                    if (MikoNestBridge.FindGameExe(gameKey) != null)
                    {
                        destDir = sub;
                        exe = MikoNestBridge.FindGameExe(gameKey);
                        break;
                    }
                }
                catch
                {
                    // 尝试下一个子目录
                }
            }
        }
        if (exe == null)
            throw new InvalidOperationException("安装完成，但没有找到游戏主程序，请检查安装目录。");
        return destDir;
    }

    private static void WriteConfig(string destDir, GameInstallApi.InstallPackage pkg)
        => WriteConfig(destDir, pkg.Version, pkg.GameBiz);

    private static void WriteConfig(string destDir, string version, string gameBiz)
    {
        try
        {
            var path = Path.Combine(destDir, "config.ini");
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(path))
            {
                foreach (var line in File.ReadAllLines(path))
                {
                    if (line.TrimStart().StartsWith("[", StringComparison.Ordinal)) continue;
                    var i = line.IndexOf('=');
                    if (i <= 0) continue;
                    values[line[..i].Trim()] = line[(i + 1)..].Trim();
                }
            }
            values["game_version"] = version;
            // 更新已有游戏时保留原有渠道（官服/B 服等）、子渠道与 cps，不覆盖成默认官服配置，
            // 避免更新后渠道标识被改写导致无法启动或登录。
            if (!values.ContainsKey("channel")) values["channel"] = "1";
            if (!values.ContainsKey("sub_channel")) values["sub_channel"] = "1";
            if (!values.ContainsKey("cps")) values["cps"] = "hyp_mihoyo";
            values["sdk_version"] = values.TryGetValue("sdk_version", out var sdk) ? sdk : "";
            if (!values.ContainsKey("game_biz")) values["game_biz"] = gameBiz;

            var sb = new StringBuilder();
            sb.AppendLine("[General]");
            foreach (var kv in values) sb.AppendLine($"{kv.Key}={kv.Value}");
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }
        catch
        {
            // config.ini 写不进去不影响文件安装；游戏首次启动仍可自行生成。
        }
    }

    private static void CleanupPartial(string destDir, string journal, bool removeCreatedRoot)
    {
        // 断点续传：取消/异常后保留已校验通过的正式文件与未完成的 .part，下次进入按状态文件校验恢复，
        // 不再删除本次已写入的文件；只清理日志与空目录。
        try { if (File.Exists(journal)) File.Delete(journal); } catch { }

        if (removeCreatedRoot)
        {
            try
            {
                if (Directory.Exists(destDir) && !Directory.EnumerateFileSystemEntries(destDir).Any())
                    Directory.Delete(destDir, true);
            }
            catch { }
        }
        else
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(destDir, "*", SearchOption.AllDirectories)
                             .OrderByDescending(d => d.Length))
                {
                    try { if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); } catch { }
                }
            }
            catch { }
        }
    }

    private static void EnsureSpace(string dir, long required, string label)
    {
        if (required <= 0) return;
        var root = Path.GetPathRoot(Path.GetFullPath(dir));
        if (string.IsNullOrEmpty(root)) return;
        var free = new DriveInfo(root).AvailableFreeSpace;
        if (free < required + 512L * 1024 * 1024)
            throw new InvalidOperationException(
                $"{label}空间不足：需要约 {required / (1024d * 1024 * 1024):0.0} GB，" +
                $"可用 {free / (1024d * 1024 * 1024):0.0} GB。");
    }

    // ---------------- 旧分卷包下载（仅回退路径使用） ----------------

    private static string FileName(string url)
    {
        var name = Path.GetFileName(new Uri(url).AbsolutePath);
        return string.IsNullOrWhiteSpace(name) ? "package.zip" : name;
    }

    private static async Task DownloadArchiveAsync(string url, string file, long expected,
        CancellationToken token, Action<long> onDelta)
    {
        long existing = File.Exists(file) ? new FileInfo(file).Length : 0;
        if (expected > 0 && existing >= expected)
        {
            onDelta(expected);
            return;
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (existing > 0) req.Headers.Range = new RangeHeaderValue(existing, null);
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token);
        if (resp.StatusCode == HttpStatusCode.OK) existing = 0;
        resp.EnsureSuccessStatusCode();

        await using var src = await resp.Content.ReadAsStreamAsync(token);
        await using var dst = new FileStream(file, existing > 0 ? FileMode.Append : FileMode.Create,
            FileAccess.Write, FileShare.None, 81920, true);

        var buffer = new byte[81920];
        long lastReport = 0, totalRead = existing;
        while (true)
        {
            var read = await src.ReadAsync(buffer, token);
            if (read <= 0) break;
            await dst.WriteAsync(buffer.AsMemory(0, read), token);
            totalRead += read;
            if (totalRead - lastReport >= 4 * 1024 * 1024)
            {
                onDelta(totalRead - existing);
                lastReport = totalRead;
            }
        }
        onDelta(totalRead - existing);
    }

    private static async Task<string?> Ensure7ZipAsync(CancellationToken token)
    {
        foreach (var p in new[]
        {
            @"C:\Program Files\7-Zip\7z.exe",
            @"C:\Program Files (x86)\7-Zip\7z.exe",
        })
            if (File.Exists(p)) return p;

        var dir = Path.Combine(SettingsService.DataDirectory, "tools");
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, "7za.exe");
        if (File.Exists(exe) && new FileInfo(exe).Length > 100_000) return exe;

        var zip = Path.Combine(dir, "7za920.zip");
        try
        {
            using (var resp = await Http.GetAsync("https://www.7-zip.org/a/7za920.zip", token))
            {
                resp.EnsureSuccessStatusCode();
                await using var s = await resp.Content.ReadAsStreamAsync(token);
                await using var f = File.Create(zip);
                await s.CopyToAsync(f, token);
            }
            using var archive = System.IO.Compression.ZipFile.OpenRead(zip);
            var entry = archive.GetEntry("7za.exe");
            if (entry != null)
            {
                await using var s = entry.Open();
                await using var f = File.Create(exe);
                await s.CopyToAsync(f, token);
            }
            try { File.Delete(zip); } catch { }
            return File.Exists(exe) ? exe : null;
        }
        catch
        {
            return null;
        }
    }

    private static string RelativeName(this PkgFile f) => f.RemoteName;
}


