using CommunityToolkit.Mvvm.ComponentModel;

namespace MikoMiko.Models;

/// <summary>本地持久化设置（%LOCALAPPDATA%\MikoMiko\settings.json）。</summary>
public sealed partial class AppSettings : ObservableObject
{
    // 外观
    [ObservableProperty] private string _theme = "System";        // System / Light / Dark
    [ObservableProperty] private string _language = "zh-CN";
    [ObservableProperty] private string _font = "Microsoft YaHei UI";
    [ObservableProperty] private string _accentPreset = "MikoBlue";
    [ObservableProperty] private bool _roundedWindow = true;

    // 启动 / 关闭
    [ObservableProperty] private bool _autoStart;
    [ObservableProperty] private bool _startOnHome;
    [ObservableProperty] private bool _startOnVideo;
    [ObservableProperty] private bool _startOnAnime;
    [ObservableProperty] private bool _startOnLaunch = true;
    [ObservableProperty] private bool _launchDefaultApplied;
    [ObservableProperty] private bool _autoNextVideo = true;
    [ObservableProperty] private bool _autoPlayOnSwipe = true;
    [ObservableProperty] private bool _autoCheckUpdate = true;
    [ObservableProperty] private string _ignoredUpdateVersion = string.Empty;
    [ObservableProperty] private string _profileBackground = string.Empty;
    [ObservableProperty] private bool _rememberLastPage = true;
    [ObservableProperty] private string _lastPage = "Home";

    // 启动页显示开关：预约游戏卡片 / 米哈云游按钮 / 左下角官方相关内容
    [ObservableProperty] private bool _showReserve = true;
    [ObservableProperty] private bool _showMhyy = true;
    [ObservableProperty] private bool _showFeed = true;
    [ObservableProperty] private bool _showGameText = true;
    // 1.1.40：首页「网页」板块进入时是否自动展开一次「推荐网页」面板
    [ObservableProperty] private bool _webAutoRecommended = true;
    // 1.2.20：用户在「推荐网页」里固定的网站（最多三个，按 URL 换行保存），固定后显示在「网页」页上方中间
    [ObservableProperty] private string _webPinnedSites = "";
    [ObservableProperty] private string _closeAction = "Tray";    // Tray / Exit / Ask

    /// <summary>启动页 / 首页 / 视频页 / 首页追番·影视板块四选一：勾选其一时自动取消另外三个。</summary>
    partial void OnStartOnHomeChanged(bool value)
    {
        if (value)
        {
            StartOnVideo = false;
            StartOnLaunch = false;
            StartOnAnime = false;
        }
    }

    partial void OnStartOnVideoChanged(bool value)
    {
        if (value)
        {
            StartOnHome = false;
            StartOnLaunch = false;
            StartOnAnime = false;
        }
    }

    partial void OnStartOnLaunchChanged(bool value)
    {
        if (value)
        {
            StartOnHome = false;
            StartOnVideo = false;
            StartOnAnime = false;
        }
    }

    /// <summary>1.0.50：启动时默认进入首页的「追番/影视」板块。</summary>
    partial void OnStartOnAnimeChanged(bool value)
    {
        if (value)
        {
            StartOnHome = false;
            StartOnVideo = false;
            StartOnLaunch = false;
        }
    }

    // 窗口
    [ObservableProperty] private double _windowWidth = 1240;
    [ObservableProperty] private double _windowHeight = 800;
    [ObservableProperty] private double _windowLeft = -1;
    [ObservableProperty] private double _windowTop = -1;
    [ObservableProperty] private bool _isMaximized;
    [ObservableProperty] private string _windowSize = "Default";

    // 播放 / 下载
    [ObservableProperty] private string _quality = "720P";
    [ObservableProperty] private bool _autoPlay;
    [ObservableProperty] private bool _showDanmaku = true;
    [ObservableProperty] private bool _mute;
    [ObservableProperty] private int _volume = 60;
    [ObservableProperty] private string _downloadPath = string.Empty;
    [ObservableProperty] private int _downloadThreads = 3;

    // 「我的」页游戏角色展示：隐藏的游戏与展示顺序
    [ObservableProperty] private List<string> _hiddenGameIds = new();
    // 角色卡每行数量：默认四款，可切回三款
    [ObservableProperty] private int _gameColumns = 4;
    [ObservableProperty] private List<string> _gameOrder = new();
    [ObservableProperty] private bool _showGameRecords = true;
    // 1.1.60：角色管理里的 UID 查询记录（gameKey|uid）与上次选中的服务器区域
    [ObservableProperty] private List<string> _recentUidQueries = new();
    [ObservableProperty] private string _uidQueryServer = "天空岛";

    // 1.2.80：每日任务里用户手动取消勾选的项（按账号 / 按角色记），下次打开继续沿用
    // 键格式：bbs|{账号uid}、sign|{账号uid}、role|{账号uid}|{gameBiz}|{角色uid}
    [ObservableProperty] private List<string> _dailyTaskOffFlags = new();

    // 通用
    [ObservableProperty] private bool _checkUpdateOnStartup = true;
    [ObservableProperty] private bool _enableGlobalHotkey = true;
    [ObservableProperty] private string _hotkey = "Ctrl+Shift+M";

    // 账号 / 内容
    [ObservableProperty] private int _communityId = 2;
    [ObservableProperty] private string _cookie = string.Empty;
    [ObservableProperty] private string _nickname = "";
    [ObservableProperty] private string _avatar = string.Empty;
}

