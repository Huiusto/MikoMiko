using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MikoMiko.Models;
using MikoMiko.Services;
using System.Collections.ObjectModel;

namespace MikoMiko.ViewModels;

/// <summary>关注页：左侧关注用户导航 + 右侧该用户（或全部）的动态流。</summary>
public sealed partial class MomentViewModel : ObservableObject
{
    private readonly ContentService _content;
    private readonly Action<MomentItem> _openMoment;
    private readonly Action<string> _openUser;
    private List<MomentItem> _all = new();

    public MomentViewModel(ContentService content, Action<MomentItem> openMoment, Action<string> openUser)
    {
        _content = content;
        _openMoment = openMoment;
        _openUser = openUser;
    }

    public ObservableCollection<MomentItem> Moments { get; } = new();
    public ObservableCollection<FollowUserItem> FollowingUsers { get; } = new();

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isDemo;
    [ObservableProperty] private bool _onlyFollowing;
    [ObservableProperty] private string _filter = string.Empty;
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private bool _needsLogin;
    [ObservableProperty] private string _selectedAuthorUid = string.Empty;
    [ObservableProperty] private string _selectedAuthorName = "全部动态";
    [ObservableProperty] private bool _isAllSelected = true;

    public bool ShowAll => !OnlyFollowing;

    partial void OnOnlyFollowingChanged(bool value) => OnPropertyChanged(nameof(ShowAll));

    partial void OnIsAllSelectedChanged(bool value) => OnPropertyChanged(nameof(AllBadgeText));
    public string AllBadgeText => IsAllSelected ? "全部" : "全部动态";

    public async Task LoadAsync()
    {
        IsLoading = true;
        NeedsLogin = !_content.Api.HasCookie;
        _loadedMore.Clear();
        if (NeedsLogin)
        {
            _all.Clear();
            Moments.Clear();
            FollowingUsers.Clear();
            IsEmpty = false;
            IsLoading = false;
            return;
        }

        try
        {
            var usersTask = _content.GetFollowingUsersAsync();
            var momentsTask = _content.GetMomentsAsync();
            await Task.WhenAll(usersTask, momentsTask);
            var users = usersTask.Result;
            _all = momentsTask.Result.ToList();
            IsDemo = _content.IsDemo;
            OnlyFollowing = true;

            FollowingUsers.Clear();
            // 左侧关注的用户按「最近一次发布时间」倒序：谁刚发了新内容就排到最上面。
            foreach (var user in users
                         .Select(u => new
                         {
                             User = u,
                             Latest = _all.Where(m => m.AuthorUid == u.Uid)
                                 .Select(m => m.CreatedAt)
                                 .DefaultIfEmpty(0)
                                 .Max(),
                             Count = _all.Count(m => m.AuthorUid == u.Uid),
                         })
                         .OrderByDescending(x => x.Latest)
                         .ThenBy(x => x.User.Nickname, StringComparer.CurrentCulture))
            {
                FollowingUsers.Add(new FollowUserItem
                {
                    Uid = user.User.Uid,
                    Name = user.User.Nickname,
                    Avatar = string.IsNullOrWhiteSpace(user.User.Avatar)
                        ? "pack://application:,,,/Assets/avatar-placeholder.png"
                        : user.User.Avatar,
                    PostCount = user.Count,
                    HasUpdate = user.Count > 0,
                });
            }

            SelectAllInternal();
            Apply();
        }
        catch
        {
            IsEmpty = true;
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private Task Refresh() => LoadAsync();

    /// <summary>0.1.83：向下滑时加载更多——单人视图只补该用户更早的动态，全部视图轮流补几位关注用户。</summary>
    public async Task LoadMoreAsync()
    {
        if (IsLoadingMore || _all.Count == 0) return;
        IsLoadingMore = true;
        try
        {
            List<string> targets;
            if (!string.IsNullOrEmpty(SelectedAuthorUid))
            {
                targets = new List<string> { SelectedAuthorUid };
            }
            else
            {
                targets = FollowingUsers.Select(u => u.Uid)
                    .Where(u => !_loadedMore.Contains(u))
                    .Take(6)
                    .ToList();
            }

            var added = 0;
            foreach (var uid in targets)
            {
                var items = await _content.GetMoreUserMomentsAsync(uid);
                _loadedMore.Add(uid);
                foreach (var item in items)
                {
                    if (_all.Any(m => m.PostId == item.PostId)) continue;
                    _all.Add(item);
                    added++;
                }
            }
            if (added > 0) Apply();
        }
        catch
        {
            // 忽略：下一页失败时保持当前列表
        }
        finally
        {
            IsLoadingMore = false;
        }
    }

    private readonly HashSet<string> _loadedMore = new();

    [ObservableProperty] private bool _isLoadingMore;

    [RelayCommand]
    private void Open(MomentItem? item)
    {
        if (item is not null) _openMoment(item);
    }

    /// <summary>点击左侧「全部动态」。</summary>
    [RelayCommand]
    private void SelectAll()
    {
        SelectAllInternal();
        Apply();
    }

    /// <summary>点击左侧某位关注用户。</summary>
    [RelayCommand]
    private void SelectAuthor(FollowUserItem? user)
    {
        foreach (var item in FollowingUsers) item.IsSelected = item == user;
        SelectedAuthorUid = user?.Uid ?? string.Empty;
        SelectedAuthorName = user?.Name ?? "全部动态";
        IsAllSelected = false;
        Apply();
    }

    private void SelectAllInternal()
    {
        foreach (var item in FollowingUsers) item.IsSelected = false;
        SelectedAuthorUid = string.Empty;
        SelectedAuthorName = "全部动态";
        IsAllSelected = true;
    }

    [RelayCommand]
    private void OpenMomentAuthor(MomentItem? moment)
    {
        if (moment is null || string.IsNullOrWhiteSpace(moment.AuthorUid)) return;
        _openUser(moment.AuthorUid);
    }

    [RelayCommand]
    private void SelectMomentAuthor(MomentItem? moment)
    {
        if (moment is null || string.IsNullOrWhiteSpace(moment.AuthorUid)) return;
        var user = FollowingUsers.FirstOrDefault(u => u.Uid == moment.AuthorUid);
        if (user is not null)
        {
            SelectAuthor(user);
            return;
        }

        foreach (var item in FollowingUsers) item.IsSelected = false;
        SelectedAuthorUid = moment.AuthorUid;
        SelectedAuthorName = moment.Author;
        IsAllSelected = false;
        Apply();
    }

    [RelayCommand]
    private async Task ToggleLikeAsync(MomentItem? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.PostId)) return;
        if (!_content.Api.HasCookie)
        {
            StatusText = "请先在「我的」扫码登录米游社";
            return;
        }
        var target = !item.IsLiked;
        if (!await _content.Api.LikePostAsync(item.PostId, cancel: item.IsLiked))
        {
            StatusText = "点赞同步失败，请稍后重试";
            return;
        }
        item.IsLiked = target;
        item.LikeText = BumpCount(item.LikeText, target);
        StatusText = target ? "已点赞，同步到米游社" : "已取消点赞";
    }

