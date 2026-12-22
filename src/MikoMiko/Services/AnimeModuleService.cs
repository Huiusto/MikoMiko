using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MikoMiko.Services;

/// <summary>追番/影视模块里的一个数据源。</summary>
public sealed class AnimeProvider : System.ComponentModel.INotifyPropertyChanged
{
    public string Name { get; set; } = string.Empty;
    public string Home { get; set; } = string.Empty;
    public string Kind { get; set; } = "动漫";
    public string Region { get; set; } = "其他";
    public string Parser { get; set; } = "none";
    public string Search { get; set; } = string.Empty;

    private bool _isUnavailable;
    private bool _isChecking;
    private bool _hasResource;

    /// <summary>换站查询时这个网站没找到/取不到流：标记为不可用（内部缓存与自动换站依据，列表上不再展示红 ✕）。</summary>
    public bool IsUnavailable
    {
        get => _isUnavailable;
        set
        {
            if (_isUnavailable == value) return;
            _isUnavailable = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsUnavailable)));
        }
    }

    /// <summary>正在按作品名检索该站点：条目显示「查询中…」。</summary>
    [JsonIgnore]
    public bool IsChecking
    {
        get => _isChecking;
        set
        {
            if (_isChecking == value) return;
            _isChecking = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsChecking)));
        }
    }

    /// <summary>检索到同名资源（有资源）：来源列表里显示蓝色 ✓。</summary>
    [JsonIgnore]
    public bool HasResource
    {
        get => _hasResource;
        set
        {
            if (_hasResource == value) return;
            _hasResource = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(HasResource)));
        }
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>分类片库里的一个站点条目，直接对应一条公开列表页。</summary>
public sealed class AnimeCatalogSource
{
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string Parser { get; set; } = "generic";
    public string Kind { get; set; } = "动漫";
    public string Region { get; set; } = "其他";
    public string Home { get; set; } = string.Empty;
}

