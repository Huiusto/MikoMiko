using Microsoft.Web.WebView2.Core;
using MikoMiko.Localization;
using MikoMiko.Services;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace MikoMiko.Views;

/// <summary>
/// 1.0.60：每日任务「积分兑换」的右侧轻抽屉。
/// 抽屉宽度刚好放下 460px 的米游社移动端列，滑入 / 滑出带缓动；
/// 点抽屉外部（左侧内容区、导航、页头）自动关闭，点抽屉内部不关闭，另有 ✕ 按钮与 Esc。
/// </summary>
public partial class RedeemDrawer : UserControl
{
    // ---- 1.0.60：滚轮。WebView2 是独立子窗口，滚轮消息常常被它吞掉但页面自己又不滚，
    // 所以在抽屉显示期间挂一个低级鼠标钩子，指针落在抽屉内容区时由我们统一把滚轮增量转发给网页。
    private const int WhMouseLl = 14;
    private const int WmMouseWheel = 0x020A;

    [StructLayout(LayoutKind.Sequential)]
    private struct WinPoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsllHookStruct
    {
        public WinPoint Pt;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    private delegate IntPtr LowLevelMouseProc(int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc callback, IntPtr module, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    private readonly LowLevelMouseProc _mouseProc;
    private IntPtr _mouseHook;
    private bool _forwardingWheel;

    /// <summary>抽屉整体宽度：460px 内容列 + 左右内边距 12×2 + 边框 1×2。</summary>
    private const double DrawerWidth = 486;

    private readonly string _url;
    private bool _initialized;
    private bool _navigated;
    private bool _entranceDone;
    private bool _visible;
    private bool _hiding;
    private DispatcherTimer? _revealTimer;

    public RedeemDrawer(string url)
    {
        InitializeComponent();
        _url = url;
        _mouseProc = MouseHookProc;
        Slide.X = DrawerWidth + 24;
    }

    /// <summary>抽屉显示期间挂低级鼠标钩子：指针在抽屉内容区时把滚轮转给网页。</summary>
    private void InstallWheelHook()
    {
        if (_mouseHook != IntPtr.Zero) return;
        try
        {
            _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseProc, IntPtr.Zero, 0);
        }
        catch
        {
            _mouseHook = IntPtr.Zero;
        }
    }

    private void RemoveWheelHook()
    {
        if (_mouseHook == IntPtr.Zero) return;
        try { UnhookWindowsHookEx(_mouseHook); } catch { }
        _mouseHook = IntPtr.Zero;
    }

    private IntPtr MouseHookProc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && wParam.ToInt32() == WmMouseWheel && Web.Visibility == Visibility.Visible && !_forwardingWheel)
        {
            try
            {
                var info = Marshal.PtrToStructure<MsllHookStruct>(lParam);
                var delta = (short)((info.MouseData >> 16) & 0xFFFF);
                if (delta != 0 && IsCursorInsideWeb(info.Pt.X, info.Pt.Y))
                {
                    _forwardingWheel = true;
                    Dispatcher.BeginInvoke(new Action(() => ForwardWheel(delta)));
                    return (IntPtr)1;
                }
            }
            catch
            {
                // 钩子里任何异常都不能抛出去。
            }
        }

