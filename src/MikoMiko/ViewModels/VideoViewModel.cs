using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MikoMiko.Models;
using MikoMiko.Services;
using System.Collections.ObjectModel;
using System.IO;

namespace MikoMiko.ViewModels;

/// <summary>视频页：随机视频流，上下滑动切换。</summary>
public sealed partial class VideoViewModel : ObservableObject
{
    private readonly ContentService _content;
    private readonly Action<string>? _openUser;
    private readonly AppSettings? _settings;
    private List<FeedItem> _all = new();
    private readonly HashSet<string> _seen = new();
    private readonly HashSet<string> _batchAuthors = new();
    private readonly HashSet<string> _batchOfficialVideos = new();
    private readonly VideoAuthorHistory _authorHistory;
    private readonly VideoAuthorHistory _officialHistory;
    private int _downloadTextVersion;

    public VideoViewModel(ContentService content, Action<string>? openUser = null, AppSettings? settings = null,
        VideoAuthorHistory? authorHistory = null, VideoAuthorHistory? officialHistory = null)
    {
        _content = content;
        _openUser = openUser;
        _settings = settings;
        // 普通用户账号 6 小时内不再重复出现；官方账号 3 小时内不再重复出现。
        _authorHistory = authorHistory ?? new VideoAuthorHistory(
            Path.Combine(SettingsService.DataDirectory, "video-user-history.json"),
            TimeSpan.FromHours(6));
        _officialHistory = officialHistory ?? new VideoAuthorHistory(
            Path.Combine(SettingsService.DataDirectory, "video-official-history.json"),
            TimeSpan.FromHours(3));
    }

    public ObservableCollection<FeedItem> Videos { get; } = new();
    public ObservableCollection<FeedItem> Related { get; } = new();
    public ObservableCollection<CommentItem> Comments { get; } = new();
    private readonly List<CommentItem> _allComments = new();

    /// <summary>视频点赞数单独暴露，避免通知 Selected 引起播放器重建。</summary>
    [ObservableProperty] private string _videoLikeText = "0";
    [ObservableProperty] private bool _isCommentLatest;

    [ObservableProperty] private FeedItem? _selected;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isLoadingMore;
    [ObservableProperty] private bool _isDemo;
    [ObservableProperty] private bool _hasSource;
    [ObservableProperty] private string _statusText = string.Empty;

    partial void OnStatusTextChanged(string value)
    {
        IsBuffering = value.StartsWith("正在缓冲", StringComparison.Ordinal)
                      || value.StartsWith("正在加载", StringComparison.Ordinal);
    }
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _isMuted;
    [ObservableProperty] private double _volume = 60;
    [ObservableProperty] private bool _showDanmaku = true;
    /// <summary>视频左下角的 UP 主与标题信息，默认常驻显示。</summary>
    [ObservableProperty] private bool _showPageInfo = true;
    /// <summary>页面信息关闭时连同弹幕层一起隐藏。</summary>
    public bool ShowDanmakuLayer => ShowPageInfo && ShowDanmaku;
    partial void OnShowPageInfoChanged(bool value) => OnPropertyChanged(nameof(ShowDanmakuLayer));
    partial void OnShowDanmakuChanged(bool value) => OnPropertyChanged(nameof(ShowDanmakuLayer));
    [ObservableProperty] private string _speedText = "倍速";
    [ObservableProperty] private string _filter = string.Empty;
    [ObservableProperty] private string _indexText = string.Empty;
    [ObservableProperty] private bool _isLiked;
    [ObservableProperty] private bool _isFavorited;
    [ObservableProperty] private bool _isFollowingAuthor;
    [ObservableProperty] private string _toast = string.Empty;
    private System.Windows.Threading.DispatcherTimer? _toastTimer;
    private string _toastShown = string.Empty;