    /// <summary>页面底部的一次性提示（点赞结果等）。</summary>
    [ObservableProperty] private string _statusText = string.Empty;

    public bool HasStatus => !string.IsNullOrEmpty(StatusText);

    partial void OnStatusTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasStatus));
        _statusTimer?.Stop();
        if (string.IsNullOrEmpty(value)) return;
        _statusTimer ??= new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2.4),
        };
        _statusTimer.Tick -= ClearStatus;
        _statusTimer.Tick += ClearStatus;
        _statusTimer.Start();
    }

    private System.Windows.Threading.DispatcherTimer? _statusTimer;

    private void ClearStatus(object? sender, EventArgs e)
    {
        _statusTimer?.Stop();
        StatusText = string.Empty;
    }

    [RelayCommand]
    private async Task ToggleFavoriteAsync(MomentItem? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.PostId)) return;
        if (!await _content.Api.FavoritePostAsync(item.PostId)) return;
        item.IsFavorited = !item.IsFavorited;
    }

    private static string BumpCount(string text, bool up)
    {
        var number = double.TryParse((text ?? string.Empty).Trim(), out var n) ? n : 0;
        number = Math.Max(0, number + (up ? 1 : -1));
        return number <= 0 ? string.Empty : ((long)number).ToString();
    }

    [RelayCommand]
    private void ToggleOnlyFollowing()
    {
        OnlyFollowing = !OnlyFollowing;
        Apply();
    }

    public void ApplySearch(string text)
    {
        Filter = text ?? string.Empty;
        Apply();
    }

    private void Apply()
    {
        var keyword = Filter.Trim();
        Moments.Clear();
        var list = _all.Where(m => !OnlyFollowing || m.IsFollowing);
        if (!string.IsNullOrEmpty(SelectedAuthorUid))
            list = list.Where(m => m.AuthorUid == SelectedAuthorUid);
        if (!string.IsNullOrEmpty(keyword))
        {
            list = list.Where(m => m.Text.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                                   || m.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                                   || m.Author.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var item in list.OrderByDescending(m => m.CreatedAt)) Moments.Add(item);
        IsEmpty = Moments.Count == 0;
    }
}
