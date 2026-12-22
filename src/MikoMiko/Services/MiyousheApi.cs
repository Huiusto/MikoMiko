using MikoMiko.Models;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MikoMiko.Services;

/// <summary>米游社社区接口封装（公开接口，参考 TeyvatGuide 的实现方式）。</summary>
public sealed class MiyousheApi
{
    private const string WebHomeUrl = "https://bbs-api-static.miyoushe.com/apihub/wapi/webHome";
    private const string PostApi = "https://bbs-api.miyoushe.com/post/wapi";
    private const string PainterApi = "https://bbs-api.miyoushe.com/painter/wapi";
    private const string UserApi = "https://bbs-api.miyoushe.com/user/wapi";
    private const string X4Salt = "xV8v4Qu54lUKrEYFZkJhB8cuOh9Asafs";
    private static readonly string DeviceId = Guid.NewGuid().ToString("N");

    private readonly HttpClient _http;
    private readonly string _cookie;

    public MiyousheApi(string cookie = "", string quality = "720P")
    {
        _cookie = cookie ?? string.Empty;
        Quality = string.IsNullOrWhiteSpace(quality) ? "720P" : quality;
        _http = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
        _http.DefaultRequestHeaders.Referrer = new Uri("https://www.miyoushe.com/");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://www.miyoushe.com");
        if (!string.IsNullOrWhiteSpace(cookie))
        {
            _http.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", cookie);
        }
    }

    public string Quality { get; set; }

