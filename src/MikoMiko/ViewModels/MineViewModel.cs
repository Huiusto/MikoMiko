using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MikoMiko.Models;
using MikoMiko.Services;
using MikoMiko.Views;
using QRCoder;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MikoMiko.ViewModels;

/// <summary>我的：内嵌官方二维码登录，登录后展示米游社个人主页与角色管理。</summary>
public sealed partial class MineViewModel : ObservableObject
{
    private readonly ContentService _content;
    private readonly AppSettings _settings;
    private readonly MiHoYoLoginService _login = new();
    private readonly Action<FeedItem>? _openPost;
    private readonly Action<UserCollectionItem>? _openCollection;
    private DispatcherTimer? _pollTimer;
    private DispatcherTimer? _smsTimer;
    private int _smsCountdown;
    private string _ticket = string.Empty;

    public MineViewModel(ContentService content, AppSettings settings, Action<FeedItem>? openPost = null,
        Action<UserCollectionItem>? openCollection = null, Action<string>? openWeb = null)
    {
        _content = content;
        _settings = settings;
        _openPost = openPost;
        _openCollection = openCollection;
        RoleCenter = new GameRoleCenterViewModel(settings, openWeb);
        // 角色列表一直被风控拦住时（原神常见 1034），从角色中心直接叫出扫码登录换一次登录态。
        RoleCenter.RequestRelogin = async () =>
        {
            RoleCenter.IsOpen = false;
            RoleCenter.ResetToDefault();
            IsGameDetailOpen = false;
            await LoginAsync();
        };
        Profile = BuildGuestProfile();
        MineTabs = new ObservableCollection<ChoiceOption>
        {
            new("Posts", "我的发布") { IsSelected = true },
            new("Replies", "我的评论"),
            new("Collections", "我的合集"),
            new("Favorites", "我的收藏"),
        };
        LoadBackgroundSource();

        // 「我的发布」「我的收藏」两栏共用同一个搜索词：边输边过滤标题，清空即恢复完整列表。
        MyPostsView = CollectionViewSource.GetDefaultView(MyPosts);
        MyPostsView.Filter = MineSearchMatch;
        FavoritesView = CollectionViewSource.GetDefaultView(Favorites);
        FavoritesView.Filter = MineSearchMatch;
    }

    public ObservableCollection<ChoiceOption> MineTabs { get; }

    /// <summary>1.1.60：角色管理的三页原生界面（账号详情 / 全部角色 / 角色详情）。</summary>
    public GameRoleCenterViewModel RoleCenter { get; }

    public ObservableCollection<GameAccount> Games { get; } = new();
    public ObservableCollection<GameAccount> VisibleGames { get; } = new();
    public ObservableCollection<FeedItem> Favorites { get; } = new();
    public ObservableCollection<FeedItem> MyPosts { get; } = new();
    public ObservableCollection<UserReplyItem> MyReplies { get; } = new();
    public ObservableCollection<UserCollectionItem> MyCollections { get; } = new();
    public ObservableCollection<GameStatItem> GameStats { get; } = new();
    public ObservableCollection<FeedItem> GamePosts { get; } = new();

    public bool HasNoFavorites => ViewCount(FavoritesView) == 0;
    public bool HasNoMyPosts => ViewCount(MyPostsView) == 0;
    public bool HasNoReplies => MyReplies.Count == 0;
    public bool HasNoCollections => MyCollections.Count == 0;
    public bool IsGuest => !IsLoggedIn;

    /// <summary>「我的发布」「我的收藏」的搜索框（放在「我的XX」按钮栏右侧）。</summary>
    [ObservableProperty] private string _mineSearchText = string.Empty;

    public ICollectionView MyPostsView { get; }
    public ICollectionView FavoritesView { get; }

    public bool HasMineSearch => !string.IsNullOrWhiteSpace(MineSearchText);

    /// <summary>只在「我的发布」「我的收藏」两栏显示搜索框（评论与合集不按帖子标题搜）。</summary>
    public bool ShowMineSearch => MineTab is "Posts" or "Favorites";

    public string MyPostsEmptyText => HasMineSearch && MyPosts.Count > 0
        ? $"没有找到匹配「{MineSearchText.Trim()}」的发布"
        : "还没有发布过内容";

    public string FavoritesEmptyText => HasMineSearch && Favorites.Count > 0
        ? $"没有找到匹配「{MineSearchText.Trim()}」的收藏"
        : "还没有收藏的帖子";

    partial void OnMineSearchTextChanged(string value)
    {
        MyPostsView.Refresh();
        FavoritesView.Refresh();
        OnPropertyChanged(nameof(HasMineSearch));
        OnPropertyChanged(nameof(HasNoMyPosts));
        OnPropertyChanged(nameof(HasNoFavorites));
        OnPropertyChanged(nameof(MyPostsEmptyText));
        OnPropertyChanged(nameof(FavoritesEmptyText));
    }

    private bool MineSearchMatch(object item)
    {
        var keyword = MineSearchText?.Trim() ?? string.Empty;
        if (keyword.Length == 0) return true;
        if (item is not FeedItem post) return true;
        return Contains(post.Title, keyword)
               || Contains(post.PostId, keyword)
               || Contains(post.Author, keyword);
    }

    private static bool Contains(string? text, string keyword)
        => !string.IsNullOrEmpty(text) && text.Contains(keyword, StringComparison.OrdinalIgnoreCase);

    private static int ViewCount(ICollectionView? view)
    {
        if (view is null) return 0;
        var count = 0;
        foreach (var _ in view) count++;
        return count;
    }

