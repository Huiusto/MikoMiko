using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MikoMiko.Services;

/// <summary>规则类型：CMS 采集（MacCMS 接口）、网页解析（HTML 站点）、JSON 接口。</summary>
public static class AnimeCustomRuleTypes
{
    public const string Maccms = "maccms";
    public const string Html = "html";
    public const string Json = "json";

    public static readonly string[] All = { Maccms, Html, Json };

    public static string Label(string type) => type switch
    {
        Maccms => "CMS 采集",
        Html => "网页解析",
        Json => "JSON 接口",
        _ => "未知",
    };
}

/// <summary>用户在「追番/影视」里自定义的一条数据源规则。</summary>
public sealed class AnimeCustomRule : System.ComponentModel.INotifyPropertyChanged
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    private string _name = string.Empty;
    /// <summary>规则名称（列表与来源标注用）。</summary>
    public string Name
    {
        get => _name;
        set { _name = value; OnPropertyChanged(nameof(Name)); }
    }

    private string _type = AnimeCustomRuleTypes.Maccms;
    /// <summary>类型：CMS 采集 / 网页解析 / JSON 接口。</summary>
    public string Type
    {
        get => _type;
        set { _type = value; OnPropertyChanged(nameof(Type)); OnPropertyChanged(nameof(TypeLabel)); }
    }

    private string _url = string.Empty;
    /// <summary>地址 URL（必填，http/https）。CMS 采集填接口根；网页/JSON 填列表或搜索地址，可用 {q} 占位关键词。</summary>
    public string Url
    {
        get => _url;
        set { _url = value; OnPropertyChanged(nameof(Url)); }
    }

    private string _category = string.Empty;
    /// <summary>可选分类标签（动漫 / 电影 / 电视剧 等），用于筛选与来源标注。</summary>
    public string Category
    {
        get => _category;
        set { _category = value; OnPropertyChanged(nameof(Category)); }
    }

    private string _parameter = string.Empty;
    /// <summary>可选附加参数（如固定分类 id、分页参数等，按站点规则填写）。</summary>
    public string Parameter
    {
        get => _parameter;
        set { _parameter = value; OnPropertyChanged(nameof(Parameter)); }
    }

    private string _regex = string.Empty;
    /// <summary>可选匹配正则（网页解析时从页面里提取标题 / 链接 / 封面的补充规则）。</summary>
    public string Regex
    {
        get => _regex;
        set { _regex = value; OnPropertyChanged(nameof(Regex)); }
    }

    private bool _enabled = true;
    /// <summary>启用后纳入搜索、分类与播放源解析流程。</summary>
    public bool Enabled
    {
        get => _enabled;
        set { _enabled = value; OnPropertyChanged(nameof(Enabled)); }
    }

    /// <summary>是否为应用内置默认规则（可启停 / 编辑 / 删除，删除后可恢复默认）。</summary>
    public bool Builtin { get; set; }

    /// <summary>内置规则被用户删除后的隐藏标记；保留记录以便「恢复默认」还原。</summary>
    public bool Deleted { get; set; }

    /// <summary>实测不可用（站点黑洞 / 客户端渲染无静态路径 / 安全验证拦截）：保留在列表并标红，不接入聚合，不伪造结果。</summary>
    public bool Unavailable { get; set; }

    /// <summary>该规则的实测状态说明（可用/不可用原因），在规则列表里展示。</summary>
    public string StatusText { get; set; } = string.Empty;

    /// <summary>站点解析器 key（maccms / module-poster / generic / manmankan / silidm / custom-json 等）；留空时按 Type 推导。</summary>
    public string Parser { get; set; } = string.Empty;

    /// <summary>搜索地址模板（含 {q} 占位）；留空时按类型与首页地址推导。</summary>
    public string SearchUrl { get; set; } = string.Empty;

    public string Note { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime UpdatedAt { get; set; } = DateTime.Now;

    [JsonIgnore] public string TypeLabel => AnimeCustomRuleTypes.Label(Type);

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
}