    /// <summary>作者粉丝数（公开接口，无需 Cookie）：achieve.followed_cnt。</summary>
    public async Task<string> GetAuthorFansAsync(string uid, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(uid)) return "";
        try
        {
            using var response = await _http.GetAsync(
                $"https://bbs-api.miyoushe.com/user/wapi/getUserFullInfo?uid={Uri.EscapeDataString(uid)}", ct);
            if (!response.IsSuccessStatusCode) return "";
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = document.RootElement;
            if (root.TryGetProperty("retcode", out var code) && code.GetInt32() != 0) return "";
            var info = root.GetProperty("data").GetProperty("user_info");
            if (!info.TryGetProperty("achieve", out var achieve)) return "";
            var value = Str(achieve, "followed_cnt");
            return FormatCount(int.TryParse(value, out var number) ? number : 0);
        }
        catch
        {
            return "";
        }
    }

    // ---------------------------------------------------------------- 账号操作（需 Cookie）

    public bool HasCookie => !string.IsNullOrWhiteSpace(_cookie);

    /// <summary>当前 Cookie（只读），用于复用登录态读取公开战绩。</summary>
    public string Cookie => _cookie;

    /// <summary>
    /// 点赞（同步到当前 Cookie 对应的米游社账号）。
    /// 官方的 post/wapi/likePost 已下线，现网是 apihub/api/upvotePost 且需要网页端 DS 签名，
    /// 这里转交给隐藏 WebView2 借用站点自身签名器完成，cancel 表示取消点赞。
    /// </summary>
    public Task<bool> LikePostAsync(string postId, bool cancel = false, CancellationToken ct = default)
        => WebLikeService.LikeAsync(postId, cancel, _cookie);

    /// <summary>收藏 / 取消收藏。官方收藏与取消收藏共用 post/wapi/collectPost，body 用 is_cancel 区分。</summary>
    public Task<bool> FavoritePostAsync(string postId, bool cancel = false, CancellationToken ct = default)
        => PostActionAsync("collectPost", postId, cancel, ct);

    /// <summary>
    /// 发表评论（同步到米游社）。官方网页端在 post/wapi/releaseReply，
    /// 需要 post_id、content、structured_content（Quill delta JSON）和 reply_id（一级评论为 0）。
    /// </summary>
    public async Task<(bool Ok, string Message)> ReleaseReplyAsync(string postId, string content, string replyId = "0",
        CancellationToken ct = default)
    {
        if (!HasCookie) return (false, "请先在「我的」扫码登录米游社");
        if (string.IsNullOrWhiteSpace(postId) || string.IsNullOrWhiteSpace(content))
            return (false, "评论内容不能为空");

        try
        {
            var text = content.Trim();
            // 米游社的 structured_content 是 Quill delta 的 ops 数组字符串，而不是 {"ops":…} 包装对象。
            var delta = JsonSerializer.Serialize(new object[]
            {
                new { insert = text + "\n" },
            });

            var rid = long.TryParse(replyId, out var parsedReplyId) ? parsedReplyId : 0L;
            // 顶层评论不携带 reply_id，回复评论才携带；传 0 会被服务端判为无效参数。
            var payloadMap = new Dictionary<string, object>
            {
                ["post_id"] = postId,
                ["content"] = text,
                ["structured_content"] = delta,
            };
            if (rid > 0) payloadMap["reply_id"] = rid;
            var payload = JsonSerializer.Serialize(payloadMap);

            var url = $"{PostApi}/releaseReply";
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            // 评论与合集同属网页端 wapi：client_type 4、2.102.0 网页盐，且 DS 只对 t/r 计算。
            AddCollectionHeaders(request, string.Empty);

            var response = await _http.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var code = root.TryGetProperty("retcode", out var c) && c.ValueKind == JsonValueKind.Number
                ? c.GetInt32() : -1;
            var message = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                ? m.GetString() ?? string.Empty : string.Empty;

            return code == 0
                ? (true, "评论已发布并同步到米游社")
                : (false, string.IsNullOrWhiteSpace(message) ? $"发布失败（{code}）" : message);
        }
        catch (Exception ex)
        {
            return (false, "发布失败：" + ex.Message);
        }
    }

    private async Task<bool> PostActionAsync(string action, string postId, bool cancel = false, CancellationToken ct = default)
    {
        if (!HasCookie || string.IsNullOrWhiteSpace(postId)) return false;

        try
        {
            var url = $"{PostApi}/{action}?post_id={postId}";
            var body = JsonSerializer.Serialize(new
            {
                post_id = postId,
                is_cancel = cancel,
            });
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            AddX4Headers(request, $"post_id={postId}", body);
            var response = await _http.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return doc.RootElement.TryGetProperty("retcode", out var code)
                   && code.ValueKind == JsonValueKind.Number
                   && code.GetInt32() == 0;
        }
        catch
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- 首页

    /// <summary>首页推荐（webHome → recommended_posts）。</summary>
    public async Task<IReadOnlyList<FeedItem>> GetRecommendedAsync(int gids, int size = 24, CancellationToken ct = default)
    {
        var url = $"{WebHomeUrl}?gids={gids}&page_size={size}";
        var root = await GetJsonAsync(url, ct);
        var list = Obj(Obj(root, "data"), "recommended_posts");

        var items = new List<FeedItem>();
        foreach (var element in Items(list))
        {
            var item = ParseHomeItem(element);
            if (item is not null) items.Add(item);
        }

        return items;
    }

    /// <summary>官方资讯流（getNewsList）：只返回米游社官方发布的公告 / 活动 / 资讯。</summary>
    public async Task<IReadOnlyList<FeedItem>> GetOfficialPostsAsync(IEnumerable<int> gameIds, int pageSize = 16,
        CancellationToken ct = default)
    {
        var items = new List<FeedItem>();
        var tasks = gameIds
            .SelectMany(gid => new[] { 1, 2, 3 }.Select(type => FetchOfficialAsync(gid, type, pageSize, ct)))
            .ToArray();
        foreach (var list in await Task.WhenAll(tasks)) items.AddRange(list);

        return items
            .GroupBy(i => i.PostId)
            .Select(g => g.OrderByDescending(i => i.CreatedAt).First())
            .OrderByDescending(i => i.CreatedAt)
            .Take(48)
            .ToList();
    }

    // ---------------------------------------------------------------- 帖子分区 / 版块

    private static readonly (int Id, string Name, string Accent, (int Id, string Name)[] Boards)[] ForumFallback =
    {
        (5, "大别野", "#F2A65A", new[] { (54, "校园"), (35, "ACG"), (34, "生活"), (39, "同人图"), (47, "COS"), (48, "脑洞"), (55, "科技"), (36, "公告") }),
        (2, "原神", "#4EA4DD", new[] { (26, "酒馆"), (43, "攻略"), (28, "官方"), (29, "同人图"), (49, "COS"), (50, "硬核") }),
        (6, "崩坏：星穹铁道", "#8B7BE8", new[] { (52, "候车室"), (61, "攻略"), (53, "官方"), (56, "同人图"), (62, "COS") }),
        (1, "崩坏3", "#E86A9A", new[] { (1, "甲板"), (14, "攻略"), (6, "官方"), (4, "同人图"), (41, "同人文") }),
        (3, "崩坏学园2", "#7EC8E3", new[] { (30, "学园"), (51, "攻略"), (31, "官方"), (40, "同人图") }),
        (4, "未定事件簿", "#C9A063", new[] { (60, "攻略"), (37, "律所"), (42, "同人文"), (38, "同人图"), (33, "官方") }),
        (8, "绝区零", "#F5B94A", new[] { (57, "咖啡馆"), (64, "攻略"), (58, "官方"), (59, "同人图"), (65, "COS") }),
        (9, "崩坏：因缘精灵", "#8ECBB0", new[] { (947, "官方"), (948, "因缘会馆") }),
        (10, "星布谷地", "#7FB6E8", new[] { (949, "官方"), (950, "星空街市"), (951, "交友区") }),
    };

    /// <summary>分区小图标：按 GameId 优先、游戏名兜底；未提供图标的分区返回空串。</summary>
    private static string ForumIconPath(int gameId, string name)
    {
        // 0.1.50：板块选择使用九枚官方游戏图标，按分区名精确匹配，避免不同游戏共用同一张图。
        var file = name switch
        {
            var n when n.Contains("大别野") || n.Contains("大别墅") => "ic_section_dabieye",
            var n when n.Contains("崩坏学园2") || n.Contains("崩坏学园二") => "ic_section_ggz",
            var n when n.Contains("崩坏3") || n.Contains("崩坏三") => "ic_section_honkai3",
            var n when n.Contains("未定事件簿") => "ic_section_tot",
            var n when n.Contains("原神") => "ic_section_genshin",
            var n when n.Contains("星穹") || n.Contains("星铁") => "ic_section_zzz",
            var n when n.Contains("绝区零") => "ic_section_starrail",
            var n when n.Contains("星布谷地") => "ic_section_starbud",
            var n when n.Contains("因缘精灵") => "ic_section_yinyuan",
            _ => gameId switch
            {
                2 => "ic_section_genshin",
                1 => "ic_section_honkai3",
                6 => "ic_section_zzz",
                8 => "ic_section_starrail",
                _ => "",
            },
        };
        return string.IsNullOrEmpty(file) ? "" : $"pack://application:,,,/Assets/Games/{file}.png";
    }

    /// <summary>九个官方分区与各自版块。优先读 getAllGamesForums，接口不可用时回退到本地快照。</summary>
    public async Task<List<ForumSection>> GetForumSectionsAsync(CancellationToken ct = default)
    {
        var result = ForumFallback.Select(g => new ForumSection
        {
            GameId = g.Id,
            Name = g.Name,
            AccentHex = g.Accent,
            IconPath = ForumIconPath(g.Id, g.Name),
            Boards = g.Boards.Select(b => new ForumBoard { Id = b.Id, Name = b.Name }).ToList(),
        }).ToList();

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                "https://bbs-api.miyoushe.com/apihub/wapi/getAllGamesForums");
            request.Headers.TryAddWithoutValidation("User-Agent", "miHoYoBBS/2.119.0");
            request.Headers.TryAddWithoutValidation("Referer", "https://bbs.mihoyo.com/");
            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return result;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            if (root.TryGetProperty("retcode", out var code) && code.GetInt32() != 0) return result;
            var list = Obj(Obj(root, "data"), "list");
            if (list is null || list.Value.ValueKind != JsonValueKind.Array) return result;

            var byGame = list.Value.EnumerateArray()
                .Where(x => x.TryGetProperty("game_id", out var id) && id.ValueKind == JsonValueKind.Number)
                .ToDictionary(x => x.GetProperty("game_id").GetInt32());

            foreach (var section in result)
            {
                var game = byGame.TryGetValue(section.GameId, out var found) ? found : default;
                if (game.ValueKind != JsonValueKind.Object || !game.TryGetProperty("forums", out var forums)
                    || forums.ValueKind != JsonValueKind.Array)
                    continue;

                var boards = forums.EnumerateArray()
                    .Where(f => !f.TryGetProperty("visible", out var v) || v.ValueKind != JsonValueKind.Number || v.GetInt32() == 1)
                    .OrderBy(f => f.TryGetProperty("order", out var o) && o.ValueKind == JsonValueKind.Number ? o.GetInt32() : 0)
                    .Select(f => new ForumBoard
                    {
                        Id = f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number ? id.GetInt32() : 0,
                        Name = f.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "",
                    })
                    .Where(b => b.Id > 0 && !string.IsNullOrWhiteSpace(b.Name))
                    .ToList();

                if (boards.Count > 0) section.Boards = boards;
            }
        }
        catch
        {
            // 网络异常时继续使用本地快照，保证筛选栏可用
        }

        return result;
    }

    /// <summary>论坛帖子流：默认=最新回复，最新发布=按发布时间，热门=官方热榜。</summary>
    public async Task<(IReadOnlyList<FeedItem> Items, string LastId, bool IsLast)> GetForumFeedAsync(
        int gameId, int forumId, int sortType, int pageSize = 20, string lastId = "",
        CancellationToken ct = default)
    {
        var endpoint = sortType == 3 ? "getHotForumPostList" : "getRecentForumPostList";
        var url = $"{PainterApi}/{endpoint}?forum_id={forumId}&gids={gameId}&page_size={pageSize}&is_good=false";
        if (sortType != 3) url += $"&sort_type={sortType}";
        if (!string.IsNullOrWhiteSpace(lastId)) url += $"&last_id={Uri.EscapeDataString(lastId)}";

        var root = await GetJsonAsync(url, ct);
        var data = Obj(root, "data");
        var items = new List<FeedItem>();
        foreach (var element in Items(Obj(data, "list")))
        {
            var item = ParseHomeItem(element);
            if (item is not null) items.Add(item);
        }

        var next = data is not null && data.Value.TryGetProperty("last_id", out var last)
            ? last.ToString()
            : string.Empty;
        var isLast = data is not null && data.Value.TryGetProperty("is_last", out var v)
            && (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.Number && v.GetInt32() == 1));
        return (items, next, isLast);
    }

    /// <summary>某游戏各版块的最新帖子（角色详情页展示该游戏社区内容）。</summary>
    public async Task<IReadOnlyList<FeedItem>> GetGamePostsAsync(int gameId, int size = 12,
        CancellationToken ct = default)
    {
        var sections = await GetForumSectionsAsync(ct);
        var section = sections.FirstOrDefault(s => s.GameId == gameId);
        if (section is null || section.Boards.Count == 0) return Array.Empty<FeedItem>();

        var items = new List<FeedItem>();
        foreach (var board in section.Boards.Take(3))
        {
            try
            {
                var feed = await GetForumFeedAsync(gameId, board.Id, 2, Math.Max(4, size / 3), "", ct);
                items.AddRange(feed.Items);
            }
            catch
            {
                // 单个版块失败不影响其他版块
            }
        }

        return items.GroupBy(i => i.PostId).Select(g => g.First())
            .OrderByDescending(i => i.CreatedAt).Take(size).ToList();
    }

    /// <summary>拉取单个社区、单类官方资讯；单个请求失败不影响其余请求。</summary>
    private async Task<IReadOnlyList<FeedItem>> FetchOfficialAsync(int gid, int type, int pageSize,
        CancellationToken ct)
    {
        var items = new List<FeedItem>();
        try
        {
            var url = $"{PainterApi}/getNewsList?gids={gid}&page_size={pageSize}&type={type}&last_id=0";
            var root = await GetJsonAsync(url, ct);
            foreach (var element in Items(Obj(Obj(root, "data"), "list")))
            {
                var post = ParseHomeItem(element);
                if (post is null || string.IsNullOrWhiteSpace(post.PostId)) continue;
                post.IsOfficial = true;
                if (string.IsNullOrWhiteSpace(post.Author)) post.Author = "米游社官方";
                if (string.IsNullOrWhiteSpace(post.AuthorAvatar))
                    post.AuthorAvatar = "pack://application:,,,/Assets/icon.png";
                if (string.IsNullOrWhiteSpace(post.ForumName)) post.ForumName = "官方";
                items.Add(post);
            }
        }
        catch
        {
            // 单个社区或分类失败不影响其余官方内容
        }

        return items;
    }

    /// <summary>获取当前账号关注列表（需要 Cookie + X4 签名）。</summary>
    public async Task<IReadOnlyList<(string Uid, string Nickname, string Avatar)>> GetFollowingAsync(
        CancellationToken ct = default)
    {
        if (!HasCookie) return Array.Empty<(string, string, string)>();

        var users = new List<(string, string, string)>();
        var lastId = string.Empty;
        for (var page = 0; page < 3; page++)
        {
            // 0.1.11：关注关系是账号级的，不限定 gids=2，避免只在原神社区里找关注用户。
            var query = $"last_id={Uri.EscapeDataString(lastId)}&page_size=50";
            var url = $"{UserApi}/following?{query}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            AddX4Headers(request, query, string.Empty);
            try
            {
                using var response = await _http.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode) break;
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                var data = Obj(doc.RootElement, "data");
                foreach (var relation in Items(Obj(data, "result")))
                {
                    var user = Obj(relation, "user");
                    var uid = Str(user, "uid");
                    if (string.IsNullOrWhiteSpace(uid)) continue;
                    users.Add((uid, Str(user, "nickname"), Str(user, "avatar_url")));
                }

                var next = Str(data, "last_id");
                if (Obj(data, "is_last")?.ValueKind == JsonValueKind.True || string.IsNullOrEmpty(next) || next == lastId)
                    break;
                lastId = next;
            }
            catch
            {
                break;
            }
        }

        return users;
    }

    /// <summary>某个用户发布的帖子（公开）；gids=0 表示全部版块，并按 next_offset 翻页取全量。</summary>
    public async Task<IReadOnlyList<FeedItem>> GetUserPostsAsync(string uid, int gids, int size = 20,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(uid)) return Array.Empty<FeedItem>();
        try
        {
            var items = new List<FeedItem>();
            var seen = new HashSet<string>();
            var offset = string.Empty;
            for (var page = 0; page < 8; page++)
            {
                var url = $"{PostApi}/userPost?uid={Uri.EscapeDataString(uid)}&size={size}";
                if (gids > 0) url += $"&gids={gids}";
                if (!string.IsNullOrEmpty(offset)) url += $"&offset={Uri.EscapeDataString(offset)}";

                var root = await GetJsonAsync(url, ct);
                var data = Obj(root, "data");
                foreach (var element in Items(Obj(data, "list")))
                {
                    var item = ParseHomeItem(element);
                    if (item is null) continue;
                    var key = item.PostId;
                    if (!string.IsNullOrWhiteSpace(key) && !seen.Add(key)) continue;
                    items.Add(item);
                }

                var next = Str(data, "next_offset");
                if (string.IsNullOrWhiteSpace(next) || next == offset) break;
                if (Obj(data, "is_last")?.ValueKind == JsonValueKind.True) break;
                offset = next;
            }

            return items;
        }
        catch
        {
            return Array.Empty<FeedItem>();
        }
    }

    /// <summary>0.1.83：关注页按需分页读取某人帖子（每次只取一页，避免一次性翻满 8 页把接口打限流）。
    /// 返回本页条目、下一页 offset 与是否到底。</summary>
    public async Task<(IReadOnlyList<FeedItem> Items, string NextOffset, bool IsLast)> GetUserPostsPageAsync(
        string uid, string offset, int size = 5, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(uid)) return (Array.Empty<FeedItem>(), string.Empty, true);
        try
        {
            var url = $"{PostApi}/userPost?uid={Uri.EscapeDataString(uid)}&size={Math.Clamp(size, 1, 30)}";
            if (!string.IsNullOrWhiteSpace(offset)) url += $"&offset={Uri.EscapeDataString(offset)}";
            var root = await GetJsonAsync(url, ct);
            var data = Obj(root, "data");
            var items = new List<FeedItem>();
            foreach (var element in Items(Obj(data, "list")))
            {
                var item = ParseHomeItem(element);
                if (item is not null) items.Add(item);
            }
            var next = Str(data, "next_offset");
            var isLast = Obj(data, "is_last")?.ValueKind == JsonValueKind.True
                         || string.IsNullOrWhiteSpace(next) || next == offset;
            return (items, next ?? string.Empty, isLast);
        }
        catch
        {
            return (Array.Empty<FeedItem>(), string.Empty, true);
        }
    }

    /// <summary>关注 / 取消关注用户（timeline/wapi/follow）。</summary>
    public async Task<bool> SetFollowAsync(string uid, bool follow, CancellationToken ct = default)
    {
        if (!HasCookie || string.IsNullOrWhiteSpace(uid)) return false;
        var body = $"{{\"entity_id\":\"{uid}\"}}";
        var url = $"https://bbs-api.miyoushe.com/timeline/wapi/{(follow ? "follow" : "unfollow")}";
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        AddX4Headers(request, string.Empty, body);
        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return false;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return doc.RootElement.TryGetProperty("retcode", out var code)
                   && code.ValueKind == JsonValueKind.Number
                   && code.GetInt32() == 0;
        }
        catch
        {
            return false;
        }
    }
    public async Task<IReadOnlyList<FeedItem>> GetForumPostsAsync(int gids, int forumId, int size = 24,
        CancellationToken ct = default, int sortType = 2, string? lastId = null)
    {
        var url = $"{PostApi}/getForumPostList?forum_id={forumId}&gids={gids}&is_good=false&is_hot=false&page_size={size}&sort_type={sortType}";
        if (!string.IsNullOrWhiteSpace(lastId)) url += $"&last_id={lastId}";
        var root = await GetJsonAsync(url, ct);
        var list = Obj(Obj(root, "data"), "list");

        var items = new List<FeedItem>();
        foreach (var element in Items(list))
        {
            var item = ParseHomeItem(element);
            if (item is null) continue;
            if (string.IsNullOrEmpty(item.ForumName)) item.ForumName = Str(Obj(element, "forum"), "name");
            items.Add(item);
        }

        return items;
    }

    /// <summary>
    /// 全站搜索（post/wapi/searchPosts）。不传 gids 时覆盖米游社所有板块，
    /// 返回结果同样带 forum / user / stat / vod_list，可直接复用首页卡片。
    /// </summary>
    public async Task<(IReadOnlyList<FeedItem> Items, string LastId, bool IsLast)> SearchPostsAsync(
        string keyword, int size = 20, string? lastId = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return (Array.Empty<FeedItem>(), string.Empty, true);

        var url = $"{PostApi}/searchPosts?keyword={Uri.EscapeDataString(keyword)}&page_size={size}";
        if (!string.IsNullOrWhiteSpace(lastId)) url += $"&last_id={Uri.EscapeDataString(lastId)}";

        var root = await GetJsonAsync(url, ct);
        var data = Obj(root, "data");
        if (data is null) return (Array.Empty<FeedItem>(), string.Empty, true);

        var items = new List<FeedItem>();
        foreach (var element in Items(Obj(data, "posts")))
        {
            var item = ParseHomeItem(element);
            if (item is null) continue;
            if (string.IsNullOrEmpty(item.ForumName)) item.ForumName = Str(Obj(element, "forum"), "name");
            if (string.IsNullOrEmpty(item.Author)) item.Author = Str(Obj(element, "user"), "nickname");
            items.Add(item);
        }

        return (items, Str(data, "last_id"), Obj(data, "is_last")?.ValueKind == JsonValueKind.True);
    }

    // ---------------------------------------------------------------- 视频

    /// <summary>聚合多个版块的视频内容。</summary>
    public async Task<IReadOnlyList<FeedItem>> GetVideosAsync(IEnumerable<int> gameIds, int perGame = 20, int take = 24, CancellationToken ct = default)
    {
        var all = new List<FeedItem>();
        foreach (var gids in gameIds)
        {
            try
            {
                var items = await GetRecommendedAsync(gids, perGame, ct);
                all.AddRange(items.Where(i => i.IsVideo && !string.IsNullOrEmpty(i.VideoUrl)));
            }
            catch
            {
                // 单个版块失败不影响其它版块
            }

            if (all.Count >= take) break;
        }

        return all
            .GroupBy(i => i.PostId)
            .Select(g => g.First())
            .Take(take)
            .ToList();
    }

    // ---------------------------------------------------------------- 详情

    public async Task<FeedItem?> GetPostFullAsync(string postId, CancellationToken ct = default)
    {
        var url = $"{PostApi}/getPostFull?post_id={postId}&read=1";
        var root = await GetJsonAsync(url, ct);
        var post = Obj(Obj(Obj(root, "data"), "post"), "post");
        if (post is null) return null;

        var body = HtmlToText(Str(post, "content"));
        var images = new List<string>();
        foreach (var image in Items(Obj(post, "images")))
        {
            var src = image.ValueKind == JsonValueKind.String ? image.GetString() : Str(image, "url");
            if (!string.IsNullOrWhiteSpace(src)) images.Add(src);
        }

        return new FeedItem
        {
            Id = postId,
            PostId = postId,
            Title = Str(post, "subject"),
            Summary = body,
            Body = body,
            Cover = images.FirstOrDefault() ?? string.Empty,
            TimeText = RelativeTime(Num(post, "created_at")),
            Images = images,
            LikeText = FormatCount(Num(post, "like_num")),
            ReplyText = FormatCount(Num(post, "reply_num")),
            ViewText = FormatCount(Num(post, "view_num")),
            WebUrl = WebUrl(post),
        };
    }

    /// <summary>帖子详情（正文、图片、统计、我的点赞 / 收藏状态、视频直链）。</summary>
    public async Task<PostDetail?> GetPostDetailAsync(string postId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(postId)) return null;

        var url = $"{PostApi}/getPostFull?post_id={postId}&read=1";
        var root = await GetJsonAsync(url, ct);
        var data = Obj(root, "data");
        var post = Obj(data, "post");
        var content = Obj(post, "post");
        if (content is null) return null;

        var detail = new PostDetail
        {
            PostId = postId,
            GameId = (int)Num(content, "game_id"),
            Title = Str(content, "subject"),
            Body = ParseBody(content),
            Author = Str(Obj(post, "user"), "nickname"),
            AuthorUid = Str(Obj(post, "user"), "uid"),
            AuthorAvatar = Str(Obj(post, "user"), "avatar_url"),
            IsFollowingAuthor = Obj(Obj(post, "user"), "is_following")?.ValueKind == JsonValueKind.True,
            ForumName = Str(Obj(post, "forum"), "name"),
            TimeText = RelativeTime(Num(content, "created_at")),
            WebUrl = WebUrl(content),
            LikeCount = Num(Obj(post, "stat"), "like_num"),
            ReplyCount = Num(Obj(post, "stat"), "reply_num"),
            ViewCount = Num(Obj(post, "stat"), "view_num"),
            FavoriteCount = Num(Obj(post, "stat"), "bookmark_num"),
            IsLiked = Num(Obj(post, "self_operation"), "attitude") > 0,
            IsFavorited = Obj(Obj(post, "self_operation"), "is_collected")?.ValueKind == JsonValueKind.True,
        };

        var images = new List<string>();
        foreach (var image in Items(Obj(content, "images")))
        {
            var src = image.ValueKind == JsonValueKind.String ? image.GetString() : Str(image, "url");
            if (!string.IsNullOrWhiteSpace(src)) images.Add(src!);
        }

        foreach (var src in StructuredImages(content))
        {
            if (!string.IsNullOrWhiteSpace(src) && !images.Contains(src)) images.Add(src);
        }

        detail.Images.AddRange(images);

        foreach (var topic in Items(Obj(post, "topics")))
        {
            var name = topic.ValueKind == JsonValueKind.String ? topic.GetString() : Str(topic, "name");
            if (!string.IsNullOrWhiteSpace(name)) detail.Topics.Add(name!);
        }

        // 0.1.4：按官方 structured_content 的原始顺序生成正文块（文本 / 图片 / 视频混排）
        var blocks = ParseStructuredBlocks(content);
        if (blocks.Count > 0)
        {
            // COS / 长文帖的 structured_content 常只保留部分图片，纯文本里却是 [图片]。
            // 把 detail.Images 中尚未被 block 覆盖的图片按原顺序补到正文末尾，避免帖子“没有图片”。
            var used = blocks.Where(b => b.IsImage).Select(b => b.Url).Where(u => !string.IsNullOrWhiteSpace(u))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var missing = detail.Images.Where(url => !used.Contains(url)).ToList();
            if (missing.Count > 0)
            {
                if (blocks.Count > 0 && !blocks[^1].IsImage)
                {
                    blocks.Add(new PostBlock { Kind = "image", Url = missing[0] });
                    missing.RemoveAt(0);
                }
                foreach (var imageUrl in missing) blocks.Add(new PostBlock { Kind = "image", Url = imageUrl });
            }

            detail.Blocks.AddRange(blocks);
            var body = string.Join("\n", blocks.Where(b => b.IsText && !string.IsNullOrWhiteSpace(b.Text))
                .Select(b => b.Text));
            if (!string.IsNullOrWhiteSpace(body)) detail.Body = body;
        }
        else if (!string.IsNullOrWhiteSpace(detail.Body))
        {
            // 部分老帖没有 structured_content，用纯文本兜底，避免正文空白
            detail.Blocks.Add(new PostBlock { Kind = "text", Text = detail.Body });
        }

        var vodList = Obj(post, "vod_list");
        if (Items(vodList).Any())
        {
            var vod = Items(vodList).First();
            detail.IsVideo = true;
            detail.DurationText = DurationText(Num(vod, "duration"));
            detail.VideoUrl = PickResolution(Obj(vod, "resolutions"));
        }

        return detail;
    }

    /// <summary>轻量状态：只解析 self_operation / stat / user，不解析正文与图片，供视频页同步点赞 / 收藏 / 关注态。</summary>
    public async Task<PostStatus?> GetPostStatusAsync(string postId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(postId)) return null;
        try
        {
            var url = $"{PostApi}/getPostFull?post_id={postId}&read=1";
            var root = await GetJsonAsync(url, ct);
            var post = Obj(Obj(root, "data"), "post");
            var self = Obj(post, "self_operation");
            var stat = Obj(post, "stat");
            var user = Obj(post, "user");
            return new PostStatus(
                Num(self, "attitude") > 0,
                Obj(self, "is_collected")?.ValueKind == JsonValueKind.True,
                Obj(user, "is_following")?.ValueKind == JsonValueKind.True,
                Num(stat, "like_num"),
                Num(stat, "bookmark_num"),
                Num(stat, "reply_num"));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>热门评论（first page）。注意：必须显式带 is_hot=true，否则返回 retcode=-1。</summary>
    public async Task<IReadOnlyList<CommentItem>> GetRepliesAsync(string postId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(postId)) return Array.Empty<CommentItem>();

        var url = $"{PostApi}/getPostReplies?post_id={postId}&page_size=20&is_hot=true";
        var root = await GetJsonAsync(url, ct);
        var list = Obj(Obj(root, "data"), "list");
        var replies = new List<CommentItem>();
        foreach (var element in Items(list))
        {
            var item = ParseComment(element);
            if (item is not null) replies.Add(item);
        }

        return replies;
    }

    private static void CollectCommentImages(JsonElement element, CommentItem item)
    {
        var reply = Obj(element, "reply");
        foreach (var holder in new[] { element, reply })
        {
            if (holder is null) continue;
            foreach (var image in Items(Obj(holder.Value, "images")))
            {
                var src = image.ValueKind == JsonValueKind.String ? image.GetString() : Str(image, "url");
                if (!string.IsNullOrWhiteSpace(src) && !item.Images.Contains(src!)) item.Images.Add(src!);
            }
        }

        var structured = Obj(reply, "struct_content") ?? Obj(reply, "structured_content");
        var raw = structured?.ValueKind == JsonValueKind.String ? structured.Value.GetString() : null;
        if (string.IsNullOrWhiteSpace(raw)) return;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("ops", out var ops)) root = ops;
            foreach (var op in Items(root))
            {
                var insert = Obj(op, "insert");
                if (insert is null) continue;
                if (insert.Value.ValueKind == JsonValueKind.Object)
                {
                    var src = Str(insert.Value, "image");
                    if (string.IsNullOrWhiteSpace(src)) src = Str(Obj(insert.Value, "emoji"), "url");
                    if (!string.IsNullOrWhiteSpace(src) && !item.Images.Contains(src)) item.Images.Add(src);
                }
            }
        }
        catch
        {
            // 评论图片解析失败不影响文字评论
        }
    }

    private static CommentItem? ParseComment(JsonElement element)
    {
        var reply = Obj(element, "reply");
        if (reply is null) return null;

        var user = Obj(element, "user");
        var item = new CommentItem
        {
            ReplyId = Str(reply, "reply_id"),
            RootReplyId = Str(reply, "reply_id"),
            UserId = Str(user, "uid"),
            Author = Str(user, "nickname"),
            Avatar = Str(user, "avatar_url"),
            Level = (int)Num(Obj(user, "level_exp"), "level"),
            IpRegion = Str(user, "ip_region"),
            Content = Str(reply, "content"),
            CreatedAt = Num(reply, "created_at"),
            TimeText = RelativeTime(Num(reply, "created_at")),
            LikeText = FormatCount(Num(Obj(element, "stat"), "like_num")),
            DislikeText = FormatCount(Num(Obj(element, "stat"), "dislike_num")),
            IsLiked = Num(Obj(element, "self_operation"), "reply_vote_attitude") > 0,
            IsAuthor = Obj(element, "is_lz")?.ValueKind == JsonValueKind.True,
        };

        // 楼中楼：显示被回复人；接口返回 reply_id 时也能带上父楼作者。
        var replyToUid = Str(reply, "reply_to_uid");
        var parentName = Str(Obj(element, "reply_to_user"), "nickname");
        if (!string.IsNullOrWhiteSpace(parentName)) item.ReplyToName = parentName;
        else if (!string.IsNullOrWhiteSpace(replyToUid)) item.ReplyToName = replyToUid;

        CollectCommentImages(element, item);

        foreach (var sub in Items(Obj(element, "sub_replies")))
        {
            var child = ParseComment(sub);
            if (child is null) continue;
            if (string.IsNullOrWhiteSpace(child.ReplyToName)) child.ReplyToName = item.Author;
            child.RootReplyId = item.RootReplyId;
            item.Children.Add(child);
        }

        return item;
    }

    // ---------------------------------------------------------------- 账号

    public async Task<(bool Ok, string Nickname, int Level, string Avatar, string Uid)> GetUserInfoAsync(int gids, CancellationToken ct = default)
    {
        var url = $"https://bbs-api.miyoushe.com/user/wapi/getUserFullInfo?gids={gids}";
        var root = await GetJsonAsync(url, ct);
        var data = Obj(root, "data");
        var user = Obj(data, "user_info");
        if (user is null) return (false, string.Empty, 0, string.Empty, string.Empty);

        return (true, Str(user, "nickname"), (int)Num(Obj(user, "level_exp"), "level"),
            Str(user, "avatar_url"), Str(user, "uid"));
    }

    /// <summary>搜索用户（优先于帖子结果展示）。</summary>
    public async Task<IReadOnlyList<SearchUser>> SearchUsersAsync(string keyword, int size = 12,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return Array.Empty<SearchUser>();
        var url = $"{UserApi}/searchUser?keyword={Uri.EscapeDataString(keyword)}&size={size}";
        var root = await GetJsonAsync(url, ct);
        var list = Obj(Obj(root, "data"), "users");
        var users = new List<SearchUser>();
        foreach (var item in Items(list))
        {
            var uid = Str(item, "uid");
            if (string.IsNullOrWhiteSpace(uid)) continue;
            users.Add(new SearchUser
            {
                Uid = uid,
                Nickname = Str(item, "nickname"),
                Avatar = Str(item, "avatar_url"),
                Introduce = Str(item, "introduce"),
                Certification = Str(Obj(item, "certification"), "label"),
                FansText = FormatCount(long.TryParse(Str(Obj(item, "achieve"), "followed_cnt"), out var fans) ? fans : 0),
            });
        }

        return users;
    }

    /// <summary>用户完整资料（公开，带 Cookie 时可读取关注状态）。</summary>
    public async Task<UserProfile?> GetUserProfileAsync(string uid, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(uid)) return null;
        try
        {
            var root = await GetJsonAsync($"{UserApi}/getUserFullInfo?uid={Uri.EscapeDataString(uid)}", ct);
            var user = Obj(Obj(root, "data"), "user_info");
            if (user is null) return null;
            var achieve = Obj(user, "achieve");
            var profile = new UserProfile
            {
                Uid = Str(user, "uid"),
                Nickname = Str(user, "nickname"),
                Avatar = Str(user, "avatar_url"),
                Signature = Str(user, "introduce"),
                Level = (int)Math.Max(Num(Obj(user, "level_exp"), "level"), Num(user, "level")),
                IpRegion = Str(user, "ip_region"),
                Certification = Str(Obj(user, "certification"), "label"),
                CertificationType = (int)Num(Obj(user, "certification"), "type"),
                Fans = FormatCount(long.TryParse(Str(achieve, "followed_cnt"), out var fans) ? fans : 0),
                Following = FormatCount(long.TryParse(Str(achieve, "follow_cnt"), out var follow) ? follow : 0),
                Likes = FormatCount(long.TryParse(Str(achieve, "like_num"), out var likes) ? likes : 0),
                Posts = FormatCount(long.TryParse(Str(achieve, "post_num"), out var posts) ? posts : 0),
                IsFollowing = Obj(user, "is_following")?.ValueKind == JsonValueKind.True,
            };
            // 用户标签在部分账号来自 tags，部分账号来自 certifications；两处都解析并去重，不伪造标签。
            foreach (var arrayName in new[] { "tags", "certifications" })
            {
                foreach (var tag in Items(Obj(user, arrayName)))
                {
                    var label = tag.ValueKind == JsonValueKind.String ? tag.GetString() ?? string.Empty : string.Empty;
                    if (string.IsNullOrWhiteSpace(label))
                        label = string.IsNullOrWhiteSpace(Str(tag, "name"))
                            ? string.IsNullOrWhiteSpace(Str(tag, "label")) ? Str(tag, "title") : Str(tag, "label")
                            : Str(tag, "name");
                    if (string.IsNullOrWhiteSpace(label)) label = Str(tag, "tag_name");
                    // 0.1.83：认证信息已在名字后的蓝色认证标签里展示，不再重复追加「官方认证：/个人认证：/机构认证：」文本标签。
                    if ((!string.IsNullOrWhiteSpace(profile.Certification) && label == profile.Certification)
                        || label.StartsWith("官方认证") || label.StartsWith("个人认证") || label.StartsWith("机构认证"))
                        continue;
                    if (!string.IsNullOrWhiteSpace(label) && !profile.Tags.Contains(label)) profile.Tags.Add(label);
                }
            }
            if ((profile.CertificationType == 0 && profile.Certification.Contains("官方"))
                || profile.Certification.StartsWith("官方"))
                profile.CertificationType = 1;
            return profile;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>我发布过的评论（post/wapi/userReply）。</summary>
    public async Task<IReadOnlyList<UserReplyItem>> GetUserRepliesAsync(string uid, int size = 20,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(uid)) return Array.Empty<UserReplyItem>();
        try
        {
            var root = await GetJsonAsync($"{PostApi}/userReply?uid={Uri.EscapeDataString(uid)}&size={size}", ct);
            var list = Obj(Obj(root, "data"), "list");
            var items = new List<UserReplyItem>();
            foreach (var element in Items(list))
            {
                var reply = Obj(element, "reply");
                if (reply is null) continue;
                items.Add(new UserReplyItem
                {
                    PostId = Str(reply, "post_id"),
                    ReplyId = Str(reply, "reply_id"),
                    PostTitle = Str(Obj(element, "r_post"), "subject"),
                    Content = Str(reply, "content"),
                    TimeText = RelativeTime(Num(reply, "created_at")),
                    LikeText = FormatCount(Num(Obj(element, "stat"), "like_num")),
                });
            }

            return items;
        }
        catch
        {
            return Array.Empty<UserReplyItem>();
        }
    }

    /// <summary>用户合集（collection/wapi/collection/list，需网页端 2.102 DS）；不传 uid 时取当前账号。</summary>
    public async Task<IReadOnlyList<UserCollectionItem>> GetUserCollectionsAsync(string? uid = null,
        CancellationToken ct = default)
    {
        if (!HasCookie) return Array.Empty<UserCollectionItem>();
        try
        {
            var query = string.IsNullOrWhiteSpace(uid)
                ? "gids=2&size=30"
                : $"uid={Uri.EscapeDataString(uid)}&gids=2&size=30";
            var url = $"https://bbs-api.miyoushe.com/collection/wapi/collection/list?{query}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            AddCollectionHeaders(request, query);
            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return Array.Empty<UserCollectionItem>();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("retcode", out var code) && code.GetInt32() != 0)
                return Array.Empty<UserCollectionItem>();
            var list = Obj(Obj(doc.RootElement, "data"), "list");
            var items = new List<UserCollectionItem>();
            foreach (var element in Items(list))
            {
                var id = Str(element, "id");
                if (string.IsNullOrWhiteSpace(id)) continue;
                items.Add(new UserCollectionItem
                {
                    Id = id,
                    Title = Str(element, "title"),
                    Cover = Str(element, "cover"),
                    PostCount = (int)Num(element, "post_num"),
                });
            }

            return items;
        }
        catch
        {
            return Array.Empty<UserCollectionItem>();
        }
    }

    /// <summary>我收藏的帖子（post/wapi/userFavouritePost）。</summary>
    public async Task<IReadOnlyList<FeedItem>> GetFavoritePostsAsync(string uid, int size = 20,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(uid)) return Array.Empty<FeedItem>();
        try
        {
            var root = await GetJsonAsync($"{PostApi}/userFavouritePost?uid={Uri.EscapeDataString(uid)}&size={size}", ct);
            var list = Obj(Obj(root, "data"), "list");
            var items = new List<FeedItem>();
            foreach (var element in Items(list))
            {
                var item = ParseHomeItem(element);
                if (item is not null) items.Add(item);
            }

            return items;
        }
        catch
        {
            return Array.Empty<FeedItem>();
        }
    }

    /// <summary>网页端合集签名：salt / 版本线固定为 2.102，DS 只对 t/r 计算。</summary>
    private void AddCollectionHeaders(HttpRequestMessage request, string query)
    {
        const string salt = "r3KppdID2yT6ht6P7MxzQykauJj0Cmtg";
        var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var random = RandomString(6);
        var raw = $"salt={salt}&t={time}&r={random}";
        var md5 = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
        request.Headers.TryAddWithoutValidation("DS", $"{time},{random},{md5}");
        request.Headers.TryAddWithoutValidation("x-rpc-app_version", "2.102.0");
        request.Headers.TryAddWithoutValidation("x-rpc-client_type", "4");
        request.Headers.TryAddWithoutValidation("x-rpc-device_id", DeviceId);
        request.Headers.TryAddWithoutValidation("x-rpc-device_fp", DeviceId[..16]);
        request.Headers.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
        request.Headers.TryAddWithoutValidation("Referer", "https://www.miyoushe.com/");
    }

    private static string RandomString(int length)
    {
        const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        var buffer = new byte[length];
        RandomNumberGenerator.Fill(buffer);
        var builder = new StringBuilder(length);
        foreach (var value in buffer) builder.Append(chars[value % chars.Length]);
        return builder.ToString();
    }

    // ---------------------------------------------------------------- helpers

    private async Task<JsonElement?> GetJsonAsync(string url, CancellationToken ct)
    {
        var response = await _http.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("retcode", out var retcode) &&
            retcode.ValueKind == JsonValueKind.Number &&
            retcode.GetInt32() != 0)
        {
            return null;
        }

        return root.Clone();
    }

    private FeedItem? ParseHomeItem(JsonElement element)
    {
        var post = Obj(element, "post");
        if (post is null) return null;

        var stat = Obj(element, "stat");
        var user = Obj(element, "user");
        var vodList = Obj(element, "vod_list");
        var cert = Obj(user, "certification");
        var certType = (int)Num(cert, "type");

        var item = new FeedItem
        {
            Id = Str(post, "post_id"),
            PostId = Str(post, "post_id"),
            GameId = (int)Num(post, "game_id"),
            Title = Str(post, "subject"),
            Summary = Str(post, "content"),
            Cover = CoverOf(element) ?? Str(post, "cover"),
            Author = Str(user, "nickname"),
            AuthorUid = Str(user, "uid"),
            AuthorAvatar = Str(user, "avatar_url"),
            TimeText = RelativeTime(Num(post, "created_at")),
            ViewText = FormatCount(Num(stat, "view_num")),
            ReplyText = FormatCount(Num(stat, "reply_num")),
            LikeText = FormatCount(Num(stat, "like_num")),
            TagText = TagOf(Num(stat, "like_num")),
            IsOfficial = Obj(Obj(post, "post_status"), "is_official")?.ValueKind == JsonValueKind.True
                         || certType == 1,
            CertificationType = certType,
            CertificationLabel = Str(cert, "label"),
            IsFollowing = Obj(user, "is_following")?.ValueKind == JsonValueKind.True,
            ForumName = Str(Obj(element, "forum"), "name"),
            IsVideo = Items(vodList).Any(),
            CreatedAt = Num(post, "created_at"),
            WebUrl = WebUrl(post),
        };

        if (item.IsVideo)
        {
            var vod = Items(vodList).First();
            item.DurationText = DurationText(Num(vod, "duration"));
            item.VideoUrl = PickResolution(Obj(vod, "resolutions"));
        }

        foreach (var image in Items(Obj(post, "images")))
        {
            var src = image.ValueKind == JsonValueKind.String
                ? image.GetString()
                : Str(image, "url");
            if (!string.IsNullOrWhiteSpace(src) && !item.Images.Contains(src!)) item.Images.Add(src!);
        }

        // 搜索结果把封面图放在顶层 image_list 里，帖子内 images 可能为空
        if (item.Images.Count == 0)
        {
            foreach (var image in Items(Obj(element, "image_list")))
            {
                var src = image.ValueKind == JsonValueKind.String
                    ? image.GetString()
                    : Str(image, "url");
                if (!string.IsNullOrWhiteSpace(src) && !item.Images.Contains(src!)) item.Images.Add(src!);
            }
        }

        // COS / 长文帖：images 为空时从 structured_content 的 insert.image 补齐
        if (item.Images.Count == 0)
        {
            foreach (var src in StructuredImages(post))
            {
                if (!string.IsNullOrWhiteSpace(src) && !item.Images.Contains(src)) item.Images.Add(src);
            }
        }

        if (string.IsNullOrEmpty(item.Cover) && item.Images.Count > 0) item.Cover = item.Images[0];

        return item;
    }

    private string PickResolution(JsonElement? resolutions)
    {
        var best = string.Empty;
        var bestHeight = 0;
        var exact = string.Empty;

        foreach (var resolution in Items(resolutions))
        {
            var url = Str(resolution, "url");
            var label = Str(resolution, "label");
            var height = (int)Num(resolution, "height");
            if (string.IsNullOrEmpty(url)) continue;
            if (string.Equals(label, Quality, StringComparison.OrdinalIgnoreCase)) exact = url;
            if (height > bestHeight)
            {
                bestHeight = height;
                best = url;
            }
        }

        return string.IsNullOrEmpty(exact) ? best : exact;
    }

    private static string? CoverOf(JsonElement element)
    {
        var cover = Obj(element, "cover");
        if (cover is null || cover.Value.ValueKind != JsonValueKind.Object) return null;
        var crop = Obj(cover, "crop");
        var cropUrl = Str(crop, "url");
        return string.IsNullOrEmpty(cropUrl) ? Str(cover, "url") : cropUrl;
    }

    private static string WebUrl(JsonElement? post)
    {
        var postId = Str(post, "post_id");
        var gameId = (int)Num(post, "game_id");
        var slug = gameId switch
        {
            1 => "bh3",
            2 => "ys",
            3 => "bh2",
            4 => "wd",
            5 => "dby",
            6 => "sr",
            8 => "zzz",
            _ => "dby",
        };
        return $"https://www.miyoushe.com/{slug}/article/{postId}";
    }

    private static JsonElement? Obj(JsonElement? element, string name)
    {
        if (element is null || element.Value.ValueKind != JsonValueKind.Object) return null;
        var value = element.Value;
        if (!value.TryGetProperty(name, out var prop)) return null;
        return prop.ValueKind == JsonValueKind.Null ? null : prop;
    }

    private static IEnumerable<JsonElement> Items(JsonElement? element)
    {
        if (element is null || element.Value.ValueKind != JsonValueKind.Array) return Array.Empty<JsonElement>();
        return element.Value.EnumerateArray();
    }

    private static string Str(JsonElement? element, string name)
    {
        var value = Obj(element, name);
        if (value is null) return string.Empty;
        return value.Value.ValueKind switch
        {
            JsonValueKind.String => value.Value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.Value.ToString(),
            _ => string.Empty,
        };
    }

    private static long Num(JsonElement? element, string name)
    {
        var value = Obj(element, name);
        if (value is null) return 0;
        return value.Value.ValueKind switch
        {
            JsonValueKind.Number => value.Value.TryGetInt64(out var parsed) ? parsed : 0,
            JsonValueKind.String => long.TryParse(value.Value.GetString(), out var parsed) ? parsed : 0,
            _ => 0,
        };
    }

    public static string FormatCount(long value)
    {
        if (value <= 0) return "0";
        if (value >= 100_000_000) return $"{value / 100_000_000.0:0.#}亿";
        if (value >= 10_000) return $"{value / 10_000.0:0.#}万";
        return value.ToString();
    }

    private static string TagOf(long likeCount)
        => likeCount >= 10_000 ? $"{FormatCount(likeCount)}点赞" : string.Empty;

    /// <summary>为关注 / 关注列表接口补 X4 签名头（与 TeyvatGuide 一致）。</summary>
    private static void AddX4Headers(HttpRequestMessage request, string query, string body)
    {
        var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var random = Random.Shared.Next(100000, 200000).ToString();
        var hash = $"salt={X4Salt}&t={time}&r={random}&b={body}&q={query}";
        var ds = $"{time},{random},{Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(hash))).ToLowerInvariant()}";

        request.Headers.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) miHoYoBBS/2.119.0");
        request.Headers.TryAddWithoutValidation("x-rpc-app_version", "2.119.0");
        request.Headers.TryAddWithoutValidation("x-rpc-client_type", "5");
        request.Headers.TryAddWithoutValidation("x-rpc-device_id", DeviceId);
        request.Headers.TryAddWithoutValidation("x-requested-with", "com.mihoyo.hyperion");
        request.Headers.TryAddWithoutValidation("Referer", "https://www.miyoushe.com/");
        request.Headers.TryAddWithoutValidation("ds", ds);
    }

    private static string DurationText(long milliseconds)    {
        if (milliseconds <= 0) return string.Empty;
        var span = TimeSpan.FromMilliseconds(milliseconds);
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes:00}:{span.Seconds:00}";
    }

    public static string RelativeTime(long unixSeconds)
    {
        if (unixSeconds <= 0) return string.Empty;
        var time = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToLocalTime();
        var diff = DateTimeOffset.Now - time;
        if (diff.TotalMinutes < 1) return "刚刚";
        if (diff.TotalHours < 1) return $"{(int)diff.TotalMinutes} 分钟前";
        if (diff.TotalDays < 1) return $"{(int)diff.TotalHours} 小时前";
        if (diff.TotalDays < 7) return $"{(int)diff.TotalDays} 天前";
        return time.ToString("yyyy-MM-dd");
    }

    /// <summary>官方 structured_content（Quill delta）：按顺序拆成文本 / 图片 / 视频块，并保留全部行内样式。</summary>
    private List<PostBlock> ParseStructuredBlocks(JsonElement? contentElement)
    {
        var result = new List<PostBlock>();
        if (contentElement is null) return result;
        var raw = Str(contentElement.Value, "structured_content");
        if (string.IsNullOrWhiteSpace(raw)) return result;

        var trimmed = raw.Trim();
        if (!trimmed.StartsWith("[") || !trimmed.EndsWith("]")) return result;

        PostBlock? current = null;

        void Flush()
        {
            if (current is null) return;
            current.Text = string.Concat(current.Runs.Select(r => r.Text));
            if (!string.IsNullOrWhiteSpace(current.Text)) result.Add(current);
            current = null;
        }

        void AddText(string text, JsonElement? attrs, string fallbackLink)
        {
            if (string.IsNullOrEmpty(text)) return;
            var parts = text.Split('\n');
            for (var i = 0; i < parts.Length; i++)
            {
                var part = parts[i];
                if (part.Length > 0)
                {
                    current ??= new PostBlock { Kind = "text" };
                    current.Runs.Add(CreateRun(part, attrs, fallbackLink));
                }

                if (i < parts.Length - 1) Flush();
            }
        }

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return result;
            foreach (var op in document.RootElement.EnumerateArray())
            {
                if (!op.TryGetProperty("insert", out var insert)) continue;
                var attrs = Obj(op, "attributes");
                var linkUrl = Str(attrs, "link");

                if (insert.ValueKind == JsonValueKind.String)
                {
                    AddText(insert.GetString() ?? string.Empty, attrs, linkUrl);
                    continue;
                }

                if (insert.ValueKind == JsonValueKind.Object)
                {
                    var inlineText = Str(insert, "text");
                    if (!string.IsNullOrWhiteSpace(inlineText))
                    {
                        AddText(inlineText, attrs, string.IsNullOrEmpty(linkUrl) ? Str(insert, "link") : linkUrl);
                        continue;
                    }

                    var image = Str(insert, "image");
                    if (!string.IsNullOrEmpty(image))
                    {
                        Flush();
                        result.Add(new PostBlock { Kind = "image", Url = image });
                        continue;
                    }

                    if (insert.TryGetProperty("vod", out var vod) && vod.ValueKind == JsonValueKind.Object)
                    {
                        Flush();
                        result.Add(new PostBlock
                        {
                            Kind = "video",
                            Url = PickResolution(Obj(vod, "resolutions")),
                            Cover = Str(vod, "cover"),
                            DurationText = DurationText(Num(vod, "duration")),
                        });
                    }
                }
            }
        }
        catch (JsonException)
        {
            // 结构化正文异常时退回纯文本
        }

        Flush();
        return result;
    }

    private static PostRun CreateRun(string text, JsonElement? attrs, string link)
    {
        var run = new PostRun
        {
            Text = text,
            Bold = BoolAttr(attrs, "bold"),
            Italic = BoolAttr(attrs, "italic"),
            Underline = BoolAttr(attrs, "underline"),
            Strike = BoolAttr(attrs, "strike") || BoolAttr(attrs, "strikethrough"),
            Color = Str(attrs, "color"),
            Link = string.IsNullOrWhiteSpace(link) ? Str(attrs, "link") : link,
        };

        var size = Str(attrs, "fontSize");
        if (string.IsNullOrWhiteSpace(size)) size = Str(attrs, "font_size");
        if (!string.IsNullOrWhiteSpace(size))
        {
            var numeric = new string(size.Where(ch => char.IsDigit(ch) || ch == '.').ToArray());
            if (double.TryParse(numeric, out var parsed) && parsed is >= 10 and <= 42) run.FontSize = parsed;
        }

        return run;
    }

    private static bool BoolAttr(JsonElement? attrs, string name)
    {
        if (attrs is null || !attrs.Value.TryGetProperty(name, out var value)) return false;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => value.GetInt32() != 0,
            JsonValueKind.String => value.GetString() is "1" or "true",
            _ => false,
        };
    }

    /// <summary>正文：图片帖的 content 是一段 JSON（{"imgs":[...],"text":"..."}），需要取 text 并去掉标记。</summary>
    private static string ParseBody(JsonElement? contentElement)
    {
        if (contentElement is null) return string.Empty;
        var content = contentElement.Value;
        var raw = Str(content, "content");
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("{") && trimmed.EndsWith("}"))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    var text = Str(root, "text");
                    if (root.TryGetProperty("desc", out var desc) && string.IsNullOrWhiteSpace(text))
                        text = desc.ValueKind == JsonValueKind.String ? desc.GetString() ?? string.Empty : string.Empty;
                    return HtmlToText(text);
                }
            }
            catch (JsonException)
            {
                // 不是标准 JSON 就按普通 HTML/纯文本处理
            }
        }

        return HtmlToText(raw);
    }

    /// <summary>结构化正文里的图片地址。</summary>
    private static List<string> StructuredImages(JsonElement? contentElement)
    {
        var result = new List<string>();
        if (contentElement is null) return result;
        var raw = Str(contentElement.Value, "content");
        if (string.IsNullOrWhiteSpace(raw)) return result;

        var trimmed = raw.Trim();
        if (!trimmed.StartsWith("{") || !trimmed.EndsWith("}")) return result;

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return result;
            if (!doc.RootElement.TryGetProperty("imgs", out var imgs)) return result;

            if (imgs.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in imgs.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) continue;
                    var url = item.GetString();
                    if (!string.IsNullOrWhiteSpace(url)) result.Add(url!);
                }
            }
            else if (imgs.ValueKind == JsonValueKind.String)
            {
                var value = imgs.GetString();
                if (string.IsNullOrWhiteSpace(value)) return result;
                foreach (var part in value.Split(new[] { ',', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    if (part.Trim().StartsWith("http")) result.Add(part.Trim());
            }
        }
        catch (JsonException)
        {
            // 忽略解析失败
        }

        return result;
    }

    private static string HtmlToText(string html)    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        var text = Regex.Replace(html, "<br\\s*/?>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, "</p>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, "<[^>]+>", string.Empty);
        text = text.Replace("&nbsp;", " ").Replace("&amp;", "&").Replace("&lt;", "<").Replace("&gt;", ">").Replace("&quot;", "\"");
        text = Regex.Replace(text, "\n{3,}", "\n\n");
        return text.Trim();
    }
}