    /// <summary>角色卡每行数量：默认四款，也允许切回三款。</summary>
    public int GameColumns => _settings.GameColumns == 3 ? 3 : 4;

    public bool FourGamesPerRow
    {
        get => GameColumns == 4;
        set
        {
            var columns = value ? 4 : 3;
            if (_settings.GameColumns == columns) return;
            _settings.GameColumns = columns;
            OnPropertyChanged(nameof(GameColumns));
            OnPropertyChanged(nameof(FourGamesPerRow));
        }
    }

    [ObservableProperty] private UserProfile _profile;
    [ObservableProperty] private bool _isLoggedIn;
    [ObservableProperty] private bool _isGameSettingsOpen;
    [ObservableProperty] private bool _hasVisibleGames = true;
    [ObservableProperty] private bool _isBusy;
    /// <summary>我的页首次加载骨架屏：从打开到游戏列表 / 内容第一批数据就位期间为 true。</summary>
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _mineTab = "Posts";

    public bool ShowPostsTab => MineTab == "Posts";
    public bool ShowRepliesTab => MineTab == "Replies";
    public bool ShowCollectionsTab => MineTab == "Collections";
    public bool ShowFavoritesTab => MineTab == "Favorites";

    partial void OnMineTabChanged(string value)
    {
        OnPropertyChanged(nameof(ShowPostsTab));
        OnPropertyChanged(nameof(ShowRepliesTab));
        OnPropertyChanged(nameof(ShowCollectionsTab));
        OnPropertyChanged(nameof(ShowFavoritesTab));
        OnPropertyChanged(nameof(ShowMineSearch));
    }
    [ObservableProperty] private string _cookieInput = string.Empty;
    [ObservableProperty] private string _bindStatus = string.Empty;
    [ObservableProperty] private bool _isEditing;
    [ObservableProperty] private string _nicknameDraft = string.Empty;
    [ObservableProperty] private bool _isQrOpen;

    /// <summary>已登录状态下点「重新授权登录」时，用整页浮层再走一次扫码（未登录时用页面里自带的扫码区）。</summary>
    public bool ShowReloginOverlay => IsQrOpen && IsLoggedIn;

    partial void OnIsQrOpenChanged(bool value) => OnPropertyChanged(nameof(ShowReloginOverlay));
    [ObservableProperty] private ImageSource? _qrImage;
    [ObservableProperty] private string _loginStatus = string.Empty;
        [ObservableProperty] private bool _isPhoneLoginOpen;
        [ObservableProperty] private string _phoneInput = string.Empty;
        [ObservableProperty] private string _smsCodeInput = string.Empty;
        [ObservableProperty] private string _phoneStatus = string.Empty;
        /// <summary>登录 / 绑定状态文案是否为异常态（失败 / 错误 / 超时 / 失效 / 不可用 / 未绑定 / 请先 / 无效 / 异常），供 XAML 切 Danger 与 TextSecondary 配色。</summary>
        [ObservableProperty] private bool _isStatusError;
        [ObservableProperty] private string _smsButtonText = "获取验证码";
        [ObservableProperty] private bool _isSmsBusy;
        [ObservableProperty] private bool _isPhoneLoginBusy;
    [ObservableProperty] private ImageSource? _backgroundImage;
    [ObservableProperty] private GameAccount? _selectedGame;
    [ObservableProperty] private bool _isGameDetailOpen;
    [ObservableProperty] private bool _isGamePostsLoading;
    [ObservableProperty] private string _gameStatus = string.Empty;
    [ObservableProperty] private string _gameSummary = string.Empty;
    [ObservableProperty] private string _gameLevelText = string.Empty;
    [ObservableProperty] private string _gameUidText = string.Empty;
    [ObservableProperty] private string _gameRoleName = string.Empty;
    [ObservableProperty] private bool _gameDataPublic = true;

    // 背景裁剪：选图后先预览，用户调水平/垂直位置与缩放，确认后才写入设置
    private BitmapSource? _cropSource;
    private string _cropFilePath = string.Empty;
    [ObservableProperty] private bool _isCropOpen;
    [ObservableProperty] private ImageSource? _cropPreview;
    [ObservableProperty] private double _cropOffsetX = 0.5;
    [ObservableProperty] private double _cropOffsetY = 0.5;
    [ObservableProperty] private double _cropZoom = 1.0;

    /// <summary>自定义个人页背景；为空时显示默认蓝色渐变。</summary>
    public bool HasCustomBackground => BackgroundImage is not null;

    partial void OnIsLoggedInChanged(bool value)
    {
        OnPropertyChanged(nameof(IsGuest));
        OnPropertyChanged(nameof(ShowReloginOverlay));
    }

    partial void OnBindStatusChanged(string value) => UpdateStatusError();
    partial void OnLoginStatusChanged(string value) => UpdateStatusError();
    partial void OnPhoneStatusChanged(string value) => UpdateStatusError();

    private void UpdateStatusError() =>
        IsStatusError = IsErrorText(PhoneStatus) || IsErrorText(BindStatus) || IsErrorText(LoginStatus);