/// <summary>
/// 自定义规则的本地持久化与校验。规则文件与追番收藏、弹幕同放用户数据目录（settings.json 同级），
/// 重启不丢；启用的规则会转成现有数据源（AnimeProvider）接入首页聚合、站内搜索与回退解析链路。
/// </summary>
public sealed class AnimeCustomRuleService
{
    private readonly string _path;
    private readonly List<AnimeCustomRule> _rules;
    private static readonly HttpClient Http = CreateHttpClient();

    public AnimeCustomRuleService(string? path = null)
    {
        _path = path ?? Path.Combine(SettingsService.DataDirectory, "anime-custom-rules.json");
        _rules = Load();
    }

    public event Action? Changed;

    /// <summary>面板与聚合使用的规则（已剔除被删除的内置规则）。</summary>
    public IReadOnlyList<AnimeCustomRule> Rules => _rules.Where(r => !r.Deleted).ToList();

    public AnimeCustomRule? Get(string id) => _rules.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>内置默认采集源（均经 ac=videolist 探测返回 200 且含 vod 列表字段；失效源不收录）。</summary>
    public static IReadOnlyList<AnimeCustomRule> BuiltinDefaults() => new List<AnimeCustomRule>
    {
        Builtin("mdzy", "魔都资源", "https://www.mdzyapi.com/api.php/provide/vod/", "maccms", string.Empty, false, "可用：MacCMS 采集接口，搜索/片库已接入"),
        Builtin("360zy", "360资源", "https://360zy.com/api.php/provide/vod/", "maccms", string.Empty, false, "可用：MacCMS 采集接口，搜索/片库已接入"),
        Builtin("baidu", "百度资源", "https://api.apibdzy.com/api.php/provide/vod/", "maccms", string.Empty, false, "可用：MacCMS 采集接口，搜索/片库已接入"),
        Builtin("guangsu", "光速资源", "https://api.guangsuapi.com/api.php/provide/vod/", "maccms", string.Empty, false, "可用：MacCMS 采集接口，搜索/片库已接入"),
        Builtin("haohua", "豪华资源", "https://hhzyapi.com/api.php/provide/vod/", "maccms", string.Empty, false, "可用：MacCMS 采集接口，搜索/片库已接入"),
        Builtin("hongniu", "红牛资源", "https://www.hongniuzy2.com/api.php/provide/vod/", "maccms", string.Empty, false, "可用：MacCMS 采集接口，搜索/片库已接入"),
        Builtin("huya", "虎牙资源", "https://www.huyaapi.com/api.php/provide/vod/", "maccms", string.Empty, false, "可用：MacCMS 采集接口，搜索/片库已接入"),
        Builtin("jyzy", "金鹰资源", "https://jyzyapi.com/api.php/provide/vod/", "maccms", string.Empty, false, "可用：MacCMS 采集接口，搜索/片库已接入"),
        Builtin("lzizy", "量子资源", "https://lzizy.net/api.php/provide/vod/", "maccms", string.Empty, false, "可用：MacCMS 采集接口，搜索/片库已接入"),
        Builtin("niuniu", "牛牛资源", "https://api.niuniuzy.me/api.php/provide/vod/", "maccms", string.Empty, false, "可用：MacCMS 采集接口，片库已接入（搜索被 Cloudflare 拦截）"),
        Builtin("shandian", "闪电资源", "https://sdzyapi.com/api.php/provide/vod/", "maccms", string.Empty, false, "可用：MacCMS 采集接口，搜索/片库已接入"),
        Builtin("wujin", "无尽资源", "https://api.wujinapi.me/api.php/provide/vod/", "maccms", string.Empty, false, "可用：MacCMS 采集接口，片库已接入（搜索被 Cloudflare 拦截）"),
        Builtin("zuid", "最大资源", "https://api.zuidapi.com/api.php/provide/vod/", "maccms", string.Empty, false, "可用：MacCMS 采集接口，片库已接入（搜索被 Cloudflare 拦截）"),

        // —— 网页 / 站点解析源（仅保留 2026-12-21 实测可用的站点；不可用源不再收录）——
        Builtin("yhdmtv", "樱花TV", "https://www.yhdmtv.cc/", "custom-json",
            "https://www.yhdmtv.cc/om-search/api?q={q}&page=1", false,
            "可用：搜索 JSON 接口已接入，播放走站内解析"),
        Builtin("silidm", "电影先生", "https://silidm.com/", "silidm",
            "https://silidm.com/search/{q}-------------.html", false,
            "可用：新苹果 CMS 模板解析，播放页 player_aaaa 直链 m3u8"),
        Builtin("manmankan", "漫漫看", "https://www.manmankan.com/dy2013/dianshiju/dalu/", "manmankan", string.Empty, false,
            "可用：列表/播放沿用既有漫漫看解析器（站点无搜索接口）"),
    };