/// <summary>电影 / 电视剧 / 日漫 / 国漫等分类片库。</summary>
public sealed class AnimeCatalogCategory
{
    public string Key { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public List<AnimeCatalogSource> Sources { get; set; } = new();
}

/// <summary>
/// 模块 rules/*.json 里的站点规则源，字段沿用 Predidit/Kazumi 的 Plugin 规则格式
/// （api / type / name / version / baseURL / searchURL / searchList / chapterRoads …），
/// 末尾几个是 MikoMiko 的扩展字段 (｡･ω･｡)ﾉ♡
/// </summary>
public sealed class AnimeSiteRule
{
    public string Api { get; set; } = "1";
    public string Type { get; set; } = "anime";
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;
    public string SearchUrl { get; set; } = string.Empty;
    public string SearchMode { get; set; } = string.Empty;
    public string SearchList { get; set; } = string.Empty;
    public string SearchName { get; set; } = string.Empty;
    public string SearchResult { get; set; } = string.Empty;
    public string ChapterMode { get; set; } = string.Empty;
    public string ChapterRoads { get; set; } = string.Empty;
    public string ChapterResult { get; set; } = string.Empty;
    public string Referer { get; set; } = string.Empty;
    public string UserAgent { get; set; } = string.Empty;
    public string SourceKey { get; set; } = string.Empty;
    public string Parser { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Region { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;
}

/// <summary>模块 catalog/builtin.json 里的一条内置片单条目。</summary>
public sealed class AnimeBuiltinItem
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string PlayUrl { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;
    public string Kind { get; set; } = "动漫";
    public string Region { get; set; } = "其他";
    public string Cover { get; set; } = string.Empty;

    /// <summary>MacCMS 采集接口根；配合 vodId 点击时直接走 ids 接口取线路与选集。</summary>
    public string Api { get; set; } = string.Empty;

    /// <summary>MacCMS 片库里的 vod_id。</summary>
    public string VodId { get; set; } = string.Empty;

    /// <summary>题材关键词（风格筛选用）。</summary>
    public string Genre { get; set; } = string.Empty;
}

/// <summary>随模块包下发的内置片单（内置番剧目录）。</summary>
public sealed class AnimeBuiltinCatalog
{
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;
    public List<AnimeBuiltinItem> Items { get; set; } = new();
}

/// <summary>模块 manifest.json 的结构。</summary>
public sealed class AnimeModuleManifest
{
    public string Name { get; set; } = "追番/影视";
    public string Version { get; set; } = "1.0.0";
    public string UpdatedAt { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Rules { get; set; } = string.Empty;
    public string Catalog { get; set; } = string.Empty;
    public List<AnimeProvider> Providers { get; set; } = new();
    public List<AnimeCatalogCategory> Categories { get; set; } = new();
}

/// <summary>
/// 追番/影视模块的安装、更新和卸载。模块本体是独立 zip，
/// 安装后在应用数据目录 modules\anime 下解压，卸载时整目录删除。
/// 模块包思路：manifest 声明数据源（LibreTV 式聚合配置），rules/ 是 Kazumi 式规则源，
/// catalog/builtin.json 是内置片单，covers/ 是随包下发的自绘封面。
/// </summary>
public sealed class AnimeModuleService
{
    public const string AssetName = "MikoMiko-AnimeModule.zip";

    // 下载 / 拷贝阶段在总进度里的区间：0.03 → 0.66
    private const double TransferStart = 0.03;
    private const double TransferEnd = 0.66;
    // 解压阶段：0.68 → 0.90
    private const double ExtractStart = 0.68;
    private const double ExtractEnd = 0.90;

    private static readonly HttpClient Http = CreateHttpClient();
    private readonly string _root;
    private readonly string _manifestPath;
    private List<AnimeSiteRule> _rules = new();
    private List<AnimeBuiltinItem> _builtin = new();

    public AnimeModuleService(string? root = null)
    {
        _root = root ?? Path.Combine(SettingsService.DataDirectory, "modules", "anime");
        _manifestPath = Path.Combine(_root, "manifest.json");
    }

    public string Root => _root;
    public bool IsInstalled => File.Exists(_manifestPath);
    public AnimeModuleManifest? Manifest { get; private set; }
    public IReadOnlyList<AnimeProvider> Providers
        => Manifest?.Providers ?? (IReadOnlyList<AnimeProvider>)Array.Empty<AnimeProvider>();

    /// <summary>模块 rules/*.json 里声明的站点规则源（Kazumi Plugin 风格）。</summary>
    public IReadOnlyList<AnimeSiteRule> Rules => _rules;

    /// <summary>模块 catalog/builtin.json 里随包下发的内置片单。</summary>
    public IReadOnlyList<AnimeBuiltinItem> Builtin => _builtin;

    /// <summary>读取模块配置；模块未安装或配置损坏时返回 false。</summary>
    public bool TryLoad()
    {
        if (!File.Exists(_manifestPath))
        {
            ResetLoaded();
            return false;
        }

        try
        {
            var json = File.ReadAllText(_manifestPath);
            var manifest = JsonSerializer.Deserialize<AnimeModuleManifest>(json, JsonOptions);
            if (manifest is null || manifest.Providers.Count == 0)
            {
                ResetLoaded();
                return false;
            }
            Manifest = manifest;
            LoadResources();
            return true;
        }
        catch
        {
            ResetLoaded();
            return false;
        }
    }

    /// <summary>读取安装目录里随包附带的 anime-module.zip 的 manifest 版本；读不到返回 null。</summary>
    public static string? ReadBundledVersion()
    {
        try
        {
            var bundled = Path.Combine(AppContext.BaseDirectory, "anime-module.zip");
            if (!File.Exists(bundled))
                bundled = Path.Combine(AppContext.BaseDirectory, "Assets", "Anime", "anime-module.zip");
            if (!File.Exists(bundled)) return null;
            using var archive = ZipFile.OpenRead(bundled);
            var entry = archive.GetEntry("manifest.json");
            if (entry is null) return null;
            using var reader = new StreamReader(entry.Open());
            var manifest = JsonSerializer.Deserialize<AnimeModuleManifest>(reader.ReadToEnd(), JsonOptions);
            return manifest?.Version;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>已安装模块的版本是否低于随包版本（软件升级后自动用新模块包替换旧模块）。</summary>
    public bool HasBundledUpdate()
    {
        var installed = Manifest?.Version;
        var bundled = ReadBundledVersion();
        if (string.IsNullOrWhiteSpace(installed) || string.IsNullOrWhiteSpace(bundled)) return false;
        return Version.TryParse(installed, out var current) &&
               Version.TryParse(bundled, out var next) &&
               next > current;
    }

    /// <summary>
    /// 下载并安装模块。优先从当前版本的 GitHub Release 直接下载独立模块包（不走限流的 API），
    /// 失败时回退到安装目录里随包附带的 anime-module.zip，保证离线也能安装。
    /// 进度是真实的：传输阶段按字节、解压阶段按条目数上报 (๑•̀ㅂ•́)و✧
    /// </summary>
    public async Task<bool> InstallAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default,
        bool preferBundled = false)
    {
        Directory.CreateDirectory(SettingsService.DataDirectory);
        var tempZip = Path.Combine(Path.GetTempPath(), "MikoMiko-AnimeModule-" + Guid.NewGuid().ToString("N") + ".zip");
        var staging = _root + ".new";

        try
        {
            progress?.Report(0.02);
            var downloaded = !preferBundled && await TryDownloadReleaseAssetAsync(tempZip, progress, cancellationToken)
                .ConfigureAwait(false);

            if (!downloaded)
            {
                var bundled = Path.Combine(AppContext.BaseDirectory, "anime-module.zip");
                if (!File.Exists(bundled))
                    bundled = Path.Combine(AppContext.BaseDirectory, "Assets", "Anime", "anime-module.zip");
                if (!File.Exists(bundled))
                    throw new FileNotFoundException("没有找到可用的追番/影视模块包。", bundled);

                progress?.Report(TransferStart);
                await CopyFileAsync(bundled, tempZip, progress, cancellationToken).ConfigureAwait(false);
            }

            progress?.Report(ExtractStart);
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            Directory.CreateDirectory(staging);
            ExtractSafely(tempZip, staging, progress, cancellationToken);

            var stagedManifest = Path.Combine(staging, "manifest.json");
            if (!File.Exists(stagedManifest))
                throw new InvalidDataException("模块包缺少 manifest.json。");

            progress?.Report(0.93);
            // 先校验 manifest，再替换现有目录，避免装上一份坏模块。
            var probe = JsonSerializer.Deserialize<AnimeModuleManifest>(File.ReadAllText(stagedManifest), JsonOptions);
            if (probe is null || probe.Providers.Count == 0)
                throw new InvalidDataException("模块包里的数据源配置无效。");

            progress?.Report(0.96);
            if (Directory.Exists(_root))
            {
                try
                {
                    Directory.Delete(_root, recursive: true);
                }
                catch
                {
                    // 旧模块文件被占用时，至少先移除 manifest，让界面回到未安装状态。
                    TryDeleteFile(_manifestPath);
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_root)!);
            Directory.Move(staging, _root);
            Manifest = probe;
            LoadResources();
            progress?.Report(1.0);
            return true;
        }
        finally
        {
            if (File.Exists(tempZip)) TryDeleteFile(tempZip);
            if (Directory.Exists(staging))
            {
                try { Directory.Delete(staging, recursive: true); } catch { }
            }
        }
    }

    /// <summary>卸载模块：删除独立模块目录，不影响主程序数据。</summary>
    public void Uninstall()
    {
        ResetLoaded();
        if (!Directory.Exists(_root)) return;

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // 被占用时先删 manifest，让页面立即回到下载引导状态。
            TryDeleteFile(_manifestPath);
        }
    }

    private void ResetLoaded()
    {
        Manifest = null;
        _rules = new List<AnimeSiteRule>();
        _builtin = new List<AnimeBuiltinItem>();
    }

    /// <summary>
    /// 读取随模块包下发的规则源与内置片单：
    /// rules/*.json（单条损坏只跳过该条）与 catalog/builtin.json。
    /// </summary>
    private void LoadResources()
    {
        _rules = new List<AnimeSiteRule>();
        _builtin = new List<AnimeBuiltinItem>();

        try
        {
            var rulesDir = Path.Combine(_root, "rules");
            if (Directory.Exists(rulesDir))
            {
                foreach (var file in Directory.GetFiles(rulesDir, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        var rule = JsonSerializer.Deserialize<AnimeSiteRule>(File.ReadAllText(file), JsonOptions);
                        if (rule is not null &&
                            (!string.IsNullOrWhiteSpace(rule.Name) || !string.IsNullOrWhiteSpace(rule.BaseUrl)))
                            _rules.Add(rule);
                    }
                    catch
                    {
                        // 单条规则写坏了就跳过它，别连累整个模块 (｡•́︿•̀｡)
                    }
                }
            }

            var catalogPath = Path.Combine(_root, "catalog", "builtin.json");
            if (File.Exists(catalogPath))
            {
                var catalog = JsonSerializer.Deserialize<AnimeBuiltinCatalog>(File.ReadAllText(catalogPath), JsonOptions);
                if (catalog?.Items is not null)
                {
                    _builtin = catalog.Items
                        .Where(i => !string.IsNullOrWhiteSpace(i.Title) && !string.IsNullOrWhiteSpace(i.Url))
                        .ToList();
                }
            }
        }
        catch
        {
            // 资源文件缺失时保持空列表即可，数据源依旧可用。
        }
    }

    private async Task<bool> TryDownloadReleaseAssetAsync(string target, IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        try
        {
            // 直接走 Release 资产的下载地址，省掉 api.github.com 的匿名限流；
            // 资产还没上传时这里会 404，自然回退到随包的本地模块包。
            var url = $"https://github.com/Huiusto/MikoMiko/releases/download/v{AppInfo.Version}/{AssetName}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd("application/octet-stream");
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return false;

            var total = response.Content.Headers.ContentLength ?? 0;
            progress?.Report(TransferStart);
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var destination = File.Create(target);
            var buffer = new byte[81920];
            long read = 0;
            while (true)
            {
                var count = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (count <= 0) break;
                await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                read += count;
                if (total > 0)
                    progress?.Report(TransferStart + Math.Clamp(read * 1.0 / total, 0, 1) * (TransferEnd - TransferStart));
            }

            return new FileInfo(target).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static void ExtractSafely(string zipPath, string destinationRoot, IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var rootFull = Path.GetFullPath(destinationRoot);
        var total = Math.Max(1, archive.Entries.Count);
        var index = 0;
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(entry.Name) && string.IsNullOrWhiteSpace(entry.FullName)) continue;
            var target = Path.GetFullPath(Path.Combine(destinationRoot, entry.FullName));
            if (!target.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("模块包包含非法路径。");
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(target);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, overwrite: true);
            }

            index++;
            progress?.Report(ExtractStart + (ExtractEnd - ExtractStart) * index / total);
        }
    }

    private static async Task CopyFileAsync(string source, string target, IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        await using var input = File.OpenRead(source);
        await using var output = File.Create(target);
        var total = input.Length;
        var buffer = new byte[81920];
        long read = 0;
        while (true)
        {
            var count = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (count <= 0) break;
            await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            read += count;
            if (total > 0)
                progress?.Report(TransferStart + Math.Clamp(read * 1.0 / total, 0, 1) * (TransferEnd - TransferStart));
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
            // 卸载失败会在下次启动时重试。
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"MikoMiko/{AppInfo.Version} (Windows)");
        return client;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}