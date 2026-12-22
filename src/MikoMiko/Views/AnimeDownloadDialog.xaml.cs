using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using MikoMiko.Services;

namespace MikoMiko.Views;

/// <summary>
/// 选集下载选择弹窗：勾选要下载的集数，支持全选 / 取消全选、已勾选数量统计。
/// 确认后由播放页把所选任务交给 <see cref="AnimeDownloadService"/> 开始下载。
/// </summary>
public partial class AnimeDownloadDialog : Window
{
    private readonly ObservableCollection<AnimeDownloadTask> _tasks = new();

    /// <summary>弹窗确认后勾选的下载任务。</summary>
    public IReadOnlyList<AnimeDownloadTask> SelectedTasks => _tasks.Where(t => t.IsSelected).ToList();

    public AnimeDownloadDialog(string showTitle, IEnumerable<AnimeDownloadTask> tasks)
    {
        InitializeComponent();
        ShowNameText.Text = string.IsNullOrWhiteSpace(showTitle) ? string.Empty : $"《{showTitle}》";
        foreach (var task in tasks) _tasks.Add(task);
        EpisodeList.ItemsSource = _tasks;
        UpdateCount();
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

    private void OnMaskClick(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, Mask)) CloseDialog();
    }

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CloseDialog();
            e.Handled = true;
        }
    }

    private void CloseDialog()
    {
        DialogResult = false;
        Close();
    }
}
