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
    private bool _initialized;

    public WebHubView()
    {
        InitializeComponent();
        // 1.1.40：进入时是否自动展开「推荐网页」——开关状态从设置恢复（默认开）
        AutoRecommendedToggle.IsChecked = AutoRecommended;
        OfficialLinks.ItemsSource = new[]
        {
            new WebLink("米哈游", "https://www.mihoyo.com/", "米哈游官方网站"),
            new WebLink("人工桌面", "https://n0va.mihoyo.com/#/", "官方桌面"),
            new WebLink("米游铺", "https://www.mihoyogift.com/", "官方周边商城"),
            new WebLink("米哈游支付中心", "https://pay.mihoyo.com/#/", "充值中心"),
            new WebLink("米哈游招聘", "https://jobs.mihoyo.com/", "官方招聘"),
            new WebLink("米哈游通行证", "https://user.miyoushe.com/index.html#/login?back_route=%252Fhome%252Faccount-overview", "账号中心"),
        };
        ThirdPartyLinks.ItemsSource = new[]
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
        SoloLinks.ItemsSource = new[]
        {
            new WebLink("原神 B 服请愿", "https://change.org/GenshinImpact", "change.org · 米哈游原神 B 服玩家请愿"),
        };
        // 离开网页页时收起推荐列表，避免弹层残留在其它页面上。
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                LinksPopup.IsOpen = false;
                NovelPreview.IsOpen = false;
            }
        };
    }

    public sealed record WebLink(string Name, string Url, string Note);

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
                LinksPopup.IsOpen = false;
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

    private void Links_Click(object sender, RoutedEventArgs e)
    {
        LinksPopup.IsOpen = !LinksPopup.IsOpen;
        if (!LinksPopup.IsOpen) NovelPreview.IsOpen = false;
    }

    private void Site_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: WebLink link }) return;
        LinksPopup.IsOpen = false;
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
        LinksPopup.IsOpen = false;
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
