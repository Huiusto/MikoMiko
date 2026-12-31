using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MikoMiko.Models;
using MikoMiko.Services;

namespace MikoMiko.ViewModels;

/// <summary>帖子详情（独立窗口）。</summary>
public sealed partial class PostDetailViewModel : ObservableObject
{
    private readonly ContentService _content;

    public PostDetailViewModel(FeedItem item, ContentService content)
    {
        _content = content;
        Detail = item;
    }

    [ObservableProperty] private FeedItem _detail;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isError;
    [ObservableProperty] private string _toast = string.Empty;
    [ObservableProperty] private string _copyLinkHint = string.Empty;

    public async Task LoadAsync()
    {
        IsLoading = true;
        IsError = false;
        try
        {
            Detail = await _content.GetDetailAsync(Detail);
        }
        catch
        {
            IsError = true;
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private void CopyLink()
    {
        if (string.IsNullOrWhiteSpace(Detail.WebUrl)) return;
        try
        {
            Clipboard.SetText(Detail.WebUrl);
            CopyLinkHint = "已复制链接";
        }
        catch
        {
            // 忽略
        }
    }
}