        return CallNextHookEx(_mouseHook, code, wParam, lParam);
    }

    /// <summary>屏幕坐标（物理像素）是否落在网页内容区。</summary>
    private bool IsCursorInsideWeb(int screenX, int screenY)
    {
        try
        {
            var topLeft = Web.PointToScreen(new Point(0, 0));
            var bottomRight = Web.PointToScreen(new Point(Web.ActualWidth, Web.ActualHeight));
            return screenX >= topLeft.X && screenX <= bottomRight.X && screenY >= topLeft.Y && screenY <= bottomRight.Y;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>把滚轮增量转给网页里真正能滚动的容器（优先可滚动范围最大的那个）。</summary>
    private async void ForwardWheel(int delta)
    {
        try
        {
            var dy = -delta;
            if (Web.CoreWebView2 is null || dy == 0) return;
            var dys = dy.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await Web.CoreWebView2.ExecuteScriptAsync(
                "(function(dy){" +
                "var best=null,gap=0;" +
                "document.querySelectorAll('div,section,main,article').forEach(function(el){" +
                "var g=el.scrollHeight-el.clientHeight;if(g>gap&&el.clientHeight>120){gap=g;best=el;}});" +
                "if(best){best.scrollTop+=dy;return 'best:'+Math.round(best.scrollTop);}" +
                "var se=document.scrollingElement||document.documentElement;" +
                "if(se&&se.scrollHeight>se.clientHeight+1){se.scrollTop+=dy;return 'doc:'+Math.round(se.scrollTop);}" +
                "window.scrollBy(0,dy);return 'none';})(" + dys + ")");
        }
        catch
        {
            // 忽略
        }
        finally
        {
            _forwardingWheel = false;
        }
    }

    /// <summary>用户要求关闭（点外部 / 点 ✕ / Esc），由外部决定真正收起。</summary>
    public Action? CloseRequested { get; set; }

    /// <summary>滑出动画结束后回调，外部据此把 IsRedeemDrawerOpen 置为 false。</summary>
    public Action? Hidden { get; set; }

    /// <summary>滑入：chrome 从右侧推入，网页在动画结束后（且导航完成）再显示，避免原生窗口不跟随变换。</summary>
    public void Show()
    {
        if (_hiding) return;
        _visible = true;
        Root.Visibility = Visibility.Visible;
        Loc.Instance.TranslateTree(this);

        // 再次打开时页面已加载过，直接显示网页内容（保留原滚动位置）。
        if (_navigated)
        {
            LoadingPanel.Visibility = Visibility.Collapsed;
            Web.Visibility = Visibility.Visible;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        Slide.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(DrawerWidth + 24, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
        Scrim.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
        Panel.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.35, 1, TimeSpan.FromMilliseconds(220)));

        _entranceDone = false;
        InstallWheelHook();
        var done = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
        done.Tick += (_, _) =>
        {
            done.Stop();
            _entranceDone = true;
            RevealWeb();
        };
        done.Start();
    }

    /// <summary>滑出：先收起原生网页窗口，再让 chrome 滑到右侧外。</summary>
    public void Hide()
    {
        if (!_visible || _hiding) return;
        _hiding = true;
        _visible = false;
        RemoveWheelHook();
        Web.Visibility = Visibility.Collapsed;
        LoadingPanel.Visibility = Visibility.Collapsed;

        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var slide = new DoubleAnimation(0, DrawerWidth + 24, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease };
        slide.Completed += (_, _) =>
        {
            Slide.BeginAnimation(TranslateTransform.XProperty, null);
            Slide.X = DrawerWidth + 24;
            Scrim.BeginAnimation(OpacityProperty, null);
            Scrim.Opacity = 1;
            Panel.BeginAnimation(OpacityProperty, null);
            Panel.Opacity = 1;
            Root.Visibility = Visibility.Collapsed;
            _hiding = false;
            Hidden?.Invoke();
        };
        Slide.BeginAnimation(TranslateTransform.XProperty, slide);
        Scrim.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(160)));
        Panel.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0.5, TimeSpan.FromMilliseconds(200)));
    }

    /// <summary>点抽屉外部：关闭。</summary>
    private void Scrim_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        CloseRequested?.Invoke();
    }

    /// <summary>点抽屉内部：吞掉事件，不能再冒到遮罩上。</summary>
    private void SlideHost_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    /// <summary>
    /// 1.0.60：滚轮。指针在网页上时优先交给 WebView2 原生处理；如果滚轮事件落到 WPF 这一层
    /// （指针停在抽屉标题栏、或原生窗口没拿到焦点），就按指针位置把滚动转发给网页里真正可滚动的容器，
    /// 保证抽屉内容始终能用鼠标滚轮上下滑动，滚到边界后不再吞事件。
    /// </summary>
    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        base.OnPreviewMouseWheel(e);
        if (Web.Visibility != Visibility.Visible) return;
        var dy = -e.Delta;
        var pos = e.GetPosition(Web);
        var inside = pos.X >= 0 && pos.Y >= 0 && pos.X <= Web.ActualWidth && pos.Y <= Web.ActualHeight;
        // 不在网页矩形内（页头、内边距）时，按内容区中心点转发。
        var x = inside ? pos.X : Web.ActualWidth / 2;
        var y = inside ? pos.Y : Web.ActualHeight / 2;
        try
        {
            var xs = x.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            var ys = y.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            var dys = dy.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Web.CoreWebView2?.ExecuteScriptAsync(
                "(function(x,y,dy){" +
                "var best=null,gap=0;" +
                "document.querySelectorAll('div,section,main,article').forEach(function(el){" +
                "var g=el.scrollHeight-el.clientHeight;if(g>gap&&el.clientHeight>120){gap=g;best=el;}});" +
                "if(best){best.scrollTop+=dy;return 'best:'+Math.round(best.scrollTop);}" +
                "var el=document.elementFromPoint(x,y)||document.body;" +
                "var node=el;" +
                "while(node&&node.nodeType===1){" +
                "var st=getComputedStyle(node);var oy=st.overflowY;" +
                "if((oy==='auto'||oy==='scroll'||oy==='overlay')&&node.scrollHeight>node.clientHeight+1){" +
                "node.scrollTop+=dy;return 'node:'+Math.round(node.scrollTop);}" +
                "node=node.parentElement;}" +
                "var se=document.scrollingElement||document.documentElement;" +
                "if(se&&se.scrollHeight>se.clientHeight+1){se.scrollTop+=dy;return 'doc:'+Math.round(se.scrollTop);}" +
                "window.scrollBy(0,dy);return 'none';})(" + xs + "," + ys + "," + dys + ")");
        }
        catch
        {
            // 忽略
        }

        e.Handled = true;
    }

    private void RevealWeb()
    {
        if (!_visible || _hiding || !_navigated || !_entranceDone) return;
        _revealTimer?.Stop();
        LoadingPanel.Visibility = Visibility.Collapsed;
        Web.Visibility = Visibility.Visible;
        // 让网页拿到焦点：WM_MOUSEWHEEL 只投给焦点窗口，焦点在 WPF 时 WebView2 收不到原生滚轮。
                // 抽屉内的右键拖动 / 滚轮都由网页自身处理，所以这里必须把焦点交给 WebView2。
                try { Web.Focus(); } catch { }
    }

    /// <summary>取证助手：读取网页当前滚动位置与可滚动范围（开发期 --shot 使用）。</summary>
    public async Task<string> ScrollInfoAsync()
    {
        try
        {
            if (Web.CoreWebView2 is null) return "no-webview";
            var json = await Web.CoreWebView2.ExecuteScriptAsync(
                "(function(){var se=document.scrollingElement||document.documentElement;" +
                "var best=null,gap=0;" +
                "document.querySelectorAll('div,section,main,article').forEach(function(el){" +
                "var g=el.scrollHeight-el.clientHeight;if(g>gap&&el.clientHeight>120){gap=g;best=el;}});" +
                "var o='doc='+Math.round(se.scrollTop)+'/'+Math.round(se.scrollHeight-se.clientHeight);" +
                "if(best){o+=',node='+Math.round(best.scrollTop)+'/'+Math.round(best.scrollHeight-best.clientHeight);}" +
                "o+=(window.__mikoDragDbg?',drag='+JSON.stringify(window.__mikoDragDbg):',drag=none');" +
                "return o;})()");
            return json;
        }
        catch (Exception ex)
        {
            return "err:" + ex.Message;
        }
    }

    private async void Web_Loaded(object sender, RoutedEventArgs e)
    {
        if (_initialized) return;
        _initialized = true;
        try
        {
            var dataDir = Path.Combine(SettingsService.CacheDirectory, "webview");
            Directory.CreateDirectory(dataDir);
            var environment = await CoreWebView2Environment.CreateAsync(null, dataDir);
            await Web.EnsureCoreWebView2Async(environment);

            try
            {
                Web.CoreWebView2.Profile.PreferredColorScheme = ThemeService.IsDark
                    ? CoreWebView2PreferredColorScheme.Dark
                    : CoreWebView2PreferredColorScheme.Light;
            }
            catch
            {
                // 旧版运行时没有 PreferredColorScheme 时退回网页默认配色。
            }

            try
            {
                Web.CoreWebView2.Settings.UserAgent = BrowserView.MobileUserAgent;
                // 右键用于「按住拖动滑动页面」，屏蔽默认右键菜单免打扰。
                Web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                Web.CoreWebView2.Settings.IsZoomControlEnabled = false;
            }
            catch
            {
                // 个别旧版 WebView2 运行时不支持修改 UA。
            }

            await InjectAccountCookiesAsync();

            Web.CoreWebView2.NavigationCompleted += async (_, _) =>
            {
                _navigated = true;
                try { await Web.CoreWebView2.ExecuteScriptAsync(BrowserView.MobileWebScript); } catch { }
                await InjectDragScrollAsync();
                RevealWeb();
            };
            Web.CoreWebView2.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                try { Web.CoreWebView2.Navigate(args.Uri); } catch { }
            };

            Web.CoreWebView2.Navigate(_url);

            // 兜底：导航迟迟不完成时也把页面露出来，避免抽屉一直是加载态。
            _revealTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
            _revealTimer.Tick += (_, _) =>
            {
                _revealTimer?.Stop();
                _navigated = true;
                RevealWeb();
            };
            _revealTimer.Start();
        }
        catch
        {
            LoadingPanel.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// 1.0.60：注入「按住鼠标右键上下拖动滑动页面」——右键按下记录起点，拖动时平移可滚动容器的
    /// scrollTop（内容跟随手指方向移动），松开结束；同时屏蔽右键菜单与文本选中，避免干扰。
    /// </summary>
    private async Task InjectDragScrollAsync()
    {
        const string script = """
            (function(){
              if (window.__mikoDragScroll) { return 'ok'; }
              window.__mikoDragScroll = true;
              var dragging = false, startY = 0, startTop = 0, scroller = null;
              var dbg = window.__mikoDragDbg = { down: 0, move: 0, up: 0, pm: 0, top: 0 };
              function findScroller(el){
                while (el && el.nodeType === 1) {
                  var st = getComputedStyle(el);
                  var oy = st.overflowY;
                  if ((oy === 'auto' || oy === 'scroll' || oy === 'overlay') && el.scrollHeight > el.clientHeight + 1) {
                    return el;
                  }
                  el = el.parentElement;
                }
                var se = document.scrollingElement || document.documentElement;
                if (se && se.scrollHeight > se.clientHeight + 1) { return se; }
                return null;
              }
              function bestScroller(){
                var best = null, gap = 0;
                document.querySelectorAll('div,section,main,article').forEach(function(el){
                  var g = el.scrollHeight - el.clientHeight;
                  if (g > gap && el.clientHeight > 120) { gap = g; best = el; }
                });
                return best;
              }
              function stop(e){ if (e) { e.preventDefault(); e.stopPropagation(); } }
              function endDrag(reason){ dragging = false; dbg.end = reason || 'x'; document.documentElement.style.cursor = ''; }

              document.addEventListener('mousedown', function(e){
                if (e.button !== 2) { return; }
                dbg.down++;
                // 优先用「页面里可滚动范围最大」的容器（米游社兑换页的滚动区就是这种嵌套 div），
                // 找不到再退回按祖先链找 overflow 滚动容器。
                scroller = bestScroller() || findScroller(e.target);
                dbg.found = scroller ? 1 : 0;
                if (!scroller) { return; }
                dragging = true; startY = e.clientY; startTop = scroller.scrollTop;
                dbg.start = Math.round(startY);
                document.documentElement.style.cursor = 'grabbing';
                stop(e);
              }, true);

              document.addEventListener('mousemove', function(e){
                dbg.pm++;
                if (!dragging || !scroller) { return; }
                dbg.move++;
                scroller.scrollTop = startTop - (e.clientY - startY);
                dbg.top = Math.round(scroller.scrollTop);
                stop(e);
              }, true);

              document.addEventListener('pointermove', function(e){
                dbg.pm2 = (dbg.pm2 || 0) + 1;
              }, true);

              document.addEventListener('mouseup', function(e){
                if (e.button === 2) { dbg.up++; endDrag('up'); stop(e); }
              }, true);

              document.addEventListener('pointercancel', function(){ endDrag('cancel'); }, true);
              document.addEventListener('mouseup', function(e){ if (e.button === 2) { endDrag('mouseup2'); stop(e); } }, true);
              document.addEventListener('contextmenu', function(e){ stop(e); }, true);
              document.addEventListener('dragstart', function(e){ stop(e); }, true);
              document.addEventListener('selectstart', function(e){ if (dragging) { stop(e); } }, true);
              window.addEventListener('blur', function(){ endDrag('blur'); });
              return 'ok';
            })();
            """;
        try
        {
            if (Web.CoreWebView2 is not null) await Web.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch
        {
            // 注入失败不影响页面基本浏览。
        }
    }

    /// <summary>把软件内已登录的米游社 Cookie 注入抽屉里的 WebView2（与软件内浏览器一致）。</summary>
    private async Task InjectAccountCookiesAsync()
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
            // Cookie 注入失败不阻断浏览。
        }

        await Task.CompletedTask;
    }
}