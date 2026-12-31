using Microsoft.Web.WebView2.Core;
using MikoMiko.Services;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Button = System.Windows.Controls.Button;

namespace MikoMiko.Views;

/// <summary>首页「网页」页签：内置浏览器，默认打开 HoYoArc（hoyoarc.miyoushe.com），并提供常用站点快捷入口。</summary>
public partial class WebHubView : UserControl
{
    private const string DefaultUrl = "https://hoyoarc.miyoushe.com/";
    private const string NovelUrl = "https://fanqienovel.com/page/7246026499164212256";
    // 1.2.20：「推荐网页」最多固定三个到「网页」页上方中间
    private const int MaxPinned = 3;
    private bool _initialized;
    private bool _panelOpen;
    private readonly System.Collections.ObjectModel.ObservableCollection<WebLink> _pinned = new();
    private readonly List<WebLink> _allSites = new();

    public WebHubView()
    {
        InitializeComponent();
        // 1.1.40：进入时是否自动展开「推荐网页」——开关状态从设置恢复（默认开）
        AutoRecommendedToggle.IsChecked = AutoRecommended;
        var official = new[]
        {
            new WebLink("米哈游", "https://www.mihoyo.com/", "米哈游官方网站"),
            new WebLink("人工桌面", "https://n0va.mihoyo.com/#/", "官方桌面"),
            new WebLink("米游铺", "https://www.mihoyogift.com/", "官方周边商城"),
            new WebLink("米哈游支付中心", "https://pay.mihoyo.com/#/", "充值中心"),
            new WebLink("米哈游招聘", "https://jobs.mihoyo.com/", "官方招聘"),
            new WebLink("米哈游通行证", "https://user.miyoushe.com/index.html#/login?back_route=%252Fhome%252Faccount-overview", "账号中心"),
        };
        var thirdParty = new[]
        {
            new WebLink("HOYO-MiX", "https://hoyomix.amarea.cn/", "第三方米哈游音乐平台"),
            new WebLink("原神 EELIE", "https://seelie.me/", "角色养成规划、体力安排"),
            new WebLink("星穹铁道 SEELIE", "https://hsr.seelie.me/", "角色养成规划、体力安排"),
            new WebLink("绝区零 SEELIE", "https://zzz.seelie.me/", "角色养成规划、体力安排"),
            new WebLink("椰羊 cocogoat", "https://cocogoat.work/", "圣遗物管理、成就扫描"),
            new WebLink("KeqingMains", "https://keqingmains.com/", "原神角色强度研究"),
            new WebLink("非小酋·原神", "https://feixiaoqiu.com/app/tools", "抽卡分析"),
            new WebLink("空荧酒馆地图", "https://v3.yuanshen.site/", "原神地图工具"),
            new WebLink("星穹智库", "https://sr.appfeng.com/", "跃迁记录、配队、遗器查询"),
            new WebLink("原神伤害计算", "https://genshincalc.yunlu18.net/", "角色伤害模拟计算"),
            new WebLink("原神中英日词典", "https://genshin-dictionary.com/zh-CN", "多语言名词查询"),
            new WebLink("米哈游游戏库", "https://indienova.com/gamedb/company/mihoyo/p/1", "米哈游所有游戏"),
        };
        var solo = new[]
        {
            new WebLink("原神 B 服请愿", "https://change.org/GenshinImpact", "change.org · 米哈游原神 B 服玩家请愿"),
        };
        OfficialLinks.ItemsSource = official;
        ThirdPartyLinks.ItemsSource = thirdParty;
        SoloLinks.ItemsSource = solo;

        foreach (var link in official) _allSites.Add(link);
        foreach (var link in thirdParty) _allSites.Add(link);
        foreach (var link in solo) _allSites.Add(link);

        PinnedBar.ItemsSource = _pinned;
        LoadPinned();

        // 离开网页页时收起推荐列表，避免弹层残留在其它页面上。
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                LinksPopup.IsOpen = false;
                _panelOpen = false;
                NovelPreview.IsOpen = false;
            }
        };

        // 面板是 StaysOpen=True，靠窗口级「点外面」来收起。
        Loaded += (_, _) =>
        {
            var win = Window.GetWindow(this);
            if (win != null) win.PreviewMouseDown += Shell_PreviewMouseDown;
        };
        Unloaded += (_, _) =>
        {
            var win = Window.GetWindow(this);
            if (win != null) win.PreviewMouseDown -= Shell_PreviewMouseDown;
        };
    }

    /// <summary>「推荐网页」里的一个网站；1.2.20 起带「是否已固定到网页页上方」状态。</summary>
    public sealed class WebLink : System.ComponentModel.INotifyPropertyChanged
    {
        private bool _pinned;

        public WebLink(string name, string url, string note)
        {
            Name = name;
            Url = url;
            Note = note;
        }

        public string Name { get; }
        public string Url { get; }
        public string Note { get; }

        public bool Pinned
        {
            get => _pinned;
            set
            {
                if (_pinned == value) return;
                _pinned = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Pinned)));
            }
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    }

    private async void Web_Loaded(object sender, RoutedEventArgs e)
    {
        if (_initialized) return;
        _initialized = true;
        try
        {
            var dataDir = Path.Combine(SettingsService.CacheDirectory, "webview2-webhub");
            Directory.CreateDirectory(dataDir);
            var environment = await CoreWebView2Environment.CreateAsync(null, dataDir);
            await Web.EnsureCoreWebView2Async(environment);

            var settings = Web.CoreWebView2.Settings;
            settings.AreDevToolsEnabled = false;
            settings.IsStatusBarEnabled = false;
            settings.IsZoomControlEnabled = false;

            InjectAccountCookies();

            Web.CoreWebView2.NavigationStarting += (_, __) =>
            {
                LoadingPanel.Visibility = Visibility.Visible;
                CloseLinksPanel();
            };
            Web.CoreWebView2.NavigationCompleted += (_, __) =>
            {
                LoadingPanel.Visibility = Visibility.Collapsed;
                UpdateNavigation();
            };
            Web.CoreWebView2.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                Navigate(args.Uri);
            };

            Navigate(DefaultUrl);
        }
        catch (Exception)
        {
            LoadingPanel.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>1.1.40：切回「网页」页签时若已不在默认页，重新加载默认页 hoyoarc.miyoushe.com。</summary>
    public void EnsureDefaultPage()
    {
        try
        {
            if (!_initialized) return;
            var source = Web.CoreWebView2?.Source;
            if (string.IsNullOrEmpty(source) ||
                !source.StartsWith("https://hoyoarc.miyoushe.com", System.StringComparison.OrdinalIgnoreCase))
            {
                Navigate(DefaultUrl);
            }
        }
        catch
        {
            // WebView2 尚未初始化或已释放时无需处理
        }
    }

    /// <summary>1.1.40：每次进入「网页」板块都自动展开一次「推荐网页」面板（进入后执行一次，之后点击别处即收起）。</summary>
    public void OpenRecommendedOnce()
    {
        if (!AutoRecommended) return;
        // 等这次点击手势（按下 / 松开）处理完再展开，否则面板会被同一次点击当成「点在外面」立刻收起。
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = System.TimeSpan.FromMilliseconds(350) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            try
            {
                NovelPreview.IsOpen = false;
                LinksPopup.IsOpen = true;
                _panelOpen = true;
            }
            catch
            {
                // 面板还没准备好时忽略
            }
        };
        timer.Start();
    }

    /// <summary>1.1.40：进入时是否自动展开「推荐网页」——跟随上方小开关，状态写入设置并长期记住。</summary>
    private bool AutoRecommended
    {
        get
        {
            try { return App.SettingsService.Current.WebAutoRecommended; }
            catch { return true; }
        }
    }

    private void AutoRecommended_Changed(object sender, RoutedEventArgs e)
    {
        try
        {
            App.SettingsService.Current.WebAutoRecommended = AutoRecommendedToggle.IsChecked == true;
        }
        catch
        {
            // 写设置失败不影响界面状态
        }
    }

    /// <summary>切换到别的页签或打开阅读器时暂停网页内的音视频，避免后台继续出声。</summary>
    public void PauseMedia()
    {
        try
        {
            _ = Web.CoreWebView2?.ExecuteScriptAsync(
                "document.querySelectorAll('video,audio').forEach(e=>{try{e.pause()}catch(_){}});");
        }
        catch
        {
            // WebView2 尚未初始化时无需处理
        }
    }

    private void Navigate(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            Web.CoreWebView2?.Navigate(url);
        }
        catch
        {
            // 地址非法时保持当前页面
        }
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Web.CoreWebView2?.CanGoBack == true) Web.CoreWebView2.GoBack();
        }
        catch
        {
            // 忽略
        }
    }

    private void Forward_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Web.CoreWebView2?.CanGoForward == true) Web.CoreWebView2.GoForward();
        }
        catch
        {
            // 忽略
        }
    }

    private void Reload_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Web.CoreWebView2?.Reload();
        }
        catch
        {
            // 忽略
        }
    }

    private void Home_Click(object sender, RoutedEventArgs e) => Navigate(DefaultUrl);

    // 1.2.20 复查：「推荐网页」面板改成 StaysOpen=True 由我们自己开关（不再让 Popup 抢先自动收起）：
    // 点按钮 → Click 翻转开关状态，一定「开→关 / 关→开」；
    // 点界面其它地方 → 窗口级 PreviewMouseDown 收起面板（按钮本身不算「外面」）。
    private void Links_Click(object sender, RoutedEventArgs e)
    {
        if (_panelOpen)
        {
            CloseLinksPanel();
            return;
        }
        NovelPreview.IsOpen = false;
        LinksPopup.IsOpen = true;
        _panelOpen = true;
    }

    private void CloseLinksPanel()
    {
        _panelOpen = false;
        LinksPopup.IsOpen = false;
        NovelPreview.IsOpen = false;
    }

    private void Shell_PreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_panelOpen) return;
        // 点在按钮上不算「外面」，交给 BtnLinks 的 Click 处理开关
        if (BtnLinks.IsMouseOver) return;
        CloseLinksPanel();
    }

    /// <summary>1.2.20：固定 / 取消固定某个推荐网站（最多三个，固定后显示在「网页」页上方中间）。</summary>
    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { DataContext: WebLink link }) return;

        if (link.Pinned)
        {
            link.Pinned = false;
            _pinned.Remove(link);
        }
        else
        {
            if (_pinned.Count >= MaxPinned)
            {
                DialogService.ShowInfo($"最多固定 {MaxPinned} 个网页，先取消一个再固定");
                return;
            }
            link.Pinned = true;
            _pinned.Add(link);
        }

        SavePinned();
    }

    /// <summary>1.2.20：点上方中间的固定网站直接在内置网页里打开。</summary>
    private void PinnedSite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: WebLink link }) return;
        CloseLinksPanel();
        NovelPreview.IsOpen = false;
        Navigate(link.Url);
    }

    /// <summary>1.2.20：从设置读回已固定的网站（按 URL 换行保存，最多三个）。</summary>
    private void LoadPinned()
    {
        string raw;
        try { raw = App.SettingsService.Current.WebPinnedSites ?? ""; }
        catch { raw = ""; }

        foreach (var url in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (_pinned.Count >= MaxPinned) break;
            var link = _allSites.FirstOrDefault(x => string.Equals(x.Url, url, StringComparison.OrdinalIgnoreCase));
            if (link is null || link.Pinned) continue;
            link.Pinned = true;
            _pinned.Add(link);
        }
        RefreshHint();
    }

    /// <summary>1.2.20：把当前固定的网站写回设置并刷新上方中间的固定栏。</summary>
    private void SavePinned()
    {
        try
        {
            App.SettingsService.Current.WebPinnedSites = string.Join('\n', _pinned.Select(x => x.Url));
        }
        catch
        {
            // 写设置失败不影响本次操作
        }
        RefreshHint();
    }

    /// <summary>固定栏有内容时让出左边那行说明文字，避免叠在一起。</summary>
    private void RefreshHint()
    {
        try
        {
            WebHintText.Visibility = _pinned.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch
        {
            // 控件未就绪时忽略
        }
    }

    private void Site_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: WebLink link }) return;
        CloseLinksPanel();
        NovelPreview.IsOpen = false;
        Navigate(link.Url);
    }

    private void Novel_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (LinksPopup.IsOpen) NovelPreview.IsOpen = true;
    }

    private void Novel_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        NovelPreview.IsOpen = false;
    }

    private void Novel_Click(object sender, RoutedEventArgs e)
    {
        NovelPreview.IsOpen = false;
        CloseLinksPanel();
        Navigate(NovelUrl);
    }

    private void UpdateNavigation()
    {
        try
        {
            if (Web.CoreWebView2 is null) return;
            BackButton.IsEnabled = Web.CoreWebView2.CanGoBack;
            ForwardButton.IsEnabled = Web.CoreWebView2.CanGoForward;
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>把已登录的米游社 Cookie 注入网页，默认页无需重复扫码。</summary>
    private void InjectAccountCookies()
    {
        try
        {
            var raw = App.SettingsService.Current.Cookie;
            if (string.IsNullOrWhiteSpace(raw) || Web.CoreWebView2 is null) return;

            foreach (var part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var split = part.IndexOf('=');
                if (split <= 0) continue;
                var name = part[..split].Trim();
                var value = part[(split + 1)..].Trim();
                if (name.Length == 0 || value.Length == 0) continue;
                foreach (var domain in new[] { ".miyoushe.com", "www.miyoushe.com", ".user.miyoushe.com" })
                {
                    var cookie = Web.CoreWebView2.CookieManager.CreateCookie(name, value, domain, "/");
                    cookie.IsHttpOnly = false;
                    cookie.IsSecure = true;
                    Web.CoreWebView2.CookieManager.AddOrUpdateCookie(cookie);
                }
            }
        }
        catch
        {
            // 注入失败不阻断浏览
        }
    }
}