    /// <summary>轻提示显示后约 2 秒自动消失，不阻断操作。</summary>
    partial void OnToastChanged(string value)
    {
        _toastTimer?.Stop();
        _toastShown = value;
        if (string.IsNullOrEmpty(value)) return;
        _toastTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
        _toastTimer.Tick -= OnToastTimerTick;
        _toastTimer.Tick += OnToastTimerTick;
        _toastTimer.Start();
    }

    private void OnToastTimerTick(object? sender, EventArgs e)
    {
        _toastTimer?.Stop();
        if (Toast == _toastShown) Toast = string.Empty;
    }
    [ObservableProperty] private bool _isCommentsOpen;
    [ObservableProperty] private string _commentInput = string.Empty;
    [ObservableProperty] private string _commentStatus = string.Empty;
    [ObservableProperty] private bool _canComment;
    [ObservableProperty] private string _qualityText = "自动";
    /// <summary>清晰度切换后递增，播放器据此重新取源并保持当前进度。</summary>
    [ObservableProperty] private int _sourceVersion;
    [ObservableProperty] private bool _isBuffering;
    [ObservableProperty] private bool _isQualityOpen;
    [ObservableProperty] private bool _isSpeedOpen;
    [ObservableProperty] private double _speedRatio = 1.0;
    [ObservableProperty] private string _replyTargetId = "0";
    [ObservableProperty] private string _replyTargetName = string.Empty;
    [ObservableProperty] private bool _hasReplyTarget;
    [ObservableProperty] private string _danmakuPlaceholder = "请输入文本";
    [ObservableProperty] private bool _isDownloading;
    [ObservableProperty] private string _downloadText = string.Empty;

    public IReadOnlyList<string> QualityOptions { get; } = new[] { "自动", "1080P", "720P", "480P" };
    public IReadOnlyList<string> SpeedOptions { get; } = new[] { "0.5×", "0.75×", "1.0×", "1.25×", "1.5×", "2.0×" };

    public string FavoriteText => IsFavorited ? "已收藏" : Localization.Loc.Instance["Video.Favorite"];
    partial void OnIsFavoritedChanged(bool value) => OnPropertyChanged(nameof(FavoriteText));

    public string FollowText => IsFollowingAuthor ? "已关注" : "关注";
    partial void OnIsFollowingAuthorChanged(bool value) => OnPropertyChanged(nameof(FollowText));

    public string CommentCountText
    {
        get
        {
            if (Selected is null) return "0";
            if (Comments.Count > 0) return Comments.Count.ToString();
            return string.IsNullOrWhiteSpace(Selected.ReplyText) ? "0" : Selected.ReplyText;
        }
    }

    public async Task LoadAsync()
    {
        if (_all.Count > 0)
        {
            return;
        }

        await ReloadAsync();
    }

