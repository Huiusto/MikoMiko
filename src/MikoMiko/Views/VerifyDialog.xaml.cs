using Microsoft.Web.WebView2.Core;
using MikoMiko.Models;
using MikoMiko.Services;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace MikoMiko.Views;

/// <summary>
/// 极验验证弹窗：每日任务 1034 验证与手机号验证码登录风控（-3101 / x-rpc-aigis）共用。
/// 只显示官方验证器本体（浅蓝白标题栏 + 可关闭），验证成功拿到 getValidate() 原始 JSON。
/// </summary>
public partial class VerifyDialog : Window
{
    public sealed record VerifyResult(string? Validation, string? Challenge, string? Error);

    /// <summary>标题栏高度，窗口高度 = 验证器高度 + 标题栏。</summary>
    private const double TitleBarHeight = 36;

    private readonly HoyoAccount? _account;
    private readonly string? _aigis;
    private readonly SignService.GeetestChallenge _create;
    private readonly bool _official;
    private bool _initialized;
    private string? _validation;
    private string? _challenge;
    private bool _closing;
    private readonly TaskCompletionSource<VerifyResult> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private VerifyDialog(HoyoAccount? account, string? aigis, SignService.GeetestChallenge create, bool official = false)
    {
        InitializeComponent();
        _account = account;
        _aigis = aigis;
        _create = create;
        _official = official;
        _challenge = create.Challenge;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape) CloseDialog();
        };
        Closed += (_, _) => _completion.TrySetResult(new VerifyResult(_validation, _challenge, null));
        Loaded += OnLoaded;
    }

    /// <summary>
    /// 先在后台申请极验，再显示窗口；窗口初始透明，验证器渲染完成后才显示，
    /// 避免先弹出白底加载框。返回 getValidate() 原始 JSON 与 challenge。
    /// </summary>
    public static async Task<VerifyResult> ShowAsync(Window? owner, HoyoAccount account, string? aigis = null)
    {
        var (create, error) = await SignService.CreateVerificationAsync(account.Cookie);
        if (create is null)
            return new VerifyResult(null, null, error ?? "申请验证码失败");

        owner ??= Application.Current?.MainWindow;
        var dialog = new VerifyDialog(account, aigis, create)
        {
            // WebView2 在完全透明的窗口里会暂停渲染，极验 onReady 可能永远不触发；
            // 用极低透明度保持合成器工作，验证器排好版后再完全显示。
            Opacity = 1,
        };
        if (owner is not null && owner.IsVisible) dialog.Owner = owner;
        // 不使用模态 ShowDialog：WebView2 在模态窗口内关闭时偶发卡住消息循环。
        dialog.Show();
        return await dialog._completion.Task;
    }

    /// <summary>
    /// 手机号验证码登录遇米哈游风控（-3101 / 响应头 x-rpc-aigis）时弹出极验窗口。
    /// 不申请 stoken 版极验（/misc/api/createVerification 需要登录态），直接解析 aigis 里的
    /// gt / challenge / risk_type / use_v4 / session_id（与官网 login-platform 的 aigis 流程一致）。
    /// 返回请求头 x-rpc-aigis 的值「session_id;base64(JSON.stringify(getValidate()))」；失败或用户关闭时 Header 为空并带提示。
    /// </summary>
    public static async Task<(string? Header, string? Error)> ShowAigisAsync(Window? owner, string aigisJson)
    {
        string sessionId = "";
        SignService.GeetestChallenge? create = null;
        try
        {
            using var outer = JsonDocument.Parse(aigisJson ?? "");
            var root = outer.RootElement;
            if (root.TryGetProperty("session_id", out var sid) && sid.ValueKind == JsonValueKind.String)
                sessionId = sid.GetString() ?? "";
            else if (root.TryGetProperty("sessionId", out var sid2) && sid2.ValueKind == JsonValueKind.String)
                sessionId = sid2.GetString() ?? "";

            JsonElement dataEl = default;
            if (root.TryGetProperty("data", out var data))
            {
                if (data.ValueKind == JsonValueKind.String)
                {
                    var dataText = data.GetString() ?? "";
                    if (!string.IsNullOrWhiteSpace(dataText))
                    {
                        using var inner = JsonDocument.Parse(dataText);
                        dataEl = inner.RootElement.Clone();
                    }
                }
                else if (data.ValueKind == JsonValueKind.Object)
                {
                    dataEl = data.Clone();
                }
            }
            if (dataEl.ValueKind != JsonValueKind.Object)
                return (null, "米哈游风控数据格式异常，无法发起极验验证，请稍后重试。");

            var gt = dataEl.GetProp("gt");
            if (string.IsNullOrEmpty(gt)) gt = dataEl.GetProp("captcha_id");
            if (string.IsNullOrEmpty(gt))
                return (null, "米哈游风控数据缺少极验参数，无法发起极验验证，请稍后重试。");
            var challenge = dataEl.GetProp("challenge");
            var risk = dataEl.GetProp("risk_type");
            var useV4 = dataEl.TryGetProperty("use_v4", out var v) &&
                        (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.Number && v.GetInt32() == 1));
            create = new SignService.GeetestChallenge(gt,
                string.IsNullOrEmpty(challenge) ? null : challenge,
                string.IsNullOrEmpty(risk) ? null : risk,
                useV4 || string.IsNullOrEmpty(challenge));
        }
        catch
        {
            return (null, "米哈游风控数据解析失败，无法发起极验验证，请稍后重试。");
        }
        if (string.IsNullOrEmpty(sessionId))
            return (null, "米哈游风控数据缺少 session_id，无法发起极验验证，请稍后重试。");

        owner ??= Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
                   ?? Application.Current?.MainWindow;
        var dialog = new VerifyDialog(null, aigisJson, create, official: true)
        {
            // v4 点选图形面板（product: bind）约 336×450 DIP，窗口留出合适边距。
            Width = 380,
            Height = 524,
            Opacity = 1,
        };
        if (owner is not null && owner.IsVisible) dialog.Owner = owner;
        dialog.Show();
        var result = await dialog._completion.Task;
        if (string.IsNullOrWhiteSpace(result.Validation))
            return (null, result.Error is { Length: > 0 } err && !err.Contains("取消")
                ? err
                : "已取消极验验证，验证码没有发出。");
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(result.Validation));
        return ($"{sessionId};{payload}", null);
    }

    private void CloseDialog()
    {
        if (_closing) return;
        _closing = true;
        _completion.TrySetResult(new VerifyResult(_validation, _challenge, null));
        try { Hide(); } catch { }
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try { Close(); } catch { }
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_initialized) return;
        _initialized = true;
        await LoadCaptchaAsync();
    }

    private async Task LoadCaptchaAsync()
    {
        try
        {
            var dataDir = Path.Combine(SettingsService.CacheDirectory, "webview-verify");
            Directory.CreateDirectory(dataDir);
            if (Web.CoreWebView2 is null)
            {
                var environment = await CoreWebView2Environment.CreateAsync(null, dataDir);
                await Web.EnsureCoreWebView2Async(environment);
                var core = Web.CoreWebView2;
                if (core is null)
                {
                    _completion.TrySetResult(new VerifyResult(null, null, "WebView2 初始化失败"));
                    CloseDialog();
                    return;
                }
                core.WebMessageReceived += OnWebMessageReceived;
                core.NewWindowRequested += (_, args) => args.Handled = true;
            }

            Web.NavigateToString(BuildHtml(_create));
        }
        catch (Exception ex)
        {
            _completion.TrySetResult(new VerifyResult(null, null, "验证码初始化失败：" + ex.Message));
            CloseDialog();
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        var (type, data) = ParseWebMessage(e.WebMessageAsJson);
        if (string.IsNullOrWhiteSpace(type)) return;

        switch (type)
        {
            case "ready":
                // 验证器已经排好版，再把整个窗口显示出来。
                Opacity = 1;
                break;

            case "error":
                Opacity = 1;
                break;

            case "size":
                ApplyCaptchaSize(data);
                break;

            case "close":
                CloseDialog();
                break;

            case "validate":
                if (string.IsNullOrWhiteSpace(data)) break;
                _validation = data;
                _completion.TrySetResult(new VerifyResult(_validation, _challenge, null));
                Dispatcher.BeginInvoke(new Action(CloseDialog), System.Windows.Threading.DispatcherPriority.Background);
                break;
        }
    }

    private void ApplyCaptchaSize(string? data)
    {
        if (string.IsNullOrWhiteSpace(data)) return;
        try
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            var w = root.TryGetProperty("width", out var wr) ? wr.GetDouble() : 0;
            var h = root.TryGetProperty("height", out var hr) ? hr.GetDouble() : 0;
            if (w < 260 || h < 260 || w > 720 || h > 900) return;
            Width = w + 2;
            Height = h + TitleBarHeight + 2;
            if (Owner is { IsVisible: true } owner)
            {
                Left = owner.Left + (owner.ActualWidth - Width) / 2;
                Top = owner.Top + (owner.ActualHeight - Height) / 2;
            }
            else
            {
                Left = (SystemParameters.WorkArea.Width - Width) / 2 + SystemParameters.WorkArea.Left;
                Top = (SystemParameters.WorkArea.Height - Height) / 2 + SystemParameters.WorkArea.Top;
            }
        }
        catch { }
    }

    /// <summary>
    /// 兼容两种 WebView2 消息：宿主以 JSON 对象 postMessage，或以 JSON 字符串 postMessage。
    /// </summary>
    private static (string? Type, string? Data) ParseWebMessage(string raw)
    {
        for (var depth = 0; depth < 2; depth++)
        {
            if (string.IsNullOrWhiteSpace(raw)) return (null, null);
            try
            {
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.String)
                {
                    raw = root.GetString() ?? "";
                    continue;
                }
                if (root.ValueKind != JsonValueKind.Object) return (null, null);

                string? type = null;
                string? data = null;
                if (root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String)
                    type = t.GetString();
                if (root.TryGetProperty("data", out var d))
                    data = d.ValueKind == JsonValueKind.String ? d.GetString() : d.GetRawText();
                return (type, data);
            }
            catch
            {
                return (null, null);
            }
        }
        return (null, null);
    }

    private string BuildHtml(SignService.GeetestChallenge create)
    {
        var sessionId = ReadSessionId(_aigis);
        var payload = JsonSerializer.Serialize(new
        {
            gt = create.Gt,
            challenge = create.Challenge,
            riskType = string.IsNullOrWhiteSpace(create.RiskType) ? "slide" : create.RiskType,
            useV4 = create.UseV4,
            sessionId,
            // 风控 aigis 走官网同款参数（product: 'bind' + hideSuccess + onReady showCaptcha）；
            // 每日任务 1034 保持原来的 popup 形态。
            official = _official,
        });

        try
        {
            // 显式指定 MikoMiko 程序集，避免入口程序集不是 MikoMiko 时（如测试宿主）读不到内嵌资源。
            var uri = new Uri("pack://application:,,,/MikoMiko;component/Assets/Verify/geetest.html");
            var info = Application.GetResourceStream(uri);
            if (info is not null)
            {
                using var reader = new StreamReader(info.Stream);
                return reader.ReadToEnd().Replace("__DATA__", payload);
            }
        }
        catch
        {
            // 资源读取失败时走下方提示页。
        }

        return "<html><body style=\"font-family:sans-serif;padding:24px;color:#b2564b\">" +
               "验证码页面资源缺失，请重新安装软件。</body></html>";
    }

    private static string ReadSessionId(string? aigis)
    {
        if (string.IsNullOrWhiteSpace(aigis)) return "";
        try
        {
            using var doc = JsonDocument.Parse(aigis);
            var root = doc.RootElement;
            if (root.TryGetProperty("session_id", out var s) && s.ValueKind == JsonValueKind.String)
                return s.GetString() ?? "";
            if (root.TryGetProperty("sessionId", out var s2) && s2.ValueKind == JsonValueKind.String)
                return s2.GetString() ?? "";
        }
        catch
        {
            // aigis 不是 JSON 时忽略。
        }
        return "";
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => CloseDialog();

    private void TitleBar_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }
}
