using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace MikoMiko.Services;

/// <summary>
/// 原生游戏预下载：读取 HoYoPlay 的 getGamePackages，按本地 config.ini 版本选择
/// 对应增量包（没有增量时退回完整包），把官方 zip 文件下载到游戏根目录并校验 MD5，
/// 完成后写入 config.ini 的 predownload 字段，后续正式更新由官方更新流程接管。
/// </summary>
public static class GamePreDownloadService
{
    private const string LauncherId = "jGHBHlcOq1";
    private const string PackageApi = "https://hyp-api.mihoyo.com/hyp/hyp-connect/api/getGamePackages";
    private const string UserAgent = "MikoMiko/1.0.60";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    private static readonly Dictionary<string, string> BizMap = new()
    {
        ["genshin"] = "hk4e_cn",
        ["starrail"] = "hkrpg_cn",
        ["zzz"] = "nap_cn",
        ["bh3"] = "bh3_cn",
        ["hyg"] = "hyg_cn",
    };

    private static readonly Dictionary<string, string> LanguageLabels = new()
    {
        ["zh-cn"] = "汉语",
        ["en-us"] = "英语",
        ["ja-jp"] = "日语",
        ["ko-kr"] = "韩语",
    };

    private static readonly object Gate = new();
    private static readonly Dictionary<string, JsonElement> PackageCache = new();
    private static readonly Dictionary<string, DateTime> PackageFetched = new();
    private static readonly Dictionary<string, Plan> Plans = new();
    private static readonly Dictionary<string, Job> Jobs = new();
    private static int _planPrefetchStarted;

    /// <summary>某个游戏的预下载计划已在后台取好。</summary>
    public static event Action<string>? PlanReady;

    public sealed record AudioOption(string Language, string Label, long Size, int Parts);

    public sealed record PlanInfo(
        string GameKey,
        string Version,
        string CurrentVersion,
        string Mode,
        long GameSize,
        int GameParts,
        long AudioSize,
        IReadOnlyList<AudioOption> AudioOptions,
        long RequiredSpace);

    public sealed record Status(
        string GameKey,
        string Phase,
        string Version,
        long Done,
        long Total,
        double Speed,
        long EtaSeconds,
        bool IncludeGame,
        IReadOnlyList<string> Languages,
        string Error);

    private sealed class PackageFile
    {
        public string Url { get; init; } = "";
        public string Md5 { get; init; } = "";
        public long Size { get; init; }
        public string Language { get; init; } = "";
        public string Name { get; init; } = "";
    }

    private sealed class Plan
    {
        public string GameKey { get; init; } = "";
        public string Version { get; init; } = "";
        public string CurrentVersion { get; init; } = "";
        public string Mode { get; init; } = "full";
        public string Directory { get; init; } = "";
        public bool ChunkMode { get; init; }
        public List<PackageFile> GameFiles { get; init; } = new();
        public Dictionary<string, List<PackageFile>> AudioFiles { get; init; } = new();
        public long GameSize => GameFiles.Sum(x => x.Size);
        public long AudioSize => AudioFiles.Values.SelectMany(x => x).Sum(x => x.Size);

        public PlanInfo ToInfo() => new(
            GameKey,
            Version,
            CurrentVersion,
            Mode,
            GameSize,
            GameFiles.Count,
            AudioSize,
            AudioFiles.Select(kv => new AudioOption(
                    kv.Key,
                    LanguageLabels.TryGetValue(kv.Key, out var label) ? label : kv.Key,
                    kv.Value.Sum(x => x.Size),
                    kv.Value.Count))
                .OrderBy(x => x.Language == "zh-cn" ? 0 : 1)
                .ThenBy(x => x.Language)
                .ToList(),
            (long)((GameSize + AudioSize) * 1.166));
    }

    private sealed class Job
    {
        public string GameKey { get; init; } = "";
        public Plan Plan { get; init; } = new();
        public bool IncludeGame { get; init; }
        public List<string> Languages { get; init; } = new();
        public CancellationTokenSource Cts { get; set; } = new();
        public Task? Runner { get; set; }
        public string Phase { get; set; } = "running";
        public string Error { get; set; } = "";
        public long Done { get; set; }
        public long Total { get; set; }
        public double Speed { get; set; }
        public long EtaSeconds { get; set; }
        public long LastTick { get; set; } = Environment.TickCount64;
        public long LastBytes { get; set; }
        public bool CancelRequested { get; set; }