    /// <summary>点「视频」导航时刷新一批新的随机视频（覆盖所有用户 / 所有板块）。</summary>
    public async Task RefreshAsync()
    {
        await ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        IsLoading = true;
        IsPlaying = false;
        StatusText = Localization.Loc.Instance["Common.Loading"];
        try
        {
            _seen.Clear();
            _batchAuthors.Clear();
            _batchOfficialVideos.Clear();
            _all.Clear();
            Videos.Clear();
            var fetched = await _content.GetRandomVideosAsync(36, _seen);
            foreach (var item in fetched)
            {
                if (!CanPushAuthor(item)) continue;
                _seen.Add(item.PostId);
                MarkBatch(item);
                _all.Add(item);
                Videos.Add(item);
                if (Videos.Count >= 12) break;
            }
            IsDemo = _content.IsDemo;

            // 冷却期内不重复推送任何账号；候选不足时宁可提示稍后刷新，也不打破 3/6 小时规则。

            if (Videos.Count > 0)
            {
                Select(Videos[0]);
                StatusText = string.Empty;
            }
            else
            {
                StatusText = "暂时没有可推荐的视频，请稍后刷新";
            }
        }
        catch
        {
            StatusText = Localization.Loc.Instance["Common.Fail"];
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>离开视频页时暂停，不保留声音与播放状态。</summary>
    public void Pause()
    {
        IsPlaying = false;
    }

    /// <summary>切到别的页面再回来时回到默认样子：评论区收起。</summary>
    public void ResetToDefault()
    {
        if (IsCommentsOpen) IsCommentsOpen = false;
    }

    public void Select(FeedItem item)
    {
        // 真正展示给用户时才写入后台记录：普通账号 6 小时、官方账号 3 小时内不再推送。
        if (item.IsOfficial)
        {
            var authorKey = AuthorKeyOf(item);
            if (authorKey.Length > 0) _officialHistory.Remember(item.AuthorUid, item.Author);
            else
            {
                var videoKey = OfficialVideoKeyOf(item);
                if (videoKey.Length > 0) _officialHistory.RememberKey(videoKey, item.AuthorUid, item.Author);
            }
        }
        else
        {
            _authorHistory.Remember(item.AuthorUid, item.Author);
        }
        MarkBatch(item);
        Selected = item;
        VideoLikeText = item.LikeText;
        HasSource = !string.IsNullOrWhiteSpace(item.VideoUrl);
        IsPlaying = false;
        IsLiked = false;
        IsFavorited = false;
        ReplyTargetId = "0";
        ReplyTargetName = string.Empty;
        HasReplyTarget = false;
        IsFollowingAuthor = item.IsFollowing;
        Toast = string.Empty;
        StatusText = string.Empty;
        Related.Clear();
        foreach (var other in _all.Where(v => v.PostId != item.PostId).Take(8)) Related.Add(other);

        // 0.1.4 去掉「第 n/N 个」序号；在播放数前展示作者关注数。
        IndexText = string.Empty;
        CanComment = _content.Api.HasCookie;
        CommentStatus = string.Empty;
        Comments.Clear();
        _ = LoadCommentsAsync(item);
        // 已登录时以服务端为准刷新本条的点赞 / 收藏 / 关注态与计数（防串台：回调里再校验 postId）。
        if (CanComment) _ = RefreshStatusAsync(item);
        if (string.IsNullOrWhiteSpace(item.AuthorFansText))
        {
            _ = LoadAuthorFansAsync(item);
        }

        if (!HasSource) _ = ResolveSourceAsync(item);
        _ = PreloadNextAsync();
    }

    private async Task LoadAuthorFansAsync(FeedItem item)
    {
        var fans = await _content.Api.GetAuthorFansAsync(item.AuthorUid);
        if (string.IsNullOrEmpty(fans) || Selected?.PostId != item.PostId) return;
        item.AuthorFansText = fans;
        if (Selected?.PostId == item.PostId) OnPropertyChanged(nameof(Selected));
    }

    /// <summary>按官方 getPostFull 返回的 self_operation / stat 校正当前项的点赞、收藏、关注态与计数。</summary>
    private async Task RefreshStatusAsync(FeedItem item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.PostId) || !_content.Api.HasCookie) return;
        var postId = item.PostId;
        try
        {
            var status = await _content.Api.GetPostStatusAsync(postId);
            if (status is null || Selected?.PostId != postId) return;

            IsLiked = status.IsLiked;
            IsFavorited = status.IsFavorited;
            IsFollowingAuthor = status.IsFollowingAuthor;
            item.IsFollowing = status.IsFollowingAuthor;

            var likeText = status.LikeCount > 0 ? MiyousheApi.FormatCount(status.LikeCount) : string.Empty;
            item.LikeText = likeText;
            VideoLikeText = string.IsNullOrWhiteSpace(likeText) ? "0" : likeText;
            OnPropertyChanged(nameof(CommentCountText));
        }
        catch
        {
            // 状态刷新失败保持本地态，不影响播放
        }
    }

    /// <summary>右侧评论：同步米游社该视频帖的一级热评。</summary>
    private async Task LoadCommentsAsync(FeedItem item)
    {
        try
        {
            var replies = await _content.Api.GetRepliesAsync(item.PostId);
            if (Selected?.PostId != item.PostId) return;
            _allComments.Clear();
            _allComments.AddRange(replies);
            ApplyCommentSort();
            OnPropertyChanged(nameof(CommentCountText));
        }
        catch
        {
            // 评论区加载失败不影响播放
        }
    }

