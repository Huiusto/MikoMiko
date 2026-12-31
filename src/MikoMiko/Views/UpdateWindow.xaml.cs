using MikoMiko.Models;
using MikoMiko.Services;
using System.Diagnostics;
using System.Windows;

namespace MikoMiko.Views;

public partial class UpdateWindow : Window
{
    private readonly UpdateService.UpdateInfo _info;
    private readonly AppSettings _settings;
    private readonly CancellationTokenSource _downloadCancel = new();
    private bool _downloading;

    public UpdateWindow(UpdateService.UpdateInfo info, AppSettings settings)
    {
        InitializeComponent();
        _info = info;
        _settings = settings;
        // 1.2.01：窗口句柄就绪后再钉死样式，保证「更新提示」页与「下载安装包」页都不可拖动。
        SourceInitialized += (_, _) => UpdateWindow_Unmovable();
        Activated += (_, _) => Topmost = true;
        VersionText.Text = string.IsNullOrWhiteSpace(info.Tag) ? $"v{info.Version}" : info.Tag;
        NotesText.Text = string.IsNullOrWhiteSpace(info.Notes) ? "该版本未提供更新说明。" : info.Notes;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        // 关闭窗口不等于忽略该版本，下次启动仍会提示。
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_downloading) _downloadCancel.Cancel();
        base.OnClosed(e);
    }

    private void ProgressClose_Click(object sender, RoutedEventArgs e)
    {
        // 下载中关闭：先停掉所有分段连接，再关窗。
        if (_downloading) _downloadCancel.Cancel();
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        // 用户明确取消：记住该版本，启动时不再弹出
        _settings.IgnoredUpdateVersion = _info.Tag;
        Close();
    }

    private void OpenRelease_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_info.PageUrl)) return;
        try
        {
            Process.Start(new ProcessStartInfo(_info.PageUrl) { UseShellExecute = true });
        }
        catch
        {
            StatusText.Text = "无法打开 Release 页面";
        }
    }

    private void ShowProgressPage()
    {
        NoticePage.Visibility = Visibility.Collapsed;
        ProgressPage.Visibility = Visibility.Visible;
        ProgressStatus.Text = "正在下载安装包";
        _lastDone = 0;
        _lastAt = default;
        _speedBytes = 0;
        ProgressDetail.Text = "正在连接下载源…";
        SetProgress(0);
    }

    private void ShowNoticePage(string message)
    {
        ProgressPage.Visibility = Visibility.Collapsed;
        NoticePage.Visibility = Visibility.Visible;
        DownloadPanel.Visibility = Visibility.Visible;
        StatusText.Text = message;
    }

    private void SetProgress(double value)
    {
        value = Math.Clamp(value, 0, 1);
        ProgressFill.Width = 570 * value;
        ProgressPercent.Text = $"{(int)Math.Round(value * 100)}%";
    }

    private long _lastDone;
    private DateTime _lastAt;
    private double _speedBytes;      // 指数平滑后的速度（字节/秒）

    /// <summary>下载明细：已下载 / 总大小 · 速度 · 预计剩余时间（全部来自真实回调，不估算下载源）。</summary>
    private void SetDetail((long Done, long Total) d)
    {
        var now = DateTime.UtcNow;
        if (_lastAt != default)
        {
            var seconds = (now - _lastAt).TotalSeconds;
            if (seconds > 0.05)
            {
                var delta = Math.Max(0, d.Done - _lastDone);
                var instant = delta / seconds;
                _speedBytes = _speedBytes <= 0 ? instant : _speedBytes * 0.6 + instant * 0.4;
            }
        }

        _lastDone = d.Done;
        _lastAt = now;

        var sizeText = d.Total > 0
            ? $"{Mb(d.Done)} / {Mb(d.Total)}"
            : Mb(d.Done);
        var speedText = _speedBytes > 1 ? $"{Mb(_speedBytes)}/s" : "—";
        var etaText = "—";
        if (_speedBytes > 1 && d.Total > d.Done)
        {
            var seconds = (d.Total - d.Done) / _speedBytes;
            etaText = seconds >= 3600
                ? TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss")
                : TimeSpan.FromSeconds(seconds).ToString(@"mm\:ss");
        }

        ProgressDetail.Text = $"已下载 {sizeText} · {speedText} · 剩余 {etaText}";
    }

    private static string Mb(double bytes) =>
        bytes >= 1024L * 1024L * 1024L
            ? $"{bytes / (1024d * 1024d * 1024d):F2} GB"
            : $"{bytes / (1024d * 1024d):F1} MB";

#if DEBUG
    /// <summary>设计验收用：不发网络、直接把进度页切出来喂几个假进度，用于截图核对版式与锁位。</summary>
    internal void PreviewProgressPage()
    {
        ShowProgressPage();
        SetDetail((36_700_000, 84_500_000));
        SetProgress(0.43);
    }
#endif

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_info.AssetUrl))
        {
            OpenRelease_Click(sender, e);
            return;
        }

        InstallButton.IsEnabled = false;
        _downloading = true;
        ShowProgressPage();

        var progress = new Progress<double>(SetProgress);
        var detail = new Progress<(long Done, long Total)>(SetDetail);
        string? path;
        try
        {
            path = await UpdateService.DownloadAsync(_info, progress, _downloadCancel.Token, detail);
        }
        catch (OperationCanceledException)
        {
            path = null;
        }

        _downloading = false;
        if (path is null)
        {
            InstallButton.IsEnabled = true;
            ShowNoticePage("下载失败，请检查网络后重试");
            return;
        }

        SetProgress(1);
        ProgressStatus.Text = "正在安装，即将重启…";
        await Task.Delay(300);

        if (UpdateService.RunInstaller(path))
        {
            Application.Current.Shutdown();
        }
        else
        {
            ProgressStatus.Text = "安装包已下载，请手动运行";
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
    }

    // 1.2.01：更新提示与下载安装包两个弹窗固定位置、不可拖动、始终盖在最上层。
    // 除 XAML 里已声明的 NoResize / WindowStyle=None 外，再从系统层把标题栏、系统菜单、
    // 可调整边框等「能被拖动 / 能被系统接管移动」的样式全部去掉，避免被主题或系统设置改写。
    private void UpdateWindow_Unmovable()
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        const int GWL_STYLE = -16;
        const int WS_CAPTION = 0x00C00000;
        const int WS_SYSMENU = 0x00080000;
        const int WS_THICKFRAME = 0x00040000;
        const int WS_MINIMIZEBOX = 0x00020000;
        const int WS_MAXIMIZEBOX = 0x00010000;
        var style = GetWindowLong(handle, GWL_STYLE);
        style &= ~(WS_CAPTION | WS_SYSMENU | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX);
        SetWindowLong(handle, GWL_STYLE, style);
        Topmost = true;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int index);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int index, int value);
}