        public Status ToStatus()
        {
            var eta = Speed > 0 ? (long)Math.Max(0, (Total - Done) / Speed) : 0;
            return new Status(GameKey, Phase, Plan.Version, Done, Total, Speed, eta,
                IncludeGame, Languages, Error);
        }
    }

    /// <summary>预下载计划已在启动页后台取到时，点击按钮可直接展示，不再重新查接口。</summary>
    public static PlanInfo? GetCachedPlan(string key)
    {
        lock (Gate)
        {
            return Plans.TryGetValue(key, out var plan) ? plan.ToInfo() : null;
        }
    }

    /// <summary>启动页打开后后台把各游戏预下载计划取好，用户点预下载时直接弹内容。</summary>
    public static async Task PrefetchAllAsync()
    {
        if (Interlocked.Exchange(ref _planPrefetchStarted, 1) == 1) return;
        try
        {
            var tasks = BizMap.Keys.Select(PrefetchPlanAsync).ToArray();
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _planPrefetchStarted, 0);
        }
    }

    public static async Task PrefetchPlanAsync(string key)
    {
        try
        {
            await EnsurePlanAsync(key).ConfigureAwait(false);
        }
        catch
        {
            // 预取失败时点击预下载仍会再试一次
        }
        finally
        {
            PlanReady?.Invoke(key);
        }
    }

    public static async Task<PlanInfo?> GetPlanAsync(string key)
    {
        var plan = await EnsurePlanAsync(key).ConfigureAwait(false);
        return plan?.ToInfo();
    }

    public static Status? GetStatus(string key)
    {
        lock (Gate)
        {
            if (Jobs.TryGetValue(key, out var job)) return job.ToStatus();
            if (!Plans.TryGetValue(key, out var plan)) return null;
            return new Status(key, "idle", plan.Version, 0, 0, 0, 0,
                true, plan.AudioFiles.Keys.ToList(), "");
        }
    }

    public static async Task<bool> StartAsync(string key, bool includeGame, IReadOnlyList<string> languages)
    {
        var plan = await EnsurePlanAsync(key).ConfigureAwait(false);
        if (plan is null) return false;

        lock (Gate)
        {
            if (Jobs.TryGetValue(key, out var existing) &&
                existing.Phase is "running" or "verifying")
                return false;
            if (existing is { Phase: "paused" } &&
                existing.IncludeGame == includeGame &&
                existing.Languages.SequenceEqual(languages))
            {
                ResumeCore(existing);
                return true;
            }
        }

        var files = BuildFiles(plan, includeGame, languages);
        if (files.Count == 0) return false;

        var job = new Job
        {
            GameKey = key,
            Plan = plan,
            IncludeGame = includeGame,
            Languages = languages.Distinct().ToList(),
            Total = files.Sum(x => x.Size),
            Phase = "running",
        };

        if (!HasEnoughSpace(plan.Directory, job.Total))
        {
            job.Phase = "failed";
            job.Error = "磁盘可用空间不足";
            lock (Gate) Jobs[key] = job;
            return false;
        }

        lock (Gate) Jobs[key] = job;
        job.Runner = Task.Run(() => RunAsync(job, files));
        return true;
    }

    public static void Pause(string key)
    {
        lock (Gate)
        {
            if (!Jobs.TryGetValue(key, out var job) || job.Phase != "running") return;
            job.Phase = "pausing";
            try { job.Cts.Cancel(); } catch { }
        }
    }

    public static void Resume(string key)
    {
        lock (Gate)
        {
            if (!Jobs.TryGetValue(key, out var job) || job.Phase != "paused") return;
            ResumeCore(job);
        }
    }

    public static void Cancel(string key)
    {
        Job? job;
        lock (Gate)
        {
            if (!Jobs.TryGetValue(key, out job)) return;
            job.CancelRequested = true;
            job.Phase = "cancelling";
            try { job.Cts.Cancel(); } catch { }
        }

        _ = Task.Run(async () =>
        {
            try { if (job.Runner != null) await job.Runner.ConfigureAwait(false); } catch { }
            // 取消后保留未完成分块与断点状态，下次继续时从断点恢复；不删除 .part。
            lock (Gate)
            {
                if (Jobs.TryGetValue(key, out var current) && current == job) Jobs.Remove(key);
            }
        });
    }

    /// <summary>清除已下载/下载中的预下载内容：取消任务、删除缓存块和 predownload 标记。</summary>
    public static async Task ClearAsync(string key)
    {
        Job? job = null;
        lock (Gate) Jobs.TryGetValue(key, out job);
        if (job is not null)
        {
            job.CancelRequested = true;
            job.Phase = "cancelling";
            try { job.Cts.Cancel(); } catch { }
            try { if (job.Runner is not null) await job.Runner.ConfigureAwait(false); } catch { }
        }

        Plan? plan = null;
        lock (Gate)
        {
            Plans.TryGetValue(key, out plan);
            Jobs.Remove(key);
            Plans.Remove(key);
        }
        if (plan is null) return;

        try
        {
            if (plan.ChunkMode)
            {
                var chunkDir = Path.Combine(plan.Directory, "chunk");
                if (Directory.Exists(chunkDir)) Directory.Delete(chunkDir, true);
            }
            else
            {
                var files = BuildFiles(plan, true, plan.AudioFiles.Keys.ToList());
                foreach (var file in files)
                {
                    foreach (var path in new[] { FinalPath(plan, file), PartPath(plan, file) })
                    {
                        try { if (File.Exists(path)) File.Delete(path); } catch { }
                    }
                }
            }
        }
        catch { }

        RemovePredownloadMarker(plan.Directory);
        GameDownloadState.Clear(key);
    }

    private static void ResumeCore(Job job)
    {
        var files = BuildFiles(job.Plan, job.IncludeGame, job.Languages);
        job.Cts = new CancellationTokenSource();
        job.Phase = "running";
        job.Error = "";
        job.LastTick = Environment.TickCount64;
        job.LastBytes = job.Done;
        job.Speed = 0;
        job.Runner = Task.Run(() => RunAsync(job, files));
    }

    private static async Task RunAsync(Job job, List<PackageFile> files)
    {
        var completed = 0L;
        try
        {
            job.Phase = "verifying";
            foreach (var file in files)
            {
                job.Cts.Token.ThrowIfCancellationRequested();
                var finalPath = FinalPath(job.Plan, file);
                var partPath = PartPath(job.Plan, file);
                Directory.CreateDirectory(Path.GetDirectoryName(partPath)!);

                var check = await GameDownloadState
                    .CheckLooseFileAsync(finalPath, partPath, file.Size, file.Md5, job.Cts.Token)
                    .ConfigureAwait(false);

                switch (check.Kind)
                {
                    case ResumeKind.FinalValid:
                        completed += file.Size;
                        job.Done = completed;
                        GameDownloadState.MarkDone(job.GameKey, file.Name, file.Size, file.Md5);
                        continue;
                    case ResumeKind.PartValid:
                        File.Move(partPath, finalPath, true);
                        completed += file.Size;
                        job.Done = completed;
                        GameDownloadState.MarkDone(job.GameKey, file.Name, file.Size, file.Md5);
                        continue;
                    case ResumeKind.Partial:
                        break;
                    default:
                        break;
                }

                var have = check.Kind == ResumeKind.Partial ? check.ExistingBytes : 0;
                try
                {
                    using (var request = new HttpRequestMessage(HttpMethod.Get, file.Url))
                    {
                        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                        if (have > 0)
                            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);

                        using var response = await Http.SendAsync(
                            request, HttpCompletionOption.ResponseHeadersRead, job.Cts.Token).ConfigureAwait(false);
                        if (!response.IsSuccessStatusCode)
                            throw new IOException($"下载失败（HTTP {(int)response.StatusCode}）");

                        var append = have > 0 &&
                                     response.StatusCode == System.Net.HttpStatusCode.PartialContent;
                        if (!append) have = 0;

                        await using var input = await response.Content.ReadAsStreamAsync(job.Cts.Token).ConfigureAwait(false);
                        await using var output = new FileStream(partPath, append ? FileMode.Append : FileMode.Create,
                            FileAccess.Write, FileShare.Read, 1024 * 1024, true);
                        var buffer = new byte[1024 * 1024];
                        var sinceTick = 0L;
                        var lastSave = Environment.TickCount64;
                        while (true)
                        {
                            var read = await input.ReadAsync(buffer, job.Cts.Token).ConfigureAwait(false);
                            if (read <= 0) break;
                            await output.WriteAsync(buffer.AsMemory(0, read), job.Cts.Token).ConfigureAwait(false);
                            have += read;
                            sinceTick += read;
                            job.Done = completed + have;
                            var now = Environment.TickCount64;
                            if (now - lastSave >= 1000)
                            {
                                var seconds = (now - job.LastTick) / 1000.0;
                                if (seconds > 0)
                                {
                                    var delta = job.Done - job.LastBytes;
                                    job.Speed = job.Speed <= 0 ? delta / seconds :
                                        job.Speed * 0.7 + delta / seconds * 0.3;
                                    job.LastBytes = job.Done;
                                    job.LastTick = now;
                                }
                                // 每秒把缓冲刷到磁盘并记录已下载长度：退出 / 被杀进程后重新进入按此长度续传。
                                try
                                {
                                    await output.FlushAsync(job.Cts.Token).ConfigureAwait(false);
                                    GameDownloadState.MarkPart(job.GameKey, file.Name, file.Size, file.Md5,
                                        new FileInfo(partPath).Length);
                                }
                                catch (OperationCanceledException) { throw; }
                                catch { }
                                lastSave = now;
                            }
                            if (sinceTick >= 4 * 1024 * 1024) sinceTick = 0;
                        }
                    }

                    var length = new FileInfo(partPath).Length;
                    if (length != file.Size)
                        throw new IOException($"文件大小不完整（{length}/{file.Size}）");

                    job.Phase = "verifying";
                    var md5 = await ComputeMd5Async(partPath, job.Cts.Token).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(file.Md5) &&
                        !string.Equals(md5, file.Md5, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(partPath); } catch { }
                        throw new IOException("预下载文件校验失败");
                    }

                    if (File.Exists(finalPath)) File.Delete(finalPath);
                    File.Move(partPath, finalPath);
                    completed += file.Size;
                    job.Done = completed;
                    GameDownloadState.MarkDone(job.GameKey, file.Name, file.Size, file.Md5);
                    job.Phase = "running";
                }
                catch (OperationCanceledException)
                {
                    KeepPartForResume(job.GameKey, file.Name, file.Size, file.Md5, partPath);
                    throw;
                }
                catch
                {
                    KeepPartForResume(job.GameKey, file.Name, file.Size, file.Md5, partPath);
                    throw;
                }
            }

            if (job.IncludeGame || job.Plan.ChunkMode)
                WritePredownloadMarker(job.Plan, job.Plan.ChunkMode ? new[] { "zh-cn" } : job.Languages);
            job.Phase = "done";
            job.Done = job.Total;
            job.Speed = 0;
            GameDownloadState.CompleteTask(job.GameKey);
        }
        catch (OperationCanceledException)
        {
            job.Phase = job.CancelRequested ? "cancelling" : "paused";
            job.Speed = 0;
        }
        catch (Exception ex)
        {
            job.Phase = "failed";
            job.Error = ex.Message;
            job.Speed = 0;
        }
    }

    private static void KeepPartForResume(string gameKey, string rel, long size, string md5, string partPath)
    {
        try
        {
            var len = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
            GameDownloadState.MarkPart(gameKey, rel, size, md5, len);
        }
        catch { }
    }

    private static List<PackageFile> BuildFiles(Plan plan, bool includeGame, IReadOnlyList<string> languages)
    {
        var files = new List<PackageFile>();
        if (includeGame || plan.ChunkMode) files.AddRange(plan.GameFiles);
        foreach (var language in languages.Distinct())
        {
            if (plan.AudioFiles.TryGetValue(language, out var audio)) files.AddRange(audio);
        }
        return files;
    }

    private static async Task<Plan?> EnsurePlanAsync(string key)
    {
        var dir = MikoNestBridge.GetGameDir(key);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;
        var installed = GameUpdateService.ReadInstalledVersion(dir) ?? "";
        if (string.IsNullOrWhiteSpace(installed)) return null;

        lock (Gate)
        {
            if (Plans.TryGetValue(key, out var cached) &&
                cached.CurrentVersion == installed &&
                string.Equals(cached.Directory, dir, StringComparison.OrdinalIgnoreCase))
                return cached;
        }

        if (!BizMap.TryGetValue(key, out var biz)) return null;

        // Sophon chunk 游戏（绝区零、星布谷地等）的预下载必须走 getGameBranches：
        // getGamePackages 里的 pre_download 对 chunk 游戏可能是当前正式版本（例如
        // 绝区零 3.3.0 的 major），拿它判断“已是最新”会误判成没有预下载资源。
        // 官方启动器与 Starward 都读取 pre_download 分支，把新增 chunk 落到
        // <游戏目录>/chunk，并写入 config.ini 的 predownload。
        if (key is "zzz" or "hyg")
        {
            var chunkPlan = await BuildChunkPlanAsync(key, dir, installed).ConfigureAwait(false);
            if (chunkPlan is not null) return chunkPlan;
        }

        var node = await GetPackageNodeAsync(biz).ConfigureAwait(false);

        if (node is null || !node.Value.TryGetProperty("pre_download", out var pre) ||
            pre.ValueKind != JsonValueKind.Object)
        {
            return key is "zzz" or "hyg"
                ? null
                : await BuildChunkPlanAsync(key, dir, installed).ConfigureAwait(false);
        }

        var patch = default(JsonElement?);
        if (pre.TryGetProperty("patches", out var patches) && patches.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in patches.EnumerateArray())
            {
                if (item.TryGetProperty("version", out var v) &&
                    string.Equals(v.GetString(), installed, StringComparison.OrdinalIgnoreCase))
                {
                    patch = item;
                    break;
                }
            }
        }

        var resource = patch;
        var mode = "patch";
        if (resource is null)
        {
            if (!pre.TryGetProperty("major", out var major) || major.ValueKind != JsonValueKind.Object)
                return null;
            resource = major;
            mode = "full";
        }

        var version = "";
        if (pre.TryGetProperty("major", out var majorNode) &&
            majorNode.ValueKind == JsonValueKind.Object)
            version = Str(majorNode, "version");
        if (string.IsNullOrWhiteSpace(version))
            version = Str(resource.Value, "version");
        if (string.IsNullOrWhiteSpace(version) ||
            string.Equals(version, installed, StringComparison.OrdinalIgnoreCase))
            return null;

        var plan = new Plan
        {
            GameKey = key,
            Version = version,
            CurrentVersion = installed,
            Mode = mode,
            Directory = dir,
        };

        if (resource.Value.TryGetProperty("game_pkgs", out var gamePkgs))
            plan.GameFiles.AddRange(ReadFiles(gamePkgs, ""));
        if (resource.Value.TryGetProperty("audio_pkgs", out var audioPkgs))
        {
            foreach (var file in ReadFiles(audioPkgs, "language"))
            {
                if (string.IsNullOrWhiteSpace(file.Language)) continue;
                if (!plan.AudioFiles.TryGetValue(file.Language, out var list))
                    plan.AudioFiles[file.Language] = list = new List<PackageFile>();
                list.Add(file);
            }
        }

        // 口径对齐：getGameBranches 的 pre_download.tag 表示官方存在预下载分支，
        // 但 getGamePackages 的 pre_download 节点在部分游戏上可能只带版本号、
        // game_pkgs/audio_pkgs 解析为空。此时不能据此误判“没有预下载资源”，
        // 回退到 chunk 构建（pre_download 分支）按新增块取计划；chunk 路径也
        // 取不到时才返回 null，沿用原有“无预下载时隐藏入口”的行为。
        if (plan.GameFiles.Count == 0 && plan.AudioFiles.Count == 0)
            return await BuildChunkPlanAsync(key, dir, installed).ConfigureAwait(false);

        lock (Gate) Plans[key] = plan;
        return plan;
    }

    /// <summary>
    /// chunk 预下载计划：读取官方 pre_download 分支的 build/manifests，
    /// 去掉正式版本已有的 chunk，只下载新增块，和官方启动器的缓存布局一致。
    /// </summary>
    private static async Task<Plan?> BuildChunkPlanAsync(string key, string dir, string installed)
    {
        var preBuild = await GameInstallApi.GetChunkBuildAsync(key, "zh-cn", true).ConfigureAwait(false);
        if (preBuild is null || string.IsNullOrWhiteSpace(preBuild.Version) ||
            string.Equals(preBuild.Version, installed, StringComparison.OrdinalIgnoreCase))
            return null;

        var mainBuild = await GameInstallApi.GetChunkBuildAsync(key, "zh-cn", false).ConfigureAwait(false);
        var oldChunks = mainBuild is null
            ? new List<(SophonChunk Chunk, GameInstallApi.ChunkManifestInfo Manifest)>()
            : await LoadChunksAsync(mainBuild.Manifests, "zh-cn").ConfigureAwait(false);
        var oldChunkIds = new HashSet<string>(
            oldChunks.Select(x => x.Chunk.Id), StringComparer.OrdinalIgnoreCase);

        var plan = new Plan
        {
            GameKey = key,
            Version = preBuild.Version,
            CurrentVersion = installed,
            Mode = "chunk",
            Directory = dir,
            ChunkMode = true,
        };

        var newChunks = await LoadChunksAsync(preBuild.Manifests, "zh-cn").ConfigureAwait(false);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (chunk, manifest) in newChunks)
        {
            if (string.IsNullOrWhiteSpace(chunk.Id) || chunk.CompressedSize <= 0) continue;
            if (oldChunkIds.Contains(chunk.Id) || !seen.Add(chunk.Id)) continue;
            plan.GameFiles.Add(new PackageFile
            {
                Url = JoinUrl(manifest.ChunkUrlPrefix, manifest.ChunkUrlSuffix, chunk.Id),
                Md5 = chunk.CompressedMd5,
                Size = chunk.CompressedSize,
                Language = "zh-cn",
                Name = chunk.Id,
            });
        }

        if (plan.GameFiles.Count == 0) return null;
        lock (Gate) Plans[key] = plan;
        return plan;
    }

    private static async Task<List<(SophonChunk Chunk, GameInstallApi.ChunkManifestInfo Manifest)>>
        LoadChunksAsync(IEnumerable<GameInstallApi.ChunkManifestInfo> manifests, string language)
    {
        var jobs = manifests.Where(x => UseManifest(x, language)).ToList();
        var gate = new SemaphoreSlim(8, 8);
        var results = new List<(SophonChunk, GameInstallApi.ChunkManifestInfo)>();
        var sync = new object();

        async Task OneAsync(GameInstallApi.ChunkManifestInfo manifest)
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var bytes = await DownloadManifestAsync(manifest).ConfigureAwait(false);
                var files = SophonManifest.Parse(bytes);
                lock (sync)
                {
                    foreach (var file in files)
                    foreach (var chunk in file.Chunks)
                        if (!string.IsNullOrWhiteSpace(chunk.Id))
                            results.Add((chunk, manifest));
                }
            }
            catch
            {
                // 单个分类清单失败不影响其他块
            }
            finally
            {
                gate.Release();
            }
        }

        await Task.WhenAll(jobs.Select(OneAsync)).ConfigureAwait(false);
        return results;
    }

    private static bool UseManifest(GameInstallApi.ChunkManifestInfo manifest, string language)
    {
        // 只取基础游戏清单和当前语音清单；其余 matching_field 是分类资源/其他语言，
        // 例如 10108、ja-jp-10108，不能全部算进预下载计划。
        var field = manifest.MatchingField;
        return string.Equals(field, "game", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(field, language, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(field, "mini-" + language, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<byte[]> DownloadManifestAsync(GameInstallApi.ChunkManifestInfo info)
    {
        var url = JoinUrl(info.ManifestUrlPrefix, info.ManifestUrlSuffix, info.ManifestId);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        using var response = await Http.SendAsync(request).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var raw = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        if (!info.ManifestCompressed) return raw;
        try
        {
            using var decompressor = new ZstdSharp.Decompressor();
            return decompressor.Unwrap(raw).ToArray();
        }
        catch
        {
            return raw;
        }
    }

    private static string JoinUrl(string prefix, string suffix, string id)
    {
        var p = (prefix ?? "").TrimEnd('/');
        var s = suffix ?? "";
        return p + "/" + id + s;
    }

    private static string SafeFileName(string url)
    {
        try
        {
            return Path.GetFileName(new Uri(url).AbsolutePath);
        }
        catch
        {
            return url.GetHashCode().ToString();
        }
    }

    private static IEnumerable<PackageFile> ReadFiles(JsonElement root, string languageField)
    {
        var result = new List<PackageFile>();
        if (root.ValueKind != JsonValueKind.Array) return result;
        foreach (var item in root.EnumerateArray())
        {
            var url = Str(item, "url");
            if (string.IsNullOrWhiteSpace(url)) continue;
            var sizeText = Str(item, "size");
            long.TryParse(sizeText, out var size);
            var md5 = Str(item, "md5");
            var language = string.IsNullOrEmpty(languageField) ? "" : Str(item, languageField);
            var name = SafeFileName(url);
            result.Add(new PackageFile { Url = url, Md5 = md5, Size = size, Language = language, Name = name });
        }
        return result;
    }

    private static async Task<JsonElement?> GetPackageNodeAsync(string biz)
    {
        lock (Gate)
        {
            if (PackageCache.TryGetValue(biz, out var cached) &&
                DateTime.UtcNow - PackageFetched[biz] < TimeSpan.FromMinutes(30))
                return cached;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"{PackageApi}?launcher_id={LauncherId}&language=zh-cn");
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            using var response = await Http.SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            if (!doc.RootElement.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("game_packages", out var packages))
                return null;

            foreach (var pkg in packages.EnumerateArray())
            {
                if (!pkg.TryGetProperty("game", out var game) ||
                    !game.TryGetProperty("biz", out var b) ||
                    !string.Equals(b.GetString(), biz, StringComparison.OrdinalIgnoreCase))
                    continue;
                var clone = pkg.Clone();
                lock (Gate)
                {
                    PackageCache[biz] = clone;
                    PackageFetched[biz] = DateTime.UtcNow;
                }
                return clone;
            }
        }
        catch
        {
            return null;
        }
        return null;
    }

    private static async Task<string> ComputeMd5Async(string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, true);
        using var md5 = MD5.Create();
        var hash = await md5.ComputeHashAsync(stream, token).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    private static string FinalPath(Plan plan, PackageFile file) =>
        plan.ChunkMode
            ? Path.Combine(plan.Directory, "chunk", file.Name)
            : Path.Combine(plan.Directory, FileNameFromUrl(file.Url));

    private static string PartPath(Plan plan, PackageFile file) => FinalPath(plan, file) + ".mikodl";

    private static string FileNameFromUrl(string url)
    {
        try
        {
            var path = new Uri(url).AbsolutePath;
            var name = Path.GetFileName(path);
            return string.IsNullOrWhiteSpace(name) ? "predownload.bin" : name;
        }
        catch
        {
            return "predownload.bin";
        }
    }

    private static bool HasEnoughSpace(string dir, long total)
    {
        if (total <= 0) return true;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(dir));
            if (string.IsNullOrEmpty(root)) return true;
            var required = (long)(total * 1.166);
            return new DriveInfo(root).AvailableFreeSpace >= required;
        }
        catch
        {
            return true;
        }
    }

    private static void RemovePredownloadMarker(string dir)
    {
        try
        {
            var config = Path.Combine(dir, "config.ini");
            if (!File.Exists(config)) return;
            var lines = File.ReadAllLines(config).Where(x => !x.TrimStart().StartsWith("predownload=", StringComparison.OrdinalIgnoreCase)).ToList();
            File.WriteAllLines(config, lines);
        }
        catch { }
    }

    private static void WritePredownloadMarker(Plan plan, IReadOnlyList<string> languages)
    {
        try
        {
            var config = Path.Combine(plan.Directory, "config.ini");
            if (!File.Exists(config)) return;
            var audio = languages.FirstOrDefault() ?? "";
            var lines = File.ReadAllLines(config).ToList();
            var value = $"{plan.CurrentVersion},{plan.Version},{audio}";
            var replaced = false;
            var inGeneral = false;
            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i].Trim();
                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    inGeneral = line.Equals("[General]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                if (inGeneral && line.StartsWith("predownload=", StringComparison.OrdinalIgnoreCase))
                {
                    lines[i] = "predownload=" + value;
                    replaced = true;
                    break;
                }
            }
            if (!replaced)
            {
                var general = lines.FindIndex(x =>
                    x.Trim().Equals("[General]", StringComparison.OrdinalIgnoreCase));
                if (general >= 0) lines.Insert(general + 1, "predownload=" + value);
            }
            File.WriteAllLines(config, lines);
        }
        catch
        {
            // 写入失败不影响已经完成的下载，下一次启动仍可重新识别文件
        }
    }

    private static string Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
}
