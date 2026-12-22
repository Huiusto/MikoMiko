using MikoMiko.Models;

namespace MikoMiko.Services;

/// <summary>内容聚合：优先请求米游社接口，失败时回落到离线演示数据。</summary>
public sealed class ContentService
{
    private readonly AppSettings _settings;
    private List<ForumSection>? _forumSections;

    /// <summary>随机流用的翻页游标池（各版块 last_id），让「刷更多」能跳到不同时间段。</summary>
    private readonly List<string> _cursorPool = new();

    private static readonly int[] Games = { 2, 1, 6, 4, 5, 3, 8 };

    /// <summary>首页随机流使用全站搜索取样，覆盖米游社所有板块，而不是只抓某几个版块。</summary>
    private static readonly string[] FeedKeywords =
    {
        "原神", "崩坏3", "星穹铁道", "绝区零", "未定事件簿", "大别野", "同人", "攻略",
        "剧情", "绘画", "摄影", "手书", "萌新", "深渊", "抽卡", "角色", "活动", "考据",
    };

    /// <summary>视频流取样关键词（跨游戏、跨版块）。</summary>
    private static readonly string[] VideoKeywords =
    {
        "视频", "短片", "实况", "剪辑", "动画", "混剪", "MMD", "手书", "整活", "二创",
    };

    public ContentService(AppSettings settings)
    {
        _settings = settings;
        Api = new MiyousheApi(settings.Cookie, settings.Quality);
    }

    public MiyousheApi Api { get; private set; }

    /// <summary>本次数据是否来自演示数据。</summary>
    public bool IsDemo { get; private set; }

    public void RebuildApi() => Api = new MiyousheApi(_settings.Cookie, _settings.Quality);

    public async Task<IReadOnlyList<FeedItem>> GetHomeAsync(bool latest, CancellationToken ct = default)
    {
        try
        {
            var gids = _settings.CommunityId;
            if (latest)
            {
                var posts = await Api.GetForumPostsAsync(gids, ForumIdFor(gids), 24, ct);
                if (posts.Count > 0)
                {
                    IsDemo = false;
                    return posts;
                }
            }

            var recommended = await Api.GetRecommendedAsync(gids, 24, ct);
            if (recommended.Count > 0)
            {
                IsDemo = false;
                return recommended;
            }
        }
        catch
        {
            // 网络异常 → 演示数据
        }

        IsDemo = true;
        return DemoData.Home();
    }

    /// <summary>官方页：只显示米游社官方公告 / 活动 / 资讯。</summary>
    public async Task<IReadOnlyList<FeedItem>> GetOfficialAsync(CancellationToken ct = default)
    {
        try
        {
            var items = await Api.GetOfficialPostsAsync(Games.Take(4), 16, ct);
            if (items.Count > 0)
            {
                IsDemo = false;
                return items;
            }
        }
        catch
        {
            // 回落演示数据
        }

        IsDemo = true;
        return DemoData.Home().Where(i => i.IsOfficial).ToList() is { Count: > 0 } official
            ? official
            : DemoData.Home();
    }

    /// <summary>分区 / 版块目录（结果缓存，避免每次打开帖子页都请求）。</summary>
    public async Task<List<ForumSection>> GetForumSectionsAsync(CancellationToken ct = default)
    {
        _forumSections ??= await Api.GetForumSectionsAsync(ct);
        return _forumSections;
    }

    /// <summary>按分区 / 版块 / 排序读取帖子流。</summary>
    public async Task<(IReadOnlyList<FeedItem> Items, string LastId, bool IsLast)> GetForumFeedAsync(
        int gameId, int forumId, int sortType, int pageSize = 20, string lastId = "",
        CancellationToken ct = default)
    {
        var feed = await Api.GetForumFeedAsync(gameId, forumId, sortType, pageSize, lastId, ct);
        if (feed.Items.Count > 0) IsDemo = false;
        return feed;
    }

    /// <summary>角色管理里打开的游戏详情：该游戏官方帖流。</summary>
    public async Task<IReadOnlyList<FeedItem>> GetGamePostsAsync(int gameId, int size = 12,
        CancellationToken ct = default)
    {
        try
        {
            var items = await Api.GetGamePostsAsync(gameId, size, ct);
            if (items.Count > 0) IsDemo = false;
            return items;
        }
        catch
        {
            return Array.Empty<FeedItem>();
        }
    }