    /// <summary>0.1.97 起下线的内置规则 key（实测不可用）：旧版本地保存里残留的这些项加载时直接过滤，不再展示。</summary>
    private static readonly HashSet<string> RemovedBuiltinKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "zhuidm", "superpix", "vcinema", "milace", "mhys",
    };

    /// <summary>下线内置规则对应的站点 host（兜底按域名过滤旧保存残留）。</summary>
    private static readonly HashSet<string> RemovedBuiltinHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "zhuidm.net", "superpix.com.cn", "vcinema.cn", "milace.cn", "mh-ys.cc",
    };

    private static AnimeCustomRule Builtin(string key, string name, string url, string parser,
        string searchUrl, bool unavailable, string status) => new()
    {
        Id = "builtin-" + key,
        Builtin = true,
        Enabled = true,
        Name = name,
        Type = parser == "maccms" ? AnimeCustomRuleTypes.Maccms
            : parser == "custom-json" ? AnimeCustomRuleTypes.Json : AnimeCustomRuleTypes.Html,
        Url = url,
        Category = "影视",
        Parser = parser,
        SearchUrl = searchUrl,
        Unavailable = unavailable,
        StatusText = status,
        Note = "内置默认数据源，可启停 / 编辑 / 删除，删除后可在面板恢复默认。",
    };

    /// <summary>字段校验；返回是否通过与提示信息（中文）。</summary>
    public static bool Validate(AnimeCustomRule rule, out string message)
    {
        if (string.IsNullOrWhiteSpace(rule.Name))
        {
            message = "请填写规则名称。";
            return false;
        }
        if (!AnimeCustomRuleTypes.All.Contains(rule.Type, StringComparer.OrdinalIgnoreCase))
        {
            message = "请选择规则类型（CMS 采集 / 网页解析 / JSON 接口）。";
            return false;
        }
        if (string.IsNullOrWhiteSpace(rule.Url))
        {
            message = "请填写地址 URL。";
            return false;
        }
        if (!Uri.TryCreate(rule.Url.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            message = "地址必须是 http:// 或 https:// 开头的有效网址。";
            return false;
        }
        if (!string.IsNullOrWhiteSpace(rule.Regex))
        {
            try
            {
                _ = new Regex(rule.Regex.Trim());
            }
            catch (ArgumentException ex)
            {
                message = $"匹配正则格式不正确：{ex.Message}";
                return false;
            }
        }
        message = "校验通过。";
        return true;
    }

    /// <summary>保存（新增或更新）；先做字段校验，返回是否成功与提示。</summary>
    public (bool Ok, string Message) Save(AnimeCustomRule rule)
    {
        if (!Validate(rule, out var message)) return (false, message);

        var existing = Get(rule.Id);
        if (existing is null)
        {
            rule.Id = string.IsNullOrWhiteSpace(rule.Id) ? Guid.NewGuid().ToString("N") : rule.Id;
            _rules.Add(rule);
        }
        else
        {
            existing.Name = rule.Name.Trim();
            existing.Type = rule.Type;
            existing.Url = rule.Url.Trim();
            existing.Category = rule.Category.Trim();
            existing.Parameter = rule.Parameter.Trim();
            existing.Regex = rule.Regex.Trim();
            // 编辑表单不包含启用开关：保留原有的启用 / 停用状态，避免编辑后被误重置为启用。
            existing.Note = rule.Note;
            existing.UpdatedAt = DateTime.Now;
        }
        Save();
        Changed?.Invoke();
        return (true, message);
    }

    public void Remove(string id)
    {
        var rule = Get(id);
        if (rule is null) return;
        if (rule.Builtin)
        {
            // 内置规则删除后保留隐藏标记，以便恢复默认；用户自建规则直接移除。
            rule.Deleted = true;
            rule.Enabled = false;
        }
        else
        {
            _rules.Remove(rule);
        }
        Save();
        Changed?.Invoke();
    }

    /// <summary>把所有内置规则还原为默认状态（启用、字段复位、取消删除）；用户自建规则保持不变。</summary>
    public void RestoreDefaults()
    {
        foreach (var def in BuiltinDefaults())
        {
            var existing = Get(def.Id);
            if (existing is null)
            {
                _rules.Add(def);
            }
            else
            {
                existing.Deleted = false;
                existing.Enabled = true;
                existing.Name = def.Name;
                existing.Type = def.Type;
                existing.Url = def.Url;
                existing.Category = def.Category;
                existing.Parameter = string.Empty;
                existing.Regex = string.Empty;
                existing.Parser = def.Parser;
                existing.SearchUrl = def.SearchUrl;
                existing.Unavailable = def.Unavailable;
                existing.StatusText = def.StatusText;
                existing.Note = def.Note;
                existing.UpdatedAt = DateTime.Now;
            }
        }
        Save();
        Changed?.Invoke();
    }

    public void SetEnabled(string id, bool enabled)
    {
        var rule = Get(id);
        if (rule is null || rule.Enabled == enabled) return;
        rule.Enabled = enabled;
        rule.UpdatedAt = DateTime.Now;
        Save();
        Changed?.Invoke();
    }

    /// <summary>把启用中的规则转成现有数据源，接入首页聚合 / 搜索 / 回退解析链路；实测不可用的源不接入，避免伪造结果。</summary>
    public List<AnimeProvider> ToProviders()
    {
        var result = new List<AnimeProvider>();
        foreach (var rule in _rules.Where(r => r.Enabled && !r.Deleted && !r.Unavailable))
        {
            var home = rule.Url.Trim();
            if (string.IsNullOrWhiteSpace(home)) continue;
            var parser = string.IsNullOrWhiteSpace(rule.Parser)
                ? rule.Type switch
                {
                    AnimeCustomRuleTypes.Maccms => "maccms",
                    AnimeCustomRuleTypes.Json => "custom-json",
                    _ => "generic",
                }
                : rule.Parser.Trim();
            result.Add(new AnimeProvider
            {
                Name = rule.Name.Trim(),
                Home = home,
                Kind = string.IsNullOrWhiteSpace(rule.Category) ? "影视" : rule.Category.Trim(),
                Region = "其他",
                Parser = parser,
                Search = string.IsNullOrWhiteSpace(rule.SearchUrl)
                    ? BuildSearchUrl(rule.Type, home)
                    : rule.SearchUrl.Trim(),
            });
        }
        return result;
    }

    /// <summary>按类型拼搜索地址模板：{q} 会在站内搜索时替换成关键词。</summary>
    private static string BuildSearchUrl(string type, string home)
    {
        if (type == AnimeCustomRuleTypes.Maccms)
        {
            return home.Contains('?', StringComparison.Ordinal)
                ? home.TrimEnd('&') + "&wd={q}"
                : home.TrimEnd('/') + "/?ac=videolist&wd={q}";
        }
        // 网页 / JSON：地址里自带 {q} 就直接用；否则原样作为列表入口。
        return home.Contains("{q}", StringComparison.OrdinalIgnoreCase) ? home : home;
    }

    /// <summary>保存后做一次可达性与可解析性探测，返回中文结果提示。</summary>
    public async Task<string> ProbeAsync(AnimeCustomRule rule, CancellationToken cancellationToken = default)
    {
        if (!Validate(rule, out var message)) return message;

        var probeUrl = rule.Type == AnimeCustomRuleTypes.Maccms
            ? (rule.Url.Contains('?', StringComparison.Ordinal)
                ? rule.Url.TrimEnd('&') + "&ac=videolist&pg=1"
                : rule.Url.TrimEnd('/') + "/?ac=videolist&pg=1")
            : rule.Url.Replace("{q}", Uri.EscapeDataString("电影"), StringComparison.OrdinalIgnoreCase);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, probeUrl);
            request.Headers.Accept.ParseAdd(rule.Type == AnimeCustomRuleTypes.Maccms || rule.Type == AnimeCustomRuleTypes.Json
                ? "application/json, text/plain, */*"
                : "text/html,application/xhtml+xml");
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return $"探测失败：站点返回 HTTP {(int)response.StatusCode}。";

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (body.Length == 0) return "探测失败：站点没有返回内容。";

            if (rule.Type == AnimeCustomRuleTypes.Maccms || rule.Type == AnimeCustomRuleTypes.Json)
            {
                var count = CountJsonEntries(body);
                return count >= 0
                    ? $"探测通过：接口返回 {count} 条内容。"
                    : "探测失败：返回体不是预期的 JSON 列表结构。";
            }

            var hasAnchor = Regex.IsMatch(body, "<a\\b", RegexOptions.IgnoreCase);
            var hasImage = Regex.IsMatch(body, "<img\\b", RegexOptions.IgnoreCase);
            return hasAnchor && hasImage
                ? "探测通过：页面包含可解析的链接与封面。"
                : "探测警告：页面里没找到明显的链接或封面，解析结果可能为空。";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"探测失败：{ex.Message}";
        }
    }

    private static int CountJsonEntries(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            JsonElement array;
            if (root.ValueKind == JsonValueKind.Array) array = root;
            else if (!root.TryGetProperty("list", out array) &&
                     !root.TryGetProperty("hits", out array) &&
                     !root.TryGetProperty("data", out array) &&
                     !root.TryGetProperty("result", out array))
                return -1;
            return array.ValueKind == JsonValueKind.Array ? array.GetArrayLength() : -1;
        }
        catch
        {
            return -1;
        }
    }

    private List<AnimeCustomRule> Load()
    {
        var persisted = new List<AnimeCustomRule>();
        try
        {
            if (File.Exists(_path))
            {
                var json = File.ReadAllText(_path);
                persisted = JsonSerializer.Deserialize<List<AnimeCustomRule>>(json, JsonOptions) ?? new List<AnimeCustomRule>();
            }
        }
        catch
        {
            persisted = new List<AnimeCustomRule>();
        }

        var result = new List<AnimeCustomRule>();
        var byId = persisted
            .Where(i => !string.IsNullOrWhiteSpace(i.Name) && !string.IsNullOrWhiteSpace(i.Url))
            .GroupBy(i => i.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        // 内置默认规则：套用用户保存的启停 / 编辑 / 删除覆盖，缺失则补默认。
        foreach (var def in BuiltinDefaults())
        {
            if (byId.TryGetValue(def.Id, out var saved))
            {
                saved.Builtin = true;
                // 解析器 / 搜索模板 / 可用性与状态属于内置元数据，随版本更新同步；用户的启停、改名、改地址保留。
                saved.Parser = def.Parser;
                saved.SearchUrl = def.SearchUrl;
                saved.Unavailable = def.Unavailable;
                saved.StatusText = def.StatusText;
                result.Add(saved);
                byId.Remove(def.Id);
            }
            else
            {
                result.Add(def);
            }
        }

        // 其余为用户自建规则；与内置默认源同站点的旧示例规则视为重复，由内置源替代，不再重复展示。
        var builtinHosts = BuiltinDefaults()
            .Select(d => HostOf(d.Url))
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in byId.Values)
        {
            // 0.1.97 下线的内置规则：旧版本地保存里若残留，加载时直接过滤掉，不进列表、不接入聚合。
            if (entry.Builtin)
            {
                var key = entry.Id.StartsWith("builtin-", StringComparison.OrdinalIgnoreCase) ? entry.Id["builtin-".Length..] : entry.Id;
                if (RemovedBuiltinKeys.Contains(key) || RemovedBuiltinHosts.Contains(HostOf(entry.Url))) continue;
            }
            if (builtinHosts.Contains(HostOf(entry.Url))) continue;
            result.Add(entry);
        }
        return result.OrderBy(i => i.CreatedAt).ToList();
    }

    private static string HostOf(string url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) ? uri.Host : string.Empty;

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_rules, new JsonSerializerOptions
            {
                WriteIndented = true,
            }));
            File.Move(temp, _path, true);
        }
        catch
        {
            // 写入失败不影响浏览，下一次保存会重试。
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36");
        return client;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