    private static bool IsErrorText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return text.Contains("失败") || text.Contains("错误") || text.Contains("超时") || text.Contains("失效")
            || text.Contains("不可用") || text.Contains("未绑定") || text.Contains("请先") || text.Contains("无效")
            || text.Contains("异常");
    }

    private void LoadBackgroundSource()
    {
        var path = _settings.ProfileBackground;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            BackgroundImage = null;
            OnPropertyChanged(nameof(HasCustomBackground));
            return;
        }

        try
        {
            // OnLoad + Freeze：立即释放文件句柄，第二次更换背景才不会被 WPF 锁住。
            var image = new BitmapImage();
            using var stream = File.OpenRead(path);
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            BackgroundImage = image;
        }
        catch
        {
            BackgroundImage = null;
        }

        OnPropertyChanged(nameof(HasCustomBackground));
    }

    /// <summary>选图后进入裁剪预览：用户自己选择图片要显示的区域。</summary>
    [RelayCommand]
    private void ChangeBackground()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择个人主页背景",
            Filter = "图片文件|*.jpg;*.jpeg;*.png;*.bmp;*.webp|所有文件|*.*",
        };
        if (dialog.ShowDialog() != true) return;

        try
        {
            var image = new BitmapImage();
            using var stream = File.OpenRead(dialog.FileName);
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            _cropSource = image;
            _cropFilePath = dialog.FileName;
            CropOffsetX = 0.5;
            CropOffsetY = 0.5;
            CropZoom = 1.0;
            IsCropOpen = true;
            UpdateCropPreview();
        }
        catch (Exception ex)
        {
            BindStatus = $"背景读取失败：{ex.Message}";
        }
    }

    partial void OnCropOffsetXChanged(double value) => UpdateCropPreview();
    partial void OnCropOffsetYChanged(double value) => UpdateCropPreview();
    partial void OnCropZoomChanged(double value) => UpdateCropPreview();

    private void UpdateCropPreview()
    {
        if (_cropSource is null) return;
        try
        {
            CropPreview = BuildCrop(_cropSource, CropOffsetX, CropOffsetY, CropZoom, 1200);
        }
        catch
        {
            // 预览失败不阻断确认
        }
    }

    /// <summary>按主页背景比例（约 2.2:1）裁出可见区域。</summary>
    private static CroppedBitmap BuildCrop(BitmapSource source, double offsetX, double offsetY, double zoom, int targetWidth)
    {
        const double aspect = 2.2;
        var maxWidth = Math.Min(source.PixelWidth, source.PixelHeight * aspect);
        var width = Math.Max(2, maxWidth * Math.Clamp(zoom, 0.35, 1.0));
        var height = width / aspect;
        var maxX = Math.Max(0, source.PixelWidth - width);
        var maxY = Math.Max(0, source.PixelHeight - height);
        var x = (int)Math.Round(Math.Clamp(offsetX, 0, 1) * maxX);
        var y = (int)Math.Round(Math.Clamp(offsetY, 0, 1) * maxY);
        return new CroppedBitmap(source, new Int32Rect(x, y, Math.Max(2, (int)width), Math.Max(2, (int)height)));
    }

    [RelayCommand]
    private void ConfirmBackgroundCrop()
    {
        if (_cropSource is null) return;
        try
        {
            var crop = BuildCrop(_cropSource, CropOffsetX, CropOffsetY, CropZoom, 1);
            var destination = Path.Combine(SettingsService.DataDirectory,
                $"profile-background-{DateTime.Now:yyyyMMddHHmmssfff}.png");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(crop));
            using (var output = File.Create(destination)) encoder.Save(output);

            var old = _settings.ProfileBackground;
            _settings.ProfileBackground = destination;
            LoadBackgroundSource();
            IsCropOpen = false;
            CropPreview = null;
            _cropSource = null;

            try
            {
                if (!string.IsNullOrWhiteSpace(old) && File.Exists(old) && old != destination) File.Delete(old);
            }
            catch
            {
                // 旧图被占用时忽略
            }
            BindStatus = "背景已按所选区域更新";
        }
        catch (Exception ex)
        {
            BindStatus = $"背景保存失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private void CancelBackgroundCrop()
    {
        IsCropOpen = false;
        CropPreview = null;
        _cropSource = null;
    }

    /// <summary>恢复默认渐变背景。</summary>
    [RelayCommand]
    private void RestoreDefaultBackground()
    {
        var old = _settings.ProfileBackground;
        _settings.ProfileBackground = string.Empty;
        LoadBackgroundSource();
        try
        {
            if (!string.IsNullOrWhiteSpace(old) && File.Exists(old)) File.Delete(old);
        }
        catch
        {
            // 忽略
        }

        BindStatus = "已恢复默认背景";
        OnPropertyChanged(nameof(HasCustomBackground));
    }

    /// <summary>角色管理：打开该游戏的原生角色中心（账号详情 / 全部角色 / 角色详情）。</summary>
    [RelayCommand]
    private async Task OpenGameAsync(GameAccount? game)
    {
        if (game is null) return;
        if (!_settings.ShowGameRecords)
        {
            IsGameSettingsOpen = false;
            BindStatus = "游戏战绩详情已在角色管理中关闭";
            return;
        }

        await RoleCenter.OpenAsync(game, _settings.Cookie);
    }

    [RelayCommand]
    private void CloseGameDetail() => IsGameDetailOpen = false;

    /// <summary>
    /// 切到别的页面再回来时，「我的」恢复默认样子：退出游戏详情，角色详情也回到账号页。
    /// </summary>
    public void ResetToDefault()
    {
        if (IsGameDetailOpen) IsGameDetailOpen = false;
        RoleCenter.ResetToDefault();
        if (MineSearchText.Length > 0) MineSearchText = string.Empty;
    }

    [RelayCommand]
    private void OpenGamePost(FeedItem? post)
    {
        if (post is null) return;
        IsGameDetailOpen = false;
        _openPost?.Invoke(post);
    }

    public async Task LoadAsync()
    {
        LoadBackgroundSource();
        // 「每日任务」与「我的」共用同一套账号：以 HoyoAccountService 的当前账号为准。
        var active = HoyoAccountService.Active;
        if (active is not null && !string.IsNullOrWhiteSpace(active.Cookie)
            && active.Cookie != _settings.Cookie)
        {
            _settings.Cookie = active.Cookie;
            if (!string.IsNullOrWhiteSpace(active.Nickname)) _settings.Nickname = active.Nickname;
            if (!string.IsNullOrWhiteSpace(active.AvatarUrl)) _settings.Avatar = active.AvatarUrl!;
            _content.RebuildApi();
        }
        IsLoggedIn = !string.IsNullOrWhiteSpace(_settings.Cookie);
        if (!IsLoggedIn)
        {
            ResetGuest();
            IsLoading = false;
            return;
        }

        IsLoading = true;
        Profile = BuildProfile(_settings.Nickname, _settings.Avatar);
        try
        {
            await SyncUserAsync();
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>与「每日任务」共用米游社账号列表：切换后立即刷新我的页资料。</summary>
    public async Task SwitchAccountAsync(HoyoAccount account)
    {
        if (string.IsNullOrWhiteSpace(account.Cookie)) return;
        // 切号前把上一个账号的角色中心缓存清掉，避免把 A 的数据显示给 B（防串号）。
        var previousUid = RoleAccountService.AccountUid(_settings.Cookie);
        HoyoAccountService.SetActive(account.Uid);
        _settings.Cookie = account.Cookie;
        _settings.Nickname = account.Nickname;
        _settings.Avatar = account.AvatarUrl ?? _settings.Avatar;
        _content.RebuildApi();
        var nextUid = RoleAccountService.AccountUid(account.Cookie);
        if (previousUid.Length > 0 && !string.Equals(previousUid, nextUid, StringComparison.Ordinal))
            RoleCenterCache.ClearAccount(previousUid);
        await LoadAsync();
        // 新号登录态就绪后，后台静默预取这款号名下的所有游戏数据。
        RoleCenterPrefetch.Schedule(account.Cookie, "切换账号后", 2500);
    }

    /// <summary>删除指定账号；若删的是当前账号，自动切到剩下的第一个，全部删除后回到未登录态。</summary>
    public async Task RemoveAccountAsync(HoyoAccount account)
    {
        HoyoAccountService.Remove(account.Id);
        var next = HoyoAccountService.Active;
        if (next is not null)
        {
            await SwitchAccountAsync(next);
            return;
        }
        Unbind();
    }

    // ---------------------------------------------------------------- 内嵌扫码登录

    [RelayCommand]
    private async Task LoginAsync()
    {
        IsQrOpen = true;
        LoginStatus = "正在获取登录二维码…";
        QrImage = null;
        await CreateQrAsync();
    }

    private async Task CreateQrAsync()
    {
        try
        {
            var session = await _login.CreateQrAsync();
            if (session is null)
            {
                LoginStatus = "二维码获取失败，请检查网络后重试";
                return;
            }

            _ticket = session.Ticket;
            QrImage = RenderQr(session.Url);
            LoginStatus = "请用米游社 App 扫描二维码";
            StartPolling();
        }
        catch
        {
            LoginStatus = "二维码获取失败，请稍后重试";
        }
    }

    [RelayCommand]
    private async Task RefreshQrAsync()
    {
        StopPolling();
        LoginStatus = "正在刷新二维码…";
        await CreateQrAsync();
    }

    [RelayCommand]
    private void CancelLogin()
    {
        StopPolling();
        IsQrOpen = false;
        LoginStatus = string.Empty;
        QrImage = null;
    }

    private void StartPolling()
    {
        StopPolling();
        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _pollTimer.Tick += async (_, _) => await PollAsync();
        _pollTimer.Start();
    }

    private void StopPolling()
    {
        _pollTimer?.Stop();
        _pollTimer = null;
    }

    private async Task PollAsync()
    {
        if (string.IsNullOrEmpty(_ticket) || IsBusy) return;
        IsBusy = true;
        try
        {
            var result = await _login.QueryAsync(_ticket);
            LoginStatus = result.Message;
            if (result.Status is "Waiting" or "Scanned") return;

            StopPolling();
            if (result.Status != "Confirmed" || string.IsNullOrWhiteSpace(result.Cookie))
            {
                IsBusy = false;
                return;
            }

            var cookie = result.Cookie;
            // 网站扫码的 Cookie 已包含 ltoken_v2 / cookie_token_v2；只有旧数据才尝试补换。
            var refreshed = await _login.RefreshWebCookieAsync(cookie);
            if (!string.IsNullOrWhiteSpace(refreshed) && refreshed.Contains("cookie_token", StringComparison.OrdinalIgnoreCase))
                cookie = refreshed;
            LoginStatus = "正在校验登录态…";
            var check = await _login.ValidateCookieAsync(cookie);
            if (!check.Ok)
            {
                LoginStatus = $"登录校验失败：{check.Message}";
                IsBusy = false;
                return;
            }

            _settings.Cookie = cookie;
            _content.RebuildApi();
            BindStatus = "登录成功，已同步米游社账号";
            IsQrOpen = false;
            IsLoggedIn = true;
            await SyncUserAsync();
            RememberActiveAccount();
        }
        catch
        {
            LoginStatus = "网络异常，登录失败";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static ImageSource RenderQr(string content)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(content, QRCodeGenerator.ECCLevel.Q);
        var png = new PngByteQRCode(data).GetGraphic(10);
        var image = new BitmapImage();
        using var stream = new MemoryStream(png);
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    // ---------------------------------------------------------------- Cookie / 资料

    [RelayCommand]
    private async Task RefreshAsync() => await LoadAsync();

    [RelayCommand]
    private async Task BindAsync()
    {
        var cookie = CookieInput.Trim();
        if (string.IsNullOrWhiteSpace(cookie))
        {
            BindStatus = "请先粘贴包含 ltuid 与 cookie_token 的完整 Cookie";
            return;
        }

        IsBusy = true;
        BindStatus = "正在验证账号…";
        try
        {
            var check = await _login.ValidateCookieAsync(cookie);
            if (!check.Ok)
            {
                BindStatus = $"Cookie 无效：{check.Message}";
                return;
            }

            _settings.Cookie = cookie;
            _content.RebuildApi();
            IsLoggedIn = true;
            BindStatus = "账号登录成功";
            CookieInput = string.Empty;
            await SyncUserAsync();
            RememberActiveAccount();
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ---------------------------------------------------------------- 手机号验证码登录

    public bool CanSendSms => _smsCountdown <= 0 && !IsSmsBusy;

    partial void OnIsSmsBusyChanged(bool value) => SendPhoneSmsCommand.NotifyCanExecuteChanged();

    private static bool IsMobileNumber(string phone)
    {
        if (phone.Length != 11 || phone[0] != '1' || phone[1] < '3' || phone[1] > '9') return false;
        foreach (var ch in phone)
            if (ch < '0' || ch > '9') return false;
        return true;
    }

    [RelayCommand]
    private void TogglePhoneLogin()
    {
        IsPhoneLoginOpen = !IsPhoneLoginOpen;
        PhoneStatus = string.Empty;
    }

    [RelayCommand(CanExecute = nameof(CanSendSms))]
    private async Task SendPhoneSmsAsync()
    {
        var phone = PhoneInput.Trim();
        if (!IsMobileNumber(phone))
        {
            PhoneStatus = "请输入正确的 11 位手机号";
            return;
        }

        IsSmsBusy = true;
        PhoneStatus = "正在发送验证码…";
        try
        {
            // 遇米哈游风控（-3101 + x-rpc-aigis）时自动弹出软件内极验窗口，用户完成后带结果重试发送。
            var result = await HoyoAccountService.SendLoginCaptchaAsync(phone, SolveAigisAsync);
            PhoneStatus = result.Message;
            if (result.Ok) StartSmsCountdown(result.Countdown > 0 ? result.Countdown : 60);
        }
        catch (Exception ex)
        {
            PhoneStatus = $"发送失败：{ex.Message}";
        }
        finally
        {
            IsSmsBusy = false;
        }
    }

    /// <summary>风控极验：弹出软件内极验 WebView2 窗口，返回 x-rpc-aigis 请求头值（用户关闭窗口时 Header 为空）。</summary>
    private async Task<(string? Header, string? Message)> SolveAigisAsync(string aigisJson)
    {
        PhoneStatus = "触发米哈游安全验证，请在弹出的极验窗口中完成验证…";
        var owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
                    ?? Application.Current?.MainWindow;
        var (header, error) = await VerifyDialog.ShowAigisAsync(owner, aigisJson);
        PhoneStatus = !string.IsNullOrEmpty(header)
            ? "极验验证通过，正在重新发送验证码…"
            : error ?? "已取消极验验证，验证码没有发出。";
        return (header, error);
    }

    [RelayCommand]
    private async Task PhoneLoginAsync()
    {
        if (IsPhoneLoginBusy) return;
        var phone = PhoneInput.Trim();
        var code = SmsCodeInput.Trim();
        if (!IsMobileNumber(phone))
        {
            PhoneStatus = "请输入正确的 11 位手机号";
            return;
        }
        if (code.Length < 4)
        {
            PhoneStatus = "请输入短信验证码";
            return;
        }

        IsPhoneLoginBusy = true;
        PhoneStatus = "正在登录…";
        try
        {
            var (ok, message, cookie) = await HoyoAccountService.LoginByMobileCaptchaAsync(phone, code);
            if (!ok || string.IsNullOrWhiteSpace(cookie))
            {
                PhoneStatus = message;
                return;
            }

            PhoneStatus = "登录成功，正在校验登录态…";
            var check = await _login.ValidateCookieAsync(cookie);
            if (!check.Ok)
            {
                PhoneStatus = $"登录校验失败：{check.Message}";
                return;
            }

            var add = await HoyoAccountService.AddByLoginCookieAsync(cookie);
            if (!add.ok)
            {
                PhoneStatus = add.message;
                return;
            }

            HoyoAccountService.SetActive(add.uid);
            _settings.Cookie = cookie;
            if (!string.IsNullOrWhiteSpace(add.nickname)) _settings.Nickname = add.nickname;
            if (!string.IsNullOrWhiteSpace(add.avatar)) _settings.Avatar = add.avatar;
            _content.RebuildApi();
            StopPolling();
            StopSmsCountdown();
            IsQrOpen = false;
            IsPhoneLoginOpen = false;
            SmsCodeInput = string.Empty;
            PhoneInput = string.Empty; // 登录成功后清空手机号输入框，不保留完整号码
            PhoneStatus = string.Empty;
            IsLoggedIn = true;
            BindStatus = "登录成功，已同步米游社账号";
            await SyncUserAsync();
            RememberActiveAccount();
        }
        catch (Exception ex)
        {
            PhoneStatus = $"登录失败：{ex.Message}";
        }
        finally
        {
            IsPhoneLoginBusy = false;
        }
    }

    private void StartSmsCountdown(int seconds)
    {
        StopSmsCountdown();
        _smsCountdown = seconds;
        SmsButtonText = $"{_smsCountdown}s 后重发";
        _smsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _smsTimer.Tick += (_, _) =>
        {
            _smsCountdown--;
            if (_smsCountdown <= 0)
            {
                StopSmsCountdown();
                SmsButtonText = "获取验证码";
                return;
            }
            SmsButtonText = $"{_smsCountdown}s 后重发";
        };
        _smsTimer.Start();
        SendPhoneSmsCommand.NotifyCanExecuteChanged();
    }

    private void StopSmsCountdown()
    {
        _smsTimer?.Stop();
        _smsTimer = null;
        _smsCountdown = 0;
        SendPhoneSmsCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void Unbind()
    {
        StopPolling();
        StopSmsCountdown();
        SmsButtonText = "获取验证码";
        IsPhoneLoginOpen = false;
        PhoneStatus = string.Empty;
        SmsCodeInput = string.Empty;
        // 退出登录清掉这个账号的角色中心缓存，避免下次换号登录时显示上一个号的数据。
        var previousUid = RoleAccountService.AccountUid(_settings.Cookie);
        if (previousUid.Length > 0) RoleCenterCache.ClearAccount(previousUid);
        _settings.Cookie = string.Empty;
        _content.RebuildApi();
        ResetGuest();
        BindStatus = "已退出登录";
    }

    [RelayCommand]
    private void ToggleEdit()
    {
        if (!IsLoggedIn) return;

        if (!IsEditing)
        {
            NicknameDraft = Profile.Nickname;
            IsEditing = true;
            return;
        }

        if (!string.IsNullOrWhiteSpace(NicknameDraft))
        {
            _settings.Nickname = NicknameDraft.Trim();
            Profile.Nickname = _settings.Nickname;
            OnPropertyChanged(nameof(Profile));
        }

        IsEditing = false;
    }

    private async Task SyncUserAsync()
    {
        var uid = CookieValue("ltuid") is { Length: > 0 } value ? value : CookieValue("account_id");
        try
        {
            var stat = await _login.GetUserStatAsync(_settings.Cookie, uid);
            if (stat is not null)
            {
                ApplyStat(stat);
                await LoadGamesAsync();
                await LoadMineContentAsync(uid);
                return;
            }

            // 资料接口失败但登录态仍在：保留已缓存资料，不踢回未登录。
            IsLoggedIn = true;
            Profile = BuildProfile(string.IsNullOrWhiteSpace(_settings.Nickname) ? "米游社用户" : _settings.Nickname,
                _settings.Avatar);
            BindStatus = "已登录，账号资料同步失败，可点刷新重试";
            await LoadGamesAsync();
            await LoadMineContentAsync(uid);
        }
        catch
        {
            IsLoggedIn = true;
        }
    }

    private async Task LoadGamesAsync()
    {
        try
        {
            var roles = await _login.GetGameRolesAsync(_settings.Cookie);
            Games.Clear();
            foreach (var role in roles)
            {
                Games.Add(new GameAccount
                {
                    GameId = role.GameId,
                    GameBiz = role.GameBiz,
                    RoleName = role.Nickname,
                    GameName = role.GameName,
                    Uid = role.GameUid,
                    Server = string.IsNullOrWhiteSpace(role.Server) ? "米游社" : role.Server,
                    LevelLabel = "等级",
                    Level = role.Level.ToString(),
                    ExtraLabel = "角色",
                    Extra = role.Nickname,
                    AccentHex = role.AccentHex,
                    Badge = "已绑定",
                    Logo = LoadGameLogo(role.GameId, role.GameName),
                });
            }

            // 崩坏：因缘精灵：战绩卡片里没有这款游戏，账号也可能没绑定角色。
            // 为了让角色管理里能翻到它的官方百科，这里补一条「未绑定」入口，页面如实留白 + 提供百科区。
            if (!Games.Any(g => (g.GameName ?? string.Empty).Contains("因缘", StringComparison.Ordinal)))
            {
                Games.Add(new GameAccount
                {
                    GameId = 0,
                    GameName = "崩坏：因缘精灵",
                    RoleName = "未绑定角色",
                    Uid = string.Empty,
                    Server = "米游社",
                    LevelLabel = "等级",
                    Level = "—",
                    ExtraLabel = "角色",
                    Extra = "未绑定",
                    AccentHex = "#4EA4DD",
                    Badge = "未绑定",
                    Logo = LoadGameLogo(0, "崩坏：因缘精灵"),
                });
            }

            ApplyGamePreferences();
            await FillGameCardsAsync();        }
        catch
        {
            // 角色接口失败不影响主页资料
        }
    }

    /// <summary>应用「我的」页角色卡的显示开关与排序。</summary>
    private void ApplyGamePreferences()
    {
        foreach (var game in Games)
            game.IsVisible = !_settings.HiddenGameIds.Contains(game.Key);

        if (_settings.GameOrder.Count > 0)
        {
            var ordered = Games
                .OrderBy(game =>
                {
                    var index = _settings.GameOrder.IndexOf(game.Key);
                    return index < 0 ? int.MaxValue : index;
                })
                .ToList();
            for (var target = 0; target < ordered.Count; target++)
            {
                var current = Games.IndexOf(ordered[target]);
                if (current != target) Games.Move(current, target);
            }
        }

        RefreshVisibleGames();
    }

    private void RefreshVisibleGames()
    {
        VisibleGames.Clear();
        foreach (var game in Games.Where(game => game.IsVisible)) VisibleGames.Add(game);
        HasVisibleGames = VisibleGames.Count > 0;
        OnPropertyChanged(nameof(ShowGamesSkeleton));
    }

    /// <summary>角色管理的骨架只在「游戏列表还没拿到」时出现；资料/内容还在慢慢加载时不该一直盖着骨架。</summary>
    public bool ShowGamesSkeleton => IsLoading && VisibleGames.Count == 0;

    partial void OnIsLoadingChanged(bool value) => OnPropertyChanged(nameof(ShowGamesSkeleton));

    private void SyncGamePreferences()
    {
        _settings.GameOrder = Games.Select(game => game.Key).ToList();
        _settings.HiddenGameIds = Games.Where(game => !game.IsVisible).Select(game => game.Key).ToList();
    }

    [RelayCommand]
    private void ToggleGameSettings() => IsGameSettingsOpen = !IsGameSettingsOpen;

    [RelayCommand]
    private void SetGameColumns(string? columns) => FourGamesPerRow = columns != "3";

    [RelayCommand]
    private void ToggleGameVisible(GameAccount? game)
    {
        if (game is null) return;
        game.IsVisible = !game.IsVisible;
        RefreshVisibleGames();
        SyncGamePreferences();
    }

    [RelayCommand]
    private void MoveGameUp(GameAccount? game)
    {
        if (game is null) return;
        var index = Games.IndexOf(game);
        if (index <= 0) return;
        Games.Move(index, index - 1);
        RefreshVisibleGames();
        SyncGamePreferences();
    }

    [RelayCommand]
    private void MoveGameDown(GameAccount? game)
    {
        if (game is null) return;
        var index = Games.IndexOf(game);
        if (index < 0 || index >= Games.Count - 1) return;
        Games.Move(index, index + 1);
        RefreshVisibleGames();
        SyncGamePreferences();
    }

    /// <summary>右键拖动排序：把 dragged 移动到 target 当前所在位置。</summary>
    public void MoveGameForDrag(GameAccount dragged, GameAccount target)
    {
        var from = Games.IndexOf(dragged);
        var to = Games.IndexOf(target);
        if (from < 0 || to < 0 || from == to) return;
        Games.Move(from, to);
        RefreshVisibleGames();
    }

    /// <summary>拖动结束后落盘：顺序只由用户拖动决定，软件不自动改写。</summary>
    public void PersistGameOrder() => SyncGamePreferences();

    /// <summary>把所有游戏的公开战绩补到角色卡上（与游戏详情共用 getGameRecordCard）。</summary>
    private async Task FillGameCardsAsync()
    {
        if (Games.Count == 0) return;
        var accountUid = CookieValue("ltuid") is { Length: > 0 } ltuid ? ltuid : CookieValue("account_id");
        try
        {
            var cards = await _login.GetRecordCardsAsync(_settings.Cookie, accountUid);
            foreach (var game in Games)
            {
                var card = cards.FirstOrDefault(c => c.GameId == game.GameId && c.RoleUid == game.Uid)
                           ?? cards.FirstOrDefault(c => c.GameId == game.GameId);
                if (card is null) continue;
                game.SetStats(card.Stats.Take(4)
                    .Select(s => new GameStatItem { Label = s.Label, Value = s.Value })
                    .ToList());
            }
        }
        catch
        {
            // 个别游戏未公开战绩时保持空卡片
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
            : name.Contains("因缘") ? "ic_section_yinyuan"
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
        // 游戏图标统一放在 Assets/Games 下（含 ic_section_* 系列），只有通用占位图在 Assets 根目录。
        var uri = file == "icon"
            ? "pack://application:,,,/Assets/icon.png"
            : $"pack://application:,,,/Assets/Games/{file}.png";
        return LoadBitmap(uri) ?? LoadBitmap("pack://application:,,,/Assets/icon.png");
    }

    private static BitmapImage? LoadBitmap(string uri)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(uri, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>「我的」页四个内容入口：发布 / 评论 / 合集 / 收藏，全部读取官方接口。</summary>
    private async Task LoadMineContentAsync(string uid)
    {
        try
        {
            // gids=0 → 不加 gids 参数，取全部版块（0.1.85 修复：原先固定 gids=2 只出原神版块的帖子）
            var postsTask = _content.Api.GetUserPostsAsync(uid, 0, 30);
            var repliesTask = _content.Api.GetUserRepliesAsync(uid, 20);
            var collectionsTask = _content.Api.GetUserCollectionsAsync();
            var favoritesTask = _content.Api.GetFavoritePostsAsync(uid, 20);
            await Task.WhenAll(postsTask, repliesTask, collectionsTask, favoritesTask);

            MyPosts.Clear();
            foreach (var post in postsTask.Result) MyPosts.Add(post);
            MyReplies.Clear();
            foreach (var reply in repliesTask.Result) MyReplies.Add(reply);
            MyCollections.Clear();
            foreach (var collection in collectionsTask.Result) MyCollections.Add(collection);
            Favorites.Clear();
            foreach (var favorite in favoritesTask.Result) Favorites.Add(favorite);

            OnPropertyChanged(nameof(HasNoMyPosts));
            OnPropertyChanged(nameof(HasNoReplies));
            OnPropertyChanged(nameof(HasNoCollections));
            OnPropertyChanged(nameof(HasNoFavorites));
        }
        catch
        {
            BindStatus = "「我的」内容同步失败，可点刷新重试";
        }
    }

    [RelayCommand]
    private void SelectMineTab(ChoiceOption? tab)
    {
        if (tab is null) return;
        foreach (var item in MineTabs) item.IsSelected = item.Key == tab.Key;
        MineTab = tab.Key;
    }

    [RelayCommand]
    private void OpenMyPost(FeedItem? post)
    {
        if (post is not null) _openPost?.Invoke(post);
    }

    [RelayCommand]
    private void OpenCollectionItem(UserCollectionItem? item) => OpenCollection(item);

    [RelayCommand]
    private void OpenMyReply(UserReplyItem? reply)
    {
        if (reply is null || string.IsNullOrWhiteSpace(reply.PostId)) return;
        var post = MyPosts.FirstOrDefault(p => p.PostId == reply.PostId);
        if (post is not null)
        {
            _openPost?.Invoke(post);
            return;
        }

        // 评论所在帖子不在“我的发布”里时，构造最小 FeedItem 交给阅读器按 post_id 拉全文。
        _openPost?.Invoke(new FeedItem
        {
            PostId = reply.PostId,
            Title = string.IsNullOrWhiteSpace(reply.PostTitle) ? "我评论过的帖子" : reply.PostTitle,
            Author = Profile.Nickname,
            AuthorUid = Profile.Uid,
            AuthorAvatar = Profile.Avatar,
        });
    }

    private void ApplyStat(MiHoYoLoginService.UserStat stat)
    {
        _settings.Nickname = stat.Nickname;
        if (!string.IsNullOrWhiteSpace(stat.Avatar)) _settings.Avatar = stat.Avatar;

        Profile = new UserProfile
        {
            IsLoggedIn = true,
            Nickname = stat.Nickname,
            Level = stat.Level,
            Avatar = string.IsNullOrWhiteSpace(stat.Avatar) ? "pack://application:,,,/Assets/icon.png" : stat.Avatar,
            Uid = stat.Uid,
            Signature = string.IsNullOrWhiteSpace(stat.Signature) ? "这个人很懒，什么都没写" : stat.Signature,
            Following = Compact(stat.Following),
            Fans = Compact(stat.Fans),
            Likes = Compact(stat.Likes),
            Views = Compact(stat.Posts),
            IpRegion = stat.IpRegion,
            Posts = stat.Posts,
        };
        IsLoggedIn = true;
    }

    private void RememberActiveAccount()
    {
        var uid = CookieValue("ltuid") is { Length: > 0 } value ? value : CookieValue("account_id");
        if (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(_settings.Cookie)) return;
        HoyoAccountService.AddOrUpdate(_settings.Cookie, _settings.Nickname, uid, _settings.Avatar);

        // 登录成功后立刻安排一轮后台预取：把该账号所有已绑定游戏的账号数据落盘，
        // 之后点开「角色管理 → 某款游戏」直接出缓存（0 等待），再静默刷新。
        RoleCenterPrefetch.Schedule(_settings.Cookie, "登录后", 2500);
    }

    private string CookieValue(string name)
    {
        foreach (var part in _settings.Cookie.Split(';'))
        {
            var index = part.IndexOf('=');
            if (index <= 0) continue;
            if (part[..index].Trim() == name) return part[(index + 1)..].Trim();
        }

        return "";
    }

    private static string Compact(string value)
    {
        if (!int.TryParse(value, out var number)) return string.IsNullOrWhiteSpace(value) ? "0" : value;
        if (number >= 10000) return (number / 10000.0).ToString("0.#") + "万";
        return number.ToString();
    }

    private void ResetGuest()
    {
        IsLoggedIn = false;
        Profile = BuildGuestProfile();
        Games.Clear();
        Favorites.Clear();
        MyPosts.Clear();
        MyReplies.Clear();
        MyCollections.Clear();
        GameStats.Clear();
        OnPropertyChanged(nameof(HasNoFavorites));
        OnPropertyChanged(nameof(HasNoMyPosts));
        OnPropertyChanged(nameof(HasNoReplies));
        OnPropertyChanged(nameof(HasNoCollections));
    }

    /// <summary>打开合集：进入软件内合集阅读器，不再跳转网页。</summary>
    public void OpenCollection(UserCollectionItem? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.Id)) return;
        _openCollection?.Invoke(item);
    }

    private static UserProfile BuildGuestProfile() => new()
    {
        IsLoggedIn = false,
        Nickname = "未登录",
        Avatar = "pack://application:,,,/Assets/icon.png",
        Level = 0,
        Signature = "登录后同步你的米游社昵称、头像、等级与游戏角色",
        Following = "—",
        Fans = "—",
        Likes = "—",
        Views = "—",
        Uid = string.Empty,
    };

    private static UserProfile BuildProfile(string nickname, string avatar) => new()
    {
        IsLoggedIn = true,
        Nickname = nickname,
        Avatar = string.IsNullOrWhiteSpace(avatar) ? "pack://application:,,,/Assets/icon.png" : avatar,
        Level = 6,
        Signature = "米游社账号已登录",
        Following = "—",
        Fans = "—",
        Likes = "—",
        Views = "—",
    };
}
