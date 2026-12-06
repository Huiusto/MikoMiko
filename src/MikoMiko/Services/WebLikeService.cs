using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace MikoMiko.Services;

/// <summary>
/// 点赞写入通道。官方网页端已把「点赞」迁移到 apihub/api/upvotePost，
/// 该接口要求网页端的 DS 签名（客户端 salt 与 App 端不同，无法离线复算）。
/// 这里用一个隐藏的 WebView2 打开米游社站点，借用站点自身的 axios 签名器发请求，
/// 既能拿到正确的 DS，也不需要用户额外操作。闲置一段时间后自动释放。
/// </summary>
public static class WebLikeService
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static Window? _host;
    private static WebView2? _web;
    private static bool _ready;
    private static string _cookie = string.Empty;
    private static DispatcherTimer? _idle;

    /// <summary>点赞 / 取消点赞。cancel=true 表示取消点赞。</summary>
    public static async Task<bool> LikeAsync(string postId, bool cancel, string cookie)
    {
        if (string.IsNullOrWhiteSpace(postId) || string.IsNullOrWhiteSpace(cookie)) return false;

        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!await EnsureAsync(cookie).ConfigureAwait(false)) return false;

            var payload = JsonSerializer.Serialize(new
            {
                post_id = postId,
                is_cancel = cancel,
            });
            var script = """
                (function(){
                  window.__mikoLike = null;
                  try {
                    if (!window.$nuxt || !window.$nuxt.$axios) {
                      window.__mikoLike = JSON.stringify({retcode:-2,message:'no axios'});
                      return;
                    }
                    var p = __PAYLOAD__;
                    window.$nuxt.$axios.post('/apihub/api/upvotePost', p)
                      .then(function(r){ window.__mikoLike = JSON.stringify(r.data); })
                      .catch(function(e){
                        var d = e && e.response && e.response.data;
                        window.__mikoLike = JSON.stringify(d || {retcode:-1,message:String(e && e.message)});
                      });
                  } catch(e) {
                    window.__mikoLike = JSON.stringify({retcode:-3,message:String(e)});
                  }
                })();
                """.Replace("__PAYLOAD__", payload);

            var result = await RunOnUiAsync(async () =>
            {
                if (_web?.CoreWebView2 is null) return null;
                await _web.CoreWebView2.ExecuteScriptAsync(script);
                for (var i = 0; i < 60; i++)
                {
                    await Task.Delay(150);
                    var raw = await _web.CoreWebView2.ExecuteScriptAsync("window.__mikoLike");
                    if (string.IsNullOrWhiteSpace(raw) || raw == "null") continue;
                    var text = JsonSerializer.Deserialize<string>(raw);
                    if (string.IsNullOrWhiteSpace(text)) continue;
                    return text;
                }
                return null;
            }).ConfigureAwait(false);

            Touch();
            if (string.IsNullOrWhiteSpace(result)) return false;
            try
            {
                using var doc = JsonDocument.Parse(result);
                return doc.RootElement.TryGetProperty("retcode", out var code)
                       && code.ValueKind == JsonValueKind.Number
                       && code.GetInt32() == 0;
            }
            catch
            {
                return false;
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<bool> EnsureAsync(string cookie)
    {
        if (_ready && _cookie == cookie && _web?.CoreWebView2 is not null) return true;
        _ready = false;

        return await RunOnUiAsync(async () =>
        {
            try
            {
                if (_web is null)
                {
                    var dataDir = System.IO.Path.Combine(SettingsService.DataDirectory, "webview-like");
                    System.IO.Directory.CreateDirectory(dataDir);
                    _web = new WebView2();
                    _host = new Window
                    {
                        Width = 420,
                        Height = 320,
                        Left = -2400,
                        Top = -2400,
                        WindowStyle = WindowStyle.ToolWindow,
                        ShowInTaskbar = false,
                        ShowActivated = false,
                        Opacity = 0,
                        Content = _web,
                    };
                    _host.Show();
                    var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
                    await _web.EnsureCoreWebView2Async(env);
                    _web.CoreWebView2.Settings.AreDevToolsEnabled = false;
                    _web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                    _web.CoreWebView2.Settings.IsStatusBarEnabled = false;
                }

                await ApplyCookieAsync(cookie);

                if (_web.Source is null || _web.Source.AbsoluteUri == "about:blank")
                {
                    var loaded = new TaskCompletionSource<bool>();
                    void OnNav(object? s, CoreWebView2NavigationCompletedEventArgs e) => loaded.TrySetResult(true);
                    _web.CoreWebView2.NavigationCompleted += OnNav;
                    _web.CoreWebView2.Navigate("https://www.miyoushe.com/ys/");
                    await Task.WhenAny(loaded.Task, Task.Delay(20000));
                    _web.CoreWebView2.NavigationCompleted -= OnNav;
                }

                for (var i = 0; i < 40; i++)
                {
                    var ok = await _web.CoreWebView2.ExecuteScriptAsync(
                        "(window.$nuxt && window.$nuxt.$axios) ? '1' : '0'");
                    if (ok.Contains('1'))
                    {
                        _cookie = cookie;
                        _ready = true;
                        Touch();
                        return true;
                    }
                    await Task.Delay(250);
                }
                return false;
            }
            catch
            {
                return false;
            }
        });
    }

    private static async Task ApplyCookieAsync(string cookie)
    {
        if (_web?.CoreWebView2 is null) return;
        var manager = _web.CoreWebView2.CookieManager;
        foreach (var pair in cookie.Split(';'))
        {
            var text = pair.Trim();
            if (text.Length == 0) continue;
            var index = text.IndexOf('=');
            if (index <= 0) continue;
            var name = text[..index].Trim();
            var value = text[(index + 1)..].Trim();
            if (name.Length == 0 || value.Length == 0) continue;
            foreach (var domain in new[] { ".miyoushe.com", "www.miyoushe.com", ".mihoyo.com" })
            {
                try
                {
                    var c = manager.CreateCookie(name, value, domain, "/");
                    c.IsHttpOnly = false;
                    manager.AddOrUpdateCookie(c);
                }
                catch
                {
                    // 单个 Cookie 写不进去不影响其它项
                }
            }
        }
    }

    private static void Touch()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;
        _ = dispatcher.InvokeAsync(() =>
        {
            _idle ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(120) };
            _idle.Tick -= OnIdle;
            _idle.Tick += OnIdle;
            _idle.Stop();
            _idle.Start();
        });
    }

    private static void OnIdle(object? sender, EventArgs e)
    {
        _idle?.Stop();
        try
        {
            _ready = false;
            _cookie = string.Empty;
            _host?.Close();
        }
        catch
        {
            // 忽略
        }
        _host = null;
        _web = null;
    }

    private static async Task<T> RunOnUiAsync<T>(Func<Task<T>> action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return await action().ConfigureAwait(false);
        if (dispatcher.CheckAccess()) return await action().ConfigureAwait(true);
        return await dispatcher.InvokeAsync(action).Task.Unwrap().ConfigureAwait(false);
    }
}