    [RelayCommand]
    private void ToggleComments()
    {
        // 1.1.20：未登录也能浏览评论区（只读）；回复 / 点赞 / 收藏等写操作才提示登录。
        IsCommentsOpen = !IsCommentsOpen;
        if (IsCommentsOpen && Selected is not null && _allComments.Count == 0) _ = LoadCommentsAsync(Selected);
    }

    [RelayCommand]
    private async Task SendCommentAsync()
    {
        if (Selected is null) return;
        CanComment = _content.Api.HasCookie;
        if (!CanComment)
        {
            Toast = "请先登录账号";
            CommentStatus = "请先登录账号";
            return;
        }

        var text = CommentInput.Trim();
        if (string.IsNullOrWhiteSpace(text)) return;
        CommentStatus = "正在发送…";
        var result = await _content.Api.ReleaseReplyAsync(Selected.PostId, text,
            string.IsNullOrWhiteSpace(ReplyTargetId) ? "0" : ReplyTargetId);
        if (!result.Ok)
        {
            CommentStatus = result.Message;
            return;
        }

        CommentInput = string.Empty;
        CommentStatus = string.Empty;
        ReplyTargetId = "0";
        ReplyTargetName = string.Empty;
        HasReplyTarget = false;
        await LoadCommentsAsync(Selected);
    }

    /// <summary>选择要回复的评论（与米游社楼中楼一致，挂到该一级评论下）。</summary>
    [RelayCommand]
    private void ReplyTo(CommentItem? comment)
    {
        if (comment is null) return;
        if (!_content.Api.HasCookie)
        {
            Toast = "请先登录账号";
            return;
        }
        var target = !string.IsNullOrWhiteSpace(comment.RootReplyId) ? comment.RootReplyId : comment.ReplyId;
        ReplyTargetId = string.IsNullOrWhiteSpace(target) ? "0" : target;
        ReplyTargetName = comment.Author;
        HasReplyTarget = true;
        CommentStatus = string.Empty;
    }

    [RelayCommand]
    private void CancelReply()
    {
        ReplyTargetId = "0";
        ReplyTargetName = string.Empty;
        HasReplyTarget = false;
        CommentStatus = string.Empty;
    }

    [RelayCommand]
    private void LikeComment(CommentItem? comment)
    {
        if (comment is null) return;
        if (!_content.Api.HasCookie)
        {
            Toast = "请先登录账号";
            return;
        }
        comment.IsLiked = !comment.IsLiked;
        comment.LikeText = BumpCount(comment.LikeText, comment.IsLiked);
        if (comment.IsLiked)
        {
            comment.IsDisliked = false;
            comment.IsCollapsed = false;
        }
    }

    [RelayCommand]
    private void DislikeComment(CommentItem? comment)
    {
        if (comment is null) return;
        if (!_content.Api.HasCookie)
        {
            Toast = "请先登录账号";
            return;
        }
        comment.IsDisliked = !comment.IsDisliked;
        comment.DislikeText = BumpCount(comment.DislikeText, comment.IsDisliked);
        comment.IsCollapsed = comment.IsDisliked;
        if (comment.IsDisliked) comment.IsLiked = false;
    }

    [RelayCommand]
    private void SortCommentsDefault()
    {
        if (!IsCommentLatest) return;
        IsCommentLatest = false;
        ApplyCommentSort();
    }

    [RelayCommand]
    private void SortCommentsLatest()
    {
        if (IsCommentLatest) return;
        IsCommentLatest = true;
        ApplyCommentSort();
    }

