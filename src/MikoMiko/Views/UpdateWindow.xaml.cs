using MikoMiko.Models;
using MikoMiko.Services;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;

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
        VersionText.Text = string.IsNullOrWhiteSpace(info.Tag) ? $"v{info.Version}" : info.Tag;
        NotesText.Text = string.IsNullOrWhiteSpace(info.Notes) ? "该版本未提供更新说明。" : info.Notes;
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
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
        string? path;
        try
        {
            path = await UpdateService.DownloadAsync(_info, progress, _downloadCancel.Token);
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
}
