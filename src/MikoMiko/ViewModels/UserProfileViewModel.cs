using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MikoMiko.Models;
using MikoMiko.Services;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MikoMiko.ViewModels;

/// <summary>其他用户的「我的」主页：资料、认证、标签、游戏角色与四类内容。</summary>
public sealed partial class UserProfileViewModel : ObservableObject
{
    private readonly ContentService _content;
    private readonly Action<FeedItem> _openPost;
    private readonly Action<UserCollectionItem>? _openCollection;
    private readonly MiHoYoLoginService _login = new();
    private readonly List<FeedItem> _allPosts = new();

    public UserProfileViewModel(
        ContentService content,
        string uid,
        Action<FeedItem> openPost,
        Action<UserCollectionItem>? openCollection = null)
    {
        _content = content;
        Uid = uid;
        _openPost = openPost;
        _openCollection = openCollection;
        Tabs = new ObservableCollection<ChoiceOption>
        {
            new("posts", "TA 的发布") { IsSelected = true },
            new("replies", "TA 的评论"),
            new("collections", "TA 的合集"),
            new("favorites", "TA 的收藏"),
        };
    }

    public string Uid { get; }
    public string Banner { get; } = "pack://application:,,,/Assets/Profile/banner.png";
    public Action? CloseRequested { get; set; }
    /// <summary>点游戏卡 → 跳转该用户的游戏账号详情页（由 Shell 层托管覆盖层）。</summary>
    public Action<GameAccount>? OpenGameRequested { get; set; }

    public ObservableCollection<ChoiceOption> Tabs { get; }
    public ObservableCollection<string> Tags { get; } = new();
    public ObservableCollection<FeedItem> Posts { get; } = new();
    public ObservableCollection<UserReplyItem> Replies { get; } = new();
    public ObservableCollection<UserCollectionItem> Collections { get; } = new();
    public ObservableCollection<FeedItem> Favorites { get; } = new();
    public ObservableCollection<GameAccount> Games { get; } = new();

    [ObservableProperty] private string _nickname = "用户";
    [ObservableProperty] private string _avatar = string.Empty;
    [ObservableProperty] private string _introduce = string.Empty;
    [ObservableProperty] private string _levelText = string.Empty;
    /// <summary>米游社等级数字，用来选官方等级徽标的色档（Lv.1–4 绿、5–8 蓝、9–12 紫、13–16 金、17+ 红）。</summary>
    [ObservableProperty] private int _level;
    [ObservableProperty] private string _ipRegion = string.Empty;
    [ObservableProperty] private string _certification = string.Empty;
    [ObservableProperty] private string _fansText = "0";
    [ObservableProperty] private string _followingText = "0";
    [ObservableProperty] private string _likeText = "0";
    [ObservableProperty] private string _postText = "0";
    [ObservableProperty] private string _userUidText = string.Empty;
    [ObservableProperty] private string _identityBadgeText = string.Empty;
    [ObservableProperty] private string _identityBadgeKind = "Personal";
    /// <summary>认证标签的语义类型（官方金 / 企业紫 / 个人蓝），用于 SemanticBadge 取官方配色。</summary>
    [ObservableProperty] private string _certificationKind = "Personal";
    [ObservableProperty] private string _identityBadgeBackground = "#FF6FA5";
    [ObservableProperty] private string _identityBadgeForeground = "#FFFFFF";
    [ObservableProperty] private bool _showIdentityBadge;
    [ObservableProperty] private bool _isFollowing;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private string _selectedTab = "posts";
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private bool _hasPosts;
    [ObservableProperty] private bool _hasReplies;
    [ObservableProperty] private bool _hasCollections;
    [ObservableProperty] private bool _hasFavorites;
    [ObservableProperty] private bool _hasGames;
    [ObservableProperty] private bool _hasTags;

    public bool HasIntroduce => !string.IsNullOrWhiteSpace(Introduce);
    public bool HasCertification => !string.IsNullOrWhiteSpace(Certification);
    public string FollowText => IsFollowing ? "已关注" : "关注";
    public bool IsPostsTab => SelectedTab == "posts";
    public bool IsRepliesTab => SelectedTab == "replies";
    public bool IsCollectionsTab => SelectedTab == "collections";
    public bool IsFavoritesTab => SelectedTab == "favorites";