    public async Task<IReadOnlyList<FeedItem>> GetVideosAsync(CancellationToken ct = default)
    {
        var gameIds = new[] { 6, 5, 3, 2 };
        try
        {
            var videos = await Api.GetVideosAsync(gameIds, 20, 24, ct);
            if (videos.Count > 0)
            {
                IsDemo = false;
                return videos;
            }
        }
        catch
        {
            // 忽略
        }

        IsDemo = true;
        return DemoData.Videos();
    }

    /// <summary>
    /// 随机帖子流：用随机关键词走全站搜索，能把所有米游社板块的帖子混在一起；
    /// 搜索偶尔失败时再回落到版块列表。
    /// </summary>
    public async Task<IReadOnlyList<FeedItem>> GetRandomPostsAsync(int take, IReadOnlyCollection<string> exclude,
        CancellationToken ct = default)
    {
        var collected = new List<FeedItem>();

        for (var attempt = 0; attempt < 4 && collected.Count < take; attempt++)
        {
            var keyword = FeedKeywords[Random.Shared.Next(FeedKeywords.Length)];
            var lastId = _cursorPool.Count > 0 && Random.Shared.Next(0, 2) == 0
                ? _cursorPool[Random.Shared.Next(_cursorPool.Count)]
                : null;

            try
            {
                var search = await Api.SearchPostsAsync(keyword, take + 10, lastId, ct);
                if (!string.IsNullOrEmpty(search.LastId) && !_cursorPool.Contains(search.LastId))
                {
                    _cursorPool.Add(search.LastId);
                    if (_cursorPool.Count > 64) _cursorPool.RemoveAt(0);
                }

                collected.AddRange(search.Items.Where(p => !exclude.Contains(p.PostId)));
            }
            catch
            {
                // 单个关键词失败继续换一个
            }
        }

        // 搜索整体不可用时用版块列表兜底
        if (collected.Count == 0)
        {
            for (var attempt = 0; attempt < 3 && collected.Count == 0; attempt++)
            {
                var gids = Games[Random.Shared.Next(Games.Length)];
                var forumId = ForumIdFor(gids);
                try
                {
                    var posts = await Api.GetForumPostsAsync(gids, forumId, take + 10, ct,
                        Random.Shared.Next(1, 3));
                    collected.AddRange(posts.Where(p => !exclude.Contains(p.PostId)));
                }
                catch
                {
                    // 忽略
                }
            }
        }

        if (collected.Count > 0)
        {
            IsDemo = false;
            return collected
                .GroupBy(i => i.PostId)
                .Select(g => g.First())
                .OrderBy(_ => Random.Shared.Next())
                .Take(take)
                .ToList();
        }

        IsDemo = true;
        return DemoData.Home().OrderBy(_ => Random.Shared.Next()).Take(take).ToList();
    }

    /// <summary>官方全站搜索（首页搜索框用）。</summary>
    public async Task<IReadOnlyList<FeedItem>> SearchPostsAsync(string keyword, int take = 30,
        CancellationToken ct = default)
    {
        var collected = new List<FeedItem>();
        var lastId = string.Empty;
        for (var page = 0; page < 2 && collected.Count < take; page++)
        {
            var result = await Api.SearchPostsAsync(keyword, take, lastId, ct);
            collected.AddRange(result.Items);
            lastId = result.LastId;
            if (result.IsLast || string.IsNullOrEmpty(lastId)) break;
        }

        IsDemo = false;
        return collected.GroupBy(i => i.PostId).Select(g => g.First()).Take(take).ToList();
    }

