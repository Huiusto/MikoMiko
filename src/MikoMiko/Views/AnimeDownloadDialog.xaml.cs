using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using MikoMiko.Services;
using Microsoft.Win32;

namespace MikoMiko.Views;

/// <summary>
/// 选集下载选择弹窗：勾选要下载的集数，支持全选 / 取消全选、已勾选数量统计。
/// 确认后由播放页把所选任务交给 <see cref="AnimeDownloadService"/> 开始下载。
/// 0.1.99：无压暗遮罩；显示当前下载位置并支持弹窗内「更改下载位置」（与设置页「下载位置」同步保存）；
/// 点击空白处 / Esc 不关闭，只能点「取消」或右上角 ✕。
/// </summary>
public partial class AnimeDownloadDialog : Window
{
    private readonly ObservableCollection<AnimeDownloadTask> _tasks = new();
    private readonly string _showTitle;
    private readonly CancellationTokenSource _sizeCts = new();

    /// <summary>每集大小探测回调（由播放页传入下载服务的 ProbeSizesAsync）。</summary>
    public Func<IReadOnlyList<AnimeDownloadTask>, CancellationToken, Task>? SizeProbe { get; set; }

    /// <summary>弹窗确认后勾选的下载任务。</summary>
    public IReadOnlyList<AnimeDownloadTask> SelectedTasks => _tasks.Where(t => t.IsSelected).ToList();

    public AnimeDownloadDialog(string showTitle, IEnumerable<AnimeDownloadTask> tasks)
    {
        InitializeComponent();
        _showTitle = string.IsNullOrWhiteSpace(showTitle) ? "未命名" : showTitle.Trim();
        ShowNameText.Text = $"《{_showTitle}》";
        foreach (var task in tasks) _tasks.Add(task);
        EpisodeList.ItemsSource = _tasks;
        UpdateCount();
        UpdateDownloadLocationText();
        Loaded += OnLoaded;
        Closed += (_, _) => _sizeCts.Cancel();
    }

    /// <summary>弹窗显示后异步探测各集大小，逐条刷新为 MB 文案；探测失败保持「大小未知」。</summary>
    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (SizeProbe is null) return;
        try
        {
            await SizeProbe(_tasks.ToList(), _sizeCts.Token);
        }
        catch
        {
            // 探测失败不影响下载
        }
    }

    private void UpdateDownloadLocationText()
    {
        var root = AnimeDownloadService.ResolveRootDirectory();
        DownloadPathText.Text = root;
        DownloadPathText.ToolTip = root;
    }

    /// <summary>弹窗内更改下载位置：同步写回设置里的下载目录，并把已生成的选集目标路径换到新目录。</summary>
    private void OnChangeFolderClick(object sender, RoutedEventArgs e)
    {
        var root = AnimeDownloadService.ResolveRootDirectory();
        var dialog = new OpenFolderDialog
        {
            Title = "选择追番/影视下载位置",
            InitialDirectory = Directory.Exists(root) ? root : AppInfo.DefaultDownloadDirectory,
        };
        if (dialog.ShowDialog() != true) return;

        var folder = dialog.FolderName;
        if (string.IsNullOrWhiteSpace(folder)) return;
        App.SettingsService.Current.DownloadPath = folder;

        var newRoot = AnimeDownloadService.ResolveRootDirectory();
        var showFolder = SanitizeFolderName(_showTitle);
        foreach (var task in _tasks)
        {
            var fileName = Path.GetFileName(task.TargetPath);
            task.TargetPath = Path.Combine(newRoot, showFolder, fileName);
        }
        UpdateDownloadLocationText();
    }

    private static string SanitizeFolderName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var result = new string(chars).Trim().TrimEnd('.');
        return result.Length == 0 ? "未命名" : result;
    }

    private void UpdateCount()
    {
        var selected = _tasks.Count(t => t.IsSelected);
        CountText.Text = $"已勾选 {selected} / 共 {_tasks.Count} 集";
    }

    private void OnEpisodeChecked(object sender, RoutedEventArgs e) => UpdateCount();

    private void OnSelectAllClick(object sender, RoutedEventArgs e)
    {
        foreach (var task in _tasks) task.IsSelected = true;
        UpdateCount();
    }

    private void OnClearAllClick(object sender, RoutedEventArgs e)
    {
        foreach (var task in _tasks) task.IsSelected = false;
        UpdateCount();
    }

    private void OnStartClick(object sender, RoutedEventArgs e)
    {
        if (SelectedTasks.Count == 0)
        {
            DialogService.ShowWarning("请先勾选要下载的集数");
            return;
        }
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => CloseDialog();

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseDialog();

    // 0.1.99：点空白处 / Esc 不再关闭弹窗，只能通过「取消」或右上角 ✕ 关闭。

    private void CloseDialog()
    {
        DialogResult = false;
        Close();
    }
}