    partial void OnIntroduceChanged(string value) => OnPropertyChanged(nameof(HasIntroduce));
    partial void OnCertificationChanged(string value) => OnPropertyChanged(nameof(HasCertification));
    partial void OnIsFollowingChanged(bool value) => OnPropertyChanged(nameof(FollowText));
    partial void OnSelectedTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsPostsTab));
        OnPropertyChanged(nameof(IsRepliesTab));
        OnPropertyChanged(nameof(IsCollectionsTab));
        OnPropertyChanged(nameof(IsFavoritesTab));
    }

    public async Task LoadAsync()
    {
        IsLoading = true;
        StatusText = "正在读取用户主页…";
        try
        {
            var profileTask = _content.Api.GetUserProfileAsync(Uid);
            var postsTask = _content.Api.GetUserPostsAsync(Uid, 0, 20);
            var repliesTask = _content.Api.GetUserRepliesAsync(Uid, 20);
            var collectionsTask = _content.Api.GetUserCollectionsAsync(Uid);
            var favoritesTask = _content.Api.GetFavoritePostsAsync(Uid, 20);
            // getUserFullInfo 不返回 is_following 字段，主页关注关系只能用「我的关注列表」比对 uid 得到。
            var followingTask = _content.Api.HasCookie
                ? _content.Api.GetFollowingAsync()
                : Task.FromResult<IReadOnlyList<(string Uid, string Nickname, string Avatar)>>(
                    Array.Empty<(string, string, string)>());
            var cardsTask = _content.Api.HasCookie
                ? _login.GetRecordCardsAsync(_content.Api.Cookie, Uid)
                : Task.FromResult(new List<MiHoYoLoginService.GameRecordCard>());

            await Task.WhenAll(profileTask, postsTask, repliesTask, collectionsTask, favoritesTask, followingTask, cardsTask);
            var profile = profileTask.Result;
            var followingUids = new HashSet<string>(
                followingTask.Result.Select(f => f.Uid), StringComparer.OrdinalIgnoreCase);
            if (profile is not null)
            {
                Nickname = profile.Nickname;
                Avatar = profile.Avatar;
                Introduce = profile.Signature;
                LevelText = profile.LevelText;
                Level = profile.Level;
                IpRegion = profile.IpRegion;
                Certification = profile.Certification;
                FansText = profile.Fans;
                FollowingText = profile.Following;
                LikeText = profile.Likes;
                PostText = profile.Posts;
                IsFollowing = profile.IsFollowing || followingUids.Contains(Uid);
                UserUidText = profile.UidText;
                IdentityBadgeText = profile.IdentityBadgeText;
                IdentityBadgeKind = profile.IdentityBadgeKind;
                IdentityBadgeBackground = profile.IdentityBadgeBackground;
                IdentityBadgeForeground = profile.IdentityBadgeForeground;
                CertificationKind = profile.CertificationKind;
                IdentityBadgeBackground = profile.IdentityBadgeBackground;
                IdentityBadgeForeground = profile.IdentityBadgeForeground;
                ShowIdentityBadge = profile.ShowIdentityBadge;

                Tags.Clear();
                foreach (var tag in profile.Tags) Tags.Add(tag);
                HasTags = Tags.Count > 0;
            }

            _allPosts.Clear();
            _allPosts.AddRange(postsTask.Result);
            ApplyPostFilter();

            Replies.Clear();
            foreach (var reply in repliesTask.Result) Replies.Add(reply);
            HasReplies = Replies.Count > 0;

            Collections.Clear();
            foreach (var collection in collectionsTask.Result) Collections.Add(collection);
            HasCollections = Collections.Count > 0;

            Favorites.Clear();
            foreach (var favorite in favoritesTask.Result) Favorites.Add(favorite);
            HasFavorites = Favorites.Count > 0;

            Games.Clear();
            // 只排对方已绑定（has_role=true）的游戏；没绑定的不排空卡。
            foreach (var card in cardsTask.Result.Where(c => c.HasRole))
            {
                var roleName = string.IsNullOrWhiteSpace(card.Nickname) ? "未公开" : card.Nickname;
                Games.Add(new GameAccount
                {
                    GameId = card.GameId,
                    GameName = card.GameName,
                    RoleName = roleName,
                    Uid = string.IsNullOrWhiteSpace(card.RoleUid) ? "未公开" : card.RoleUid,
                    Server = string.IsNullOrWhiteSpace(card.RegionName) ? "未公开" : card.RegionName,
                    LevelLabel = "等级",
                    Level = card.Level > 0 ? card.Level.ToString() : "未公开",
                    ExtraLabel = "角色",
                    Extra = roleName,
                    AccentHex = "#4EA4DD",
                    Badge = card.IsPublic ? "公开" : "私密",
                    IsPublic = card.IsPublic,
                    Logo = LoadGameLogo(card.GameId, card.GameName),
                    SourceCard = card,
                });
                Games[^1].SetStats(card.Stats.Take(4)
                    .Select(s => new GameStatItem { Label = s.Label, Value = s.Value })
                    .ToList());
            }
            HasGames = Games.Count > 0;
            StatusText = _allPosts.Count == 0 && Replies.Count == 0 && Collections.Count == 0 && Favorites.Count == 0
                ? "TA 还没有公开内容"
                : string.Empty;
        }
        catch
        {
            StatusText = "用户主页加载失败";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void ApplyPostFilter()
    {
        var keyword = SearchText.Trim();
        var list = string.IsNullOrWhiteSpace(keyword)
            ? _allPosts
            : _allPosts.Where(post =>
                post.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || post.Summary.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToList();
        Posts.Clear();
        foreach (var post in list) Posts.Add(post);
        HasPosts = Posts.Count > 0;
    }

    [RelayCommand]
    private void SelectTab(ChoiceOption? tab)
    {
        if (tab is null) return;
        foreach (var item in Tabs) item.IsSelected = item.Key == tab.Key;
        SelectedTab = tab.Key;
    }

    /// <summary>点击「TA 的游戏角色」卡片：交给 Shell 打开针对该用户的游戏账号详情页。</summary>
    [RelayCommand]
    private void OpenGame(GameAccount? game)
    {
        if (game is null) return;
        OpenGameRequested?.Invoke(game);
    }

    [RelayCommand]
    private void SearchPosts()
    {
        ApplyPostFilter();
        SelectedTab = "posts";
        foreach (var item in Tabs) item.IsSelected = item.Key == "posts";
        StatusText = HasPosts ? string.Empty : "没有找到匹配的发布内容";
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();

    [RelayCommand]
    private void OpenPost(FeedItem? post)
    {
        if (post is not null) _openPost(post);
    }

    /// <summary>整行可点的「TA 的合集」卡片：有外部打开命令时才跳转，没有就什么也不做。</summary>
    [RelayCommand]
    private void OpenCollectionItem(UserCollectionItem? collection)
    {
        if (collection is null) return;
        _openCollection?.Invoke(collection);
    }

    [RelayCommand]
    private void OpenReply(UserReplyItem? reply)
    {
        if (reply is null || string.IsNullOrWhiteSpace(reply.PostId)) return;
        _openPost(new FeedItem { Id = reply.PostId, PostId = reply.PostId, Title = reply.PostTitle });
    }

    [RelayCommand]
    private async Task ToggleFollowAsync()
    {
        if (!_content.Api.HasCookie)
        {
            StatusText = "请先在「我的」扫码登录米游社";
            return;
        }

        var target = !IsFollowing;
        if (await _content.Api.SetFollowAsync(Uid, target))
        {
            IsFollowing = target;
            StatusText = target ? "已关注，数据与官方同步" : "已取消关注";
        }
        else
        {
            StatusText = "关注失败，请稍后重试";
        }
    }

    /// <summary>游戏图标：按游戏名优先匹配，避免渠道服 GameId 与官方编号不一致。</summary>
    private static ImageSource? LoadGameLogo(int gameId, string gameName)
    {
        var name = gameName ?? string.Empty;
        var file = name.Contains("原神") ? "genshin"
            : name.Contains("星穹") || name.Contains("星铁") ? "starrail"
            : name.Contains("绝区零") ? "zzz"
            : name.Contains("崩坏3") || name.Contains("崩坏三") ? "honkai3"
            : name.Contains("崩坏学园") ? "ggz"
            : name.Contains("未定") ? "tot"
            : name.Contains("星布谷地") ? "ic_section_starbud"
            : gameId switch
            {
                2 => "genshin",
                6 => "starrail",
                8 => "zzz",
                1 => "honkai3",
                5 => "ggz",
                4 => "tot",
                10 => "ic_section_starbud",
                _ => "icon",
            };
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri($"pack://application:,,,/Assets/{(file == "icon" ? "icon" : "Games/" + file)}.png", UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }
}