    /// <summary>随机视频流：用视频类关键词在全站搜索，覆盖所有用户 / 所有板块发布的视频。</summary>
    public async Task<IReadOnlyList<FeedItem>> GetRandomVideosAsync(int take, IReadOnlyCollection<string> exclude,
        CancellationToken ct = default)
    {
        var collected = new List<FeedItem>();

        // 并行跑几组随机关键词搜索，避免 6 次串行请求把首屏拖到十几秒。
        var searches = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            var keyword = VideoKeywords[Random.Shared.Next(VideoKeywords.Length)];
            var lastId = _cursorPool.Count > 0 && Random.Shared.Next(0, 2) == 0
                ? _cursorPool[Random.Shared.Next(_cursorPool.Count)]
                : null;
            try
            {
                var search = await Api.SearchPostsAsync(keyword, take + 12, lastId, ct);
                return (Items: search.Items, search.LastId);
            }
            catch
            {
                return (Items: (IReadOnlyList<FeedItem>)Array.Empty<FeedItem>(), LastId: string.Empty);
            }
        }));

        foreach (var search in searches)
        {
            if (!string.IsNullOrEmpty(search.LastId) && !_cursorPool.Contains(search.LastId))
            {
                _cursorPool.Add(search.LastId);
                if (_cursorPool.Count > 64) _cursorPool.RemoveAt(0);
            }
            collected.AddRange(search.Items.Where(p => p.IsVideo && !string.IsNullOrEmpty(p.VideoUrl)
                                                         && !exclude.Contains(p.PostId)));
        }

        // 搜索常只返回少量视频；继续用版块列表并行补足随机池，让作者分布更均匀。
        var target = take * 2;
        if (collected.Count < target)
        {
            var forums = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
            {
                var gids = Games[Random.Shared.Next(Games.Length)];
                try
                {
                    return await Api.GetForumPostsAsync(gids, ForumIdFor(gids), target + 12, ct,
                        Random.Shared.Next(1, 4));
                }
                catch
                {
                    return (IReadOnlyList<FeedItem>)Array.Empty<FeedItem>();
                }
            }));

            foreach (var posts in forums)
            {
                collected.AddRange(posts.Where(p => p.IsVideo && !string.IsNullOrEmpty(p.VideoUrl)
                                                     && !exclude.Contains(p.PostId)));
            }
        }

        if (collected.Count > 0)
        {
            IsDemo = false;
            return collected
                .GroupBy(i => i.PostId)
                .Select(g => g.First())
                .OrderBy(_ => Random.Shared.Next())
                .Take(take)
                .ToList();
        }

        IsDemo = true;
        return DemoData.Videos().OrderBy(_ => Random.Shared.Next()).Take(take).ToList();
    }

    /// <summary>
    /// 动态页：只保留「我关注的人」发布的内容。
    /// 米游社没有公开的关注流接口，这里用带 Cookie 的推荐流（webHome）里 user.is_following=true 的帖子，
    /// 未登录时由调用方展示登录引导，不再回落到演示数据。
    /// </summary>
    public async Task<IReadOnlyList<MomentItem>> GetMomentsAsync(CancellationToken ct = default)
    {
        if (!Api.HasCookie) return Array.Empty<MomentItem>();

        // 0.1.83：先拿到关注列表，再逐个取作者最新 5 条动态（每人只请求一页）。
        // 旧实现每人一次性翻满 8 页 × 24 条，几十人并发会触发限流，接口空返回被误判成「暂无动态」。
        var users = await Api.GetFollowingAsync(ct);
        var posts = new List<MomentItem>();
        _momentOffsets.Clear();
        _momentFinished.Clear();
        if (users.Count > 0)
        {
            using var gate = new SemaphoreSlim(5);
            var tasks = users.Take(200).Select(async user =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var (items, next, isLast) = await Api.GetUserPostsPageAsync(user.Uid, string.Empty, 5, ct);
                    lock (_momentOffsets)
                    {
                        _momentOffsets[user.Uid] = next;
                        if (isLast) _momentFinished.Add(user.Uid);
                    }
                    var list = items.ToList();
                    foreach (var item in list)
                    {
                        if (string.IsNullOrWhiteSpace(item.AuthorUid)) item.AuthorUid = user.Uid;
                        if (string.IsNullOrWhiteSpace(item.Author)) item.Author = user.Nickname;
                    }
                    return list;
                }
                catch
                {
                    return new List<FeedItem>();
                }
                finally
                {
                    gate.Release();
                }
            }).ToArray();

            var lists = await Task.WhenAll(tasks);
            foreach (var list in lists)
            {
                if (posts.Count >= 1200) break;
                foreach (var item in list)
                {
                    posts.Add(ToMoment(item));
                }
            }
        }

        IsDemo = false;
        return posts
            .GroupBy(i => i.PostId)
            .Select(g => g.First())
            .OrderByDescending(i => i.CreatedAt)
            .ToList();
    }

    private readonly Dictionary<string, string> _momentOffsets = new();
    private readonly HashSet<string> _momentFinished = new();

    /// <summary>0.1.83：关注页向下滑时，为某位关注用户继续加载更早的动态（默认再取 15 条）。</summary>
    public async Task<IReadOnlyList<MomentItem>> GetMoreUserMomentsAsync(string uid, int size = 15,
        CancellationToken ct = default)
    {
        if (!Api.HasCookie || string.IsNullOrWhiteSpace(uid)) return Array.Empty<MomentItem>();
        if (_momentFinished.Contains(uid)) return Array.Empty<MomentItem>();
        var offset = _momentOffsets.TryGetValue(uid, out var stored) ? stored : string.Empty;
        var (items, next, isLast) = await Api.GetUserPostsPageAsync(uid, offset, size, ct);
        _momentOffsets[uid] = next;
        if (isLast) _momentFinished.Add(uid);
        return items.Select(i =>
        {
            if (string.IsNullOrWhiteSpace(i.AuthorUid)) i.AuthorUid = uid;
            return ToMoment(i);
        }).ToList();
    }

    private static MomentItem ToMoment(FeedItem i)
    {
        // 0.1.97：关注页原先只带正文（Summary），有 subject 的帖子看不到标题。
        // 这里同时保留标题与正文：标题单独显示在正文上方；正文为空或与标题重复时不再重复显示。
        var title = (i.Title ?? string.Empty).Trim();
        var body = (i.Summary ?? string.Empty).Trim();
        if (body.Length == 0) body = (i.Body ?? string.Empty).Trim();
        if (body.Length > 0 && title.Length > 0 &&
            string.Equals(body, title, StringComparison.OrdinalIgnoreCase))
        {
            body = string.Empty;
        }

        return new MomentItem
        {
            Id = i.PostId,
            PostId = i.PostId,
            Author = i.Author,
            AuthorUid = i.AuthorUid,
            Avatar = i.AuthorAvatar,
            TimeText = i.TimeText,
            CreatedAt = i.CreatedAt,
            Title = title,
            Text = body,
            Topic = string.IsNullOrEmpty(i.ForumName) ? string.Empty : $"#{i.ForumName}#",
            LikeText = i.LikeText,
            ReplyText = i.ReplyText,
            IsOfficial = i.IsOfficial,
            IsFollowing = true,
            IsVideo = i.IsVideo,
            VideoCover = i.Cover,
            DurationText = i.DurationText,
            Images = i.Images.Take(3).ToList(),
        };
    }

    /// <summary>关注页左侧导航使用的关注用户列表（UID / 昵称 / 头像）。</summary>
    public Task<IReadOnlyList<(string Uid, string Nickname, string Avatar)>> GetFollowingUsersAsync(
        CancellationToken ct = default)
        => Api.GetFollowingAsync(ct);

    public async Task<FeedItem> GetDetailAsync(FeedItem item, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(item.PostId) || item.PostId.StartsWith("demo", StringComparison.OrdinalIgnoreCase))
        {
            return item;
        }

        try
        {
            var detail = await Api.GetPostFullAsync(item.PostId, ct);
            if (detail is not null)
            {
                detail.Author = item.Author;
                detail.AuthorAvatar = item.AuthorAvatar;
                detail.IsVideo = item.IsVideo;
                if (string.IsNullOrWhiteSpace(detail.VideoUrl)) detail.VideoUrl = item.VideoUrl;
                detail.DurationText = item.DurationText;
                detail.Images = detail.Images.Count > 0 ? detail.Images : item.Images;
                detail.Title = string.IsNullOrWhiteSpace(detail.Title) ? item.Title : detail.Title;
                if (string.IsNullOrWhiteSpace(detail.WebUrl)) detail.WebUrl = item.WebUrl;
                return detail;
            }
        }
        catch
        {
            // 失败时显示列表页已缓存的信息
        }

        return item;
    }

    private static int ForumIdFor(int gameId) => gameId switch
    {
        2 => 28,
        5 => 47,
        6 => 53,
        3 => 40,
        8 => 58,
        _ => 47,
    };
}