    private void ApplyCommentSort()
    {
        var ordered = IsCommentLatest
            ? _allComments.OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.ReplyId).ToList()
            : _allComments;
        Comments.Clear();
        foreach (var comment in ordered) Comments.Add(comment);
    }

    [RelayCommand]
    private void OpenCommentUser(CommentItem? comment)
    {
        if (comment is null || string.IsNullOrWhiteSpace(comment.UserId)) return;
        _openUser?.Invoke(comment.UserId);
    }

    /// <summary>普通作者 1 天内只推送一次；官方视频按 BV 号 2 小时内只推送一次。</summary>
    private bool CanPushAuthor(FeedItem item)
    {
        if (item.IsOfficial)
        {
            var authorKey = AuthorKeyOf(item);
            if (authorKey.Length == 0) return true;
            return !_batchOfficialVideos.Contains(authorKey) &&
                   !_officialHistory.IsBlocked(item.AuthorUid, item.Author);
        }

        var key = AuthorKeyOf(item);
        if (key.Length == 0) return true;
        if (_batchAuthors.Contains(key)) return false;
        return !_authorHistory.IsBlocked(item.AuthorUid, item.Author);
    }

    private bool IsDuplicatedInBatch(FeedItem item)
    {
        if (item.IsOfficial)
        {
            var officialKey = AuthorKeyOf(item);
            return officialKey.Length > 0 && _batchOfficialVideos.Contains(officialKey);
        }

        var key = AuthorKeyOf(item);
        return key.Length > 0 && _batchAuthors.Contains(key);
    }

    private void MarkBatch(FeedItem item)
    {
        if (item.IsOfficial)
        {
            var officialKey = AuthorKeyOf(item);
            if (officialKey.Length == 0) officialKey = OfficialVideoKeyOf(item);
            if (officialKey.Length > 0) _batchOfficialVideos.Add(officialKey);
            return;
        }

        var key = AuthorKeyOf(item);
        if (key.Length > 0) _batchAuthors.Add(key);
    }

    private static string OfficialVideoKeyOf(FeedItem item)
    {
        var bvid = item.Bvid?.Trim() ?? string.Empty;
        if (bvid.Length > 0) return "bvid:" + bvid;
        var postId = item.PostId?.Trim() ?? string.Empty;
        if (postId.Length > 0) return "post:" + postId;
        var author = AuthorKeyOf(item);
        return author.Length > 0 ? "official:" + author : string.Empty;
    }

    private static string AuthorKeyOf(FeedItem item)
    {
        var uid = item.AuthorUid?.Trim() ?? string.Empty;
        if (uid.Length > 0) return "uid:" + uid;
        var name = item.Author?.Trim() ?? string.Empty;
        return name.Length > 0 ? "name:" + name : string.Empty;
    }

    private static string BumpCount(string text, bool up)
    {
        var trimmed = (text ?? string.Empty).Trim();
        var unit = string.Empty;
        var number = 0.0;
        if (trimmed.EndsWith("万"))
        {
            unit = "万";
            number = double.TryParse(trimmed.TrimEnd('万'), out var w) ? w * 10000 : 0;
        }
        else
        {
            number = double.TryParse(trimmed, out var n) ? n : 0;
        }
        number = Math.Max(0, number + (up ? 1 : -1));
        if (number >= 10000 || unit == "万" && number >= 10000)
            return $"{number / 10000:0.#}万";
        return number <= 0 ? string.Empty : ((long)number).ToString();
    }

    [RelayCommand]
    private void ToggleQuality()
    {
        IsQualityOpen = !IsQualityOpen;
        IsSpeedOpen = false;
    }

    /// <summary>右上角三点：画质选择 + 下载视频。</summary>
    [RelayCommand]
    private void ToggleKebab()
    {
        IsQualityOpen = !IsQualityOpen;
        IsSpeedOpen = false;
    }

    [RelayCommand]
    private async Task DownloadVideoAsync()
    {
        if (Selected is null || IsDownloading) return;
        IsQualityOpen = false;
        IsDownloading = true;
        _ = ShowDownloadTextAsync("正在准备下载…");
        try
        {
            if (string.IsNullOrWhiteSpace(Selected.VideoUrl))
            {
                await RefreshSourceAsync();
            }
            if (string.IsNullOrWhiteSpace(Selected.VideoUrl))
            {
                await ShowDownloadTextAsync("该视频没有可下载的直链");
                return;
            }

            var directory = DownloadService.ResolveDirectory(_settings ?? new AppSettings());
            var name = string.IsNullOrWhiteSpace(Selected.Title)
                ? $"{Selected.Author}_{Selected.PostId}"
                : Selected.Title;
            var path = await DownloadService.DownloadAsync(Selected.VideoUrl, directory, name, ".mp4");
            await ShowDownloadTextAsync("下载完成");
        }
        catch (Exception ex)
        {
            await ShowDownloadTextAsync("下载失败：" + ex.Message);
        }
        finally
        {
            IsDownloading = false;
        }
    }

    /// <summary>下载过程中的文本提示统一只保留 3 秒，避免遮挡播放器。</summary>
    private async Task ShowDownloadTextAsync(string text, int seconds = 3)
    {
        var version = ++_downloadTextVersion;
        DownloadText = text;
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        if (version == _downloadTextVersion) DownloadText = string.Empty;
    }

    [RelayCommand]
    private async Task PickQuality(string? quality)
    {
        if (string.IsNullOrWhiteSpace(quality)) return;
        IsQualityOpen = false;
        if (QualityText == quality) return;
        QualityText = quality;
        _content.Api.Quality = quality == "自动" ? "" : quality;
        var wasPlaying = IsPlaying;
        await RefreshSourceAsync();
        SourceVersion++;
        if (wasPlaying) IsPlaying = true;
    }

    [RelayCommand]
    private void ToggleSpeed()
    {
        IsSpeedOpen = !IsSpeedOpen;
        IsQualityOpen = false;
    }

    [RelayCommand]
    private void PickSpeed(string? speed)
    {
        if (string.IsNullOrWhiteSpace(speed)) return;
        IsSpeedOpen = false;
        var value = double.TryParse(speed.TrimEnd('×', 'x'), out var parsed) ? parsed : 1.0;
        SpeedRatio = Math.Clamp(value, 0.5, 2.0);
        SpeedText = $"{SpeedRatio:0.##}×";
    }

    [RelayCommand]
    private void ToggleDanmaku() => ShowDanmaku = !ShowDanmaku;

    [RelayCommand]
    private void TogglePageInfo() => ShowPageInfo = !ShowPageInfo;

    /// <summary>「自动」按钮真实切清晰度：自动 → 1080P → 720P → 480P 循环。</summary>
    public async Task ChangeQualityAsync()
    {
        var next = QualityText switch
        {
            "自动" => "1080P",
            "1080P" => "720P",
            "720P" => "480P",
            _ => "自动",
        };
        QualityText = next;
        _content.Api.Quality = next == "自动" ? "" : next;
        await RefreshSourceAsync();
        SourceVersion++;
    }

    private const int PrefetchCount = 5;
    private static readonly SemaphoreSlim PrefetchGate = new(2);

    /// <summary>当前视频播放时，后台解析并缓存后面 5 条，下滑时直接本地播放。</summary>
    private async Task PreloadNextAsync()
    {
        if (Selected is null) return;
        var index = Videos.IndexOf(Selected);
        var downloads = new List<Task>();
        for (var i = 1; i <= PrefetchCount && index + i < Videos.Count; i++)
        {
            var item = Videos[index + i];
            try
            {
                if (string.IsNullOrWhiteSpace(item.VideoUrl))
                {
                    var detail = await _content.GetDetailAsync(item);
                    if (!string.IsNullOrWhiteSpace(detail.VideoUrl)) item.VideoUrl = detail.VideoUrl;
                }

                if (string.IsNullOrWhiteSpace(item.AuthorFansText))
                {
                    _ = LoadAuthorFansAsync(item);
                }

                var url = item.VideoUrl;
                if (!string.IsNullOrWhiteSpace(url) && VideoCacheService.TryGetCached(url) is null)
                {
                    downloads.Add(DownloadForPrefetchAsync(url));
                }
            }
            catch
            {
                // 预加载失败下次进入再补
            }
        }

        await Task.WhenAll(downloads);
    }

    /// <summary>最多同时预缓冲 2 条，避免和正在播放的视频抢带宽。</summary>
    private static async Task DownloadForPrefetchAsync(string url)
    {
        await PrefetchGate.WaitAsync();
        try
        {
            if (VideoCacheService.TryGetCached(url) is null)
            {
                await VideoCacheService.GetLocalAsync(url);
            }
        }
        catch
        {
            // 预缓冲失败不影响下滑时的即时加载
        }
        finally
        {
            PrefetchGate.Release();
        }
    }

    /// <summary>向下滑：切到下一个随机视频，接近末尾时自动补充。</summary>
    public async Task NextAsync()
    {
        if (Videos.Count == 0) return;

        var index = Selected is null ? 0 : Videos.IndexOf(Selected);
        if (index + 4 >= Videos.Count - 1) await LoadMoreAsync();
        if (index >= Videos.Count - 1) return;

        var wasPlaying = IsPlaying;
        Select(Videos[index + 1]);
        if (wasPlaying) IsPlaying = true;
    }

    /// <summary>向上滑：回到上一个视频。</summary>
    public void Previous()
    {
        if (Selected is null) return;
        var index = Videos.IndexOf(Selected);
        if (index <= 0) return;

        var wasPlaying = IsPlaying;
        Select(Videos[index - 1]);
        if (wasPlaying) IsPlaying = true;
    }

    /// <summary>追加一批随机视频。</summary>
    public async Task LoadMoreAsync()
    {
        if (IsLoadingMore || IsLoading) return;

        IsLoadingMore = true;
        try
        {
            var more = await _content.GetRandomVideosAsync(20, _seen);
            foreach (var item in more)
            {
                if (_seen.Contains(item.PostId) || !CanPushAuthor(item)) continue;
                _seen.Add(item.PostId);
                MarkBatch(item);
                _all.Add(item);
                Videos.Add(item);
            }

            if (Selected is not null)
            {
                IndexText = string.Empty;
            }
        }
        catch
        {
            // 忽略
        }
        finally
        {
            IsLoadingMore = false;
        }
    }

    /// <summary>播放失败时重新向详情接口要一次带签名的直链（列表里的地址常已过期）。</summary>
    public async Task<bool> RefreshSourceAsync()
    {
        if (Selected is null) return false;
        try
        {
            var detail = await _content.GetDetailAsync(Selected);
            if (string.IsNullOrWhiteSpace(detail.VideoUrl)) return false;
            Selected.VideoUrl = detail.VideoUrl;
            HasSource = true;
            OnPropertyChanged(nameof(HasSource));
            OnPropertyChanged(nameof(Selected));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private int _skipAttempts;

    /// <summary>列表页可能只给出封面，点开后再补一次详情以拿到可播放直链。</summary>
    private async Task ResolveSourceAsync(FeedItem item)
    {
        try
        {
            var detail = await _content.GetDetailAsync(item);
            if (!string.IsNullOrWhiteSpace(detail.VideoUrl))
            {
                _skipAttempts = 0;
                item.VideoUrl = detail.VideoUrl;
                if (Selected?.PostId == item.PostId)
                {
                    HasSource = true;
                    OnPropertyChanged(nameof(Selected));
                }
                return;
            }
        }
        catch
        {
            // 保持无源状态
        }

        // 这条内容确实没有视频（图文帖混进了视频流），自动滑到下一条
        if (Selected?.PostId == item.PostId && _skipAttempts < 4)
        {
            _skipAttempts++;
            await NextAsync();
        }
    }

    [RelayCommand]
    private void Play(FeedItem? item)
    {
        if (item is not null) Select(item);
    }

    [RelayCommand]
    private void TogglePlay()
    {
        if (Selected is null) return;
        if (!HasSource)
        {
            StatusText = "正在缓冲视频…";
            _ = ResolveAndPlayAsync(Selected);
            return;
        }
        IsPlaying = !IsPlaying;
    }

    private async Task ResolveAndPlayAsync(FeedItem item)
    {
        await ResolveSourceAsync(item);
        if (Selected?.PostId == item.PostId && HasSource) IsPlaying = true;
    }

    [RelayCommand]
    private Task Next() => NextAsync();

    [RelayCommand]
    private void PreviousVideo() => Previous();

    /// <summary>关注 / 取消关注视频作者（同步米游社）。</summary>
    [RelayCommand]
    private void OpenAuthor()
    {
        if (Selected is not null && !string.IsNullOrWhiteSpace(Selected.AuthorUid))
            _openUser?.Invoke(Selected.AuthorUid);
    }

    [RelayCommand]
    private async Task FollowAuthor()
    {
        if (Selected is null || string.IsNullOrWhiteSpace(Selected.AuthorUid)) return;
        if (!_content.Api.HasCookie)
        {
            Toast = "请先登录账号";
            return;
        }

        var next = !IsFollowingAuthor;
        var ok = await _content.Api.SetFollowAsync(Selected.AuthorUid, next);
        if (ok)
        {
            IsFollowingAuthor = next;
            Selected.IsFollowing = next;
            // 成功后以服务端状态为准再校正一次图标态。
            _ = RefreshStatusAsync(Selected);
        }
        else
        {
            IsFollowingAuthor = !next;
            Selected.IsFollowing = !next;
            Toast = "关注失败，请稍后重试";
        }
    }

    /// <summary>点赞：本地先给反馈，成功后以服务端状态为准校正；失败恢复图标态并给出简短失败提示。</summary>
    [RelayCommand]
    private async Task Like()
    {
        if (Selected is null) return;
        if (!_content.Api.HasCookie)
        {
            Toast = "请先登录账号";
            return;
        }

        var item = Selected;
        var next = !IsLiked;
        IsLiked = next;
        item.LikeText = BumpCount(item.LikeText, next);
        VideoLikeText = item.LikeText;

        var ok = await _content.Api.LikePostAsync(item.PostId, cancel: !next);
        if (ok)
        {
            // 成功不弹文本提示；重新拉取服务端状态校正图标与计数。
            _ = RefreshStatusAsync(item);
        }
        else
        {
            IsLiked = !next;
            item.LikeText = BumpCount(item.LikeText, !next);
            VideoLikeText = item.LikeText;
            Toast = "点赞失败，请稍后重试";
        }
    }

    /// <summary>收藏 / 取消收藏：成功不弹文本提示，以服务端状态为准校正；失败恢复图标态。</summary>
    [RelayCommand]
    private async Task Favorite()
    {
        if (Selected is null) return;
        if (!_content.Api.HasCookie)
        {
            Toast = "请先登录账号";
            return;
        }

        var item = Selected;
        var next = !IsFavorited;
        IsFavorited = next;

        var ok = await _content.Api.FavoritePostAsync(item.PostId, cancel: !next);
        if (ok)
        {
            _ = RefreshStatusAsync(item);
        }
        else
        {
            IsFavorited = !next;
            Toast = "收藏失败，请稍后重试";
        }
    }

    [RelayCommand]
    private void OpenInBrowser()
    {
        if (Selected is null) return;
        // 1.1.20：未登录也能打开发布页浏览；只是真正发布需要在官方页面里自行登录。
        if (string.IsNullOrWhiteSpace(Selected.WebUrl)) return;
        try
        {
            App.Shell.OpenLink(Selected.WebUrl);
        }
        catch
        {
            // 忽略打开失败
        }
    }

    public void ApplySearch(string text)
    {
        Filter = text ?? string.Empty;
        var keyword = Filter.Trim();
        Videos.Clear();
        var list = string.IsNullOrEmpty(keyword)
            ? _all
            : _all.Where(v => v.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                              || v.Author.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        foreach (var item in list) Videos.Add(item);
    }
}
