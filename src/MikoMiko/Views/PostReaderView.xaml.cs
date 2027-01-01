using MikoMiko.Services;
using MikoMiko.ViewModels;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace MikoMiko.Views;

/// <summary>软件内帖子阅读器（含内联视频与评论）。</summary>
public partial class PostReaderView : UserControl
{
    private readonly PostReaderViewModel _vm;
    private readonly DispatcherTimer _inlineTimer;
    private readonly DispatcherTimer _videoTimer;
    private readonly DispatcherTimer _copyHintTimer;
    private bool _localApplied;
    private bool _updatingInlineSlider;
    private bool _draggingInline;
    private bool _inlinePlaying;
    private bool _draggingVideo;
    private bool _updatingVideoSlider;
    private readonly DispatcherTimer _videoHideTimer;
    private readonly DispatcherTimer _fsTimer;
    private bool _fsPlaying;
    private bool _updatingFsSlider;
    private bool _draggingFs;
    private bool _fsBarHiding;
    private readonly DispatcherTimer _fsHideTimer;
    private string _lightboxUrl = string.Empty;
    private int _lightboxIndex;
    private bool _lightboxPanning;
    private Point _lightboxLastPoint;

    public PostReaderView(PostReaderViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;

        _inlineTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _inlineTimer.Tick += (_, _) => UpdateInlineProgress();
        _videoTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _videoTimer.Tick += (_, _) => UpdateVideoProgress();
        // 帖子视频控制栏：鼠标离开 1 秒后收起（向下滑出 + 淡出）
        _videoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _videoHideTimer.Tick += (_, _) =>
        {
            _videoHideTimer.Stop();
            HideVideoControls();
        };
        _fsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _fsTimer.Tick += (_, _) => UpdateFsProgress();
        _fsHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
        _fsHideTimer.Tick += (_, _) =>
        {
            _fsHideTimer.Stop();
            if (_fsPlaying && !FsBar.IsMouseOver) HideFsBar();
        };

        _copyHintTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _copyHintTimer.Tick += (_, _) =>
        {
            _copyHintTimer.Stop();
            _vm.CopyLinkHint = string.Empty;
        };

        Media.MediaOpened += (_, _) =>
        {
            if (!Media.NaturalDuration.HasTimeSpan) return;
            VideoProgress.Maximum = Media.NaturalDuration.TimeSpan.TotalSeconds;
            VideoTime.Text = $"00:00 / {Format(Media.NaturalDuration.TimeSpan)}";
        };
        Media.MediaEnded += (_, _) => ShowCover();
        Media.MediaFailed += (_, _) =>
        {
            ShowCover();
            _vm.BufferText = "视频播放失败，可点击重试";
        };

        _vm.PropertyChanged += OnViewModelChanged;
        Loaded += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_vm.VideoLocalPath)) ApplyLocal();
            // 用 handledEventsToo 挂在窗口上：主窗口自己那层 Esc 处理可能先把事件标记为已处理
            if (Window.GetWindow(this) is MainWindow window)
                window.AddHandler(Keyboard.PreviewKeyDownEvent,
                    new System.Windows.Input.KeyEventHandler(Window_PreviewKeyDown), true);
        };
        Unloaded += (_, _) =>
        {
            if (Window.GetWindow(this) is MainWindow window)
                window.RemoveHandler(Keyboard.PreviewKeyDownEvent,
                    new System.Windows.Input.KeyEventHandler(Window_PreviewKeyDown));
            Media.Pause();
            Media.Source = null;
            _inlineTimer.Stop();
            _videoTimer.Stop();
            _copyHintTimer.Stop();
            _videoHideTimer.Stop();
            _fsTimer.Stop();
            _fsHideTimer.Stop();
            InlineMedia.Pause();
            InlineMedia.Source = null;
            FsMedia.Pause();
            FsMedia.Source = null;
            PostVideoFullscreen.Visibility = Visibility.Collapsed;
            _fsPlaying = false;
        };
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PostReaderViewModel.VideoLocalPath))
        {
            _localApplied = false;
            if (!string.IsNullOrWhiteSpace(_vm.VideoLocalPath)) ApplyLocal();
        }
        else if (e.PropertyName == nameof(PostReaderViewModel.CopyLinkHint))
        {
            _copyHintTimer.Stop();
            if (!string.IsNullOrWhiteSpace(_vm.CopyLinkHint)) _copyHintTimer.Start();
        }
    }

    /// <summary>全屏时按 Esc 先退出全屏（同时把窗口的整窗全屏一并还原）。</summary>
    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (PostVideoFullscreen.Visibility != Visibility.Visible) return;
        ExitPostFullscreen();
        e.Handled = true;
    }

    private void ApplyLocal()    {
        if (_localApplied || string.IsNullOrWhiteSpace(_vm.VideoLocalPath)) return;
        _localApplied = true;
        Media.Source = new Uri(_vm.VideoLocalPath!, UriKind.Absolute);
        Media.Volume = 0.6;
    }

    private void VideoPlay_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_vm.VideoLocalPath))
        {
            if (_vm.RetryVideoCommand.CanExecute(null)) _vm.RetryVideoCommand.Execute(null);
            return;
        }

        ApplyLocal();
        Media.Play();
        VideoCover.Visibility = Visibility.Collapsed;
        VideoPauseButton.Visibility = Visibility.Collapsed;
        ShowVideoControls();
        SetToggleIcon(true);
        _videoTimer.Start();
    }

    /// <summary>控制栏出现：立即可见、从下方原位滑入，并取消「即将收起」的计时。</summary>
    private void ShowVideoControls()
    {
        _videoHideTimer.Stop();
        VideoControls.Visibility = Visibility.Visible;
        VideoControls.BeginAnimation(OpacityProperty, null);
        VideoControls.BeginAnimation(UIElement.OpacityProperty, null);
        VideoControls.Opacity = 1;
        VideoControlsShift.BeginAnimation(TranslateTransform.YProperty, null);
        VideoControlsShift.Y = 0;
    }

    /// <summary>控制栏收起：先向下滑出并淡出，动画结束后彻底折叠。</summary>
    private void HideVideoControls()
    {
        if (VideoControls.Visibility != Visibility.Visible) return;
        var slide = new System.Windows.Media.Animation.DoubleAnimation(0, 46,
            new Duration(TimeSpan.FromMilliseconds(190)));
        var fade = new System.Windows.Media.Animation.DoubleAnimation(1, 0,
            new Duration(TimeSpan.FromMilliseconds(170)));
        fade.Completed += (_, _) =>
        {
            VideoControls.Visibility = Visibility.Collapsed;
            VideoControls.Opacity = 1;
            VideoControlsShift.BeginAnimation(TranslateTransform.YProperty, null);
            VideoControlsShift.Y = 0;
        };
        VideoControlsShift.BeginAnimation(TranslateTransform.YProperty, slide);
        VideoControls.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    /// <summary>控制栏在播放期间保持可见，鼠标离开 1 秒后自动向下收起。</summary>
    private void VideoHost_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (VideoCover.Visibility == Visibility.Collapsed) ShowVideoControls();
    }

    private void VideoHost_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (VideoCover.Visibility == Visibility.Visible)
        {
            _videoHideTimer.Stop();
            VideoControls.Visibility = Visibility.Collapsed;
        }
        else if (VideoControls.Visibility == Visibility.Visible)
        {
            _videoHideTimer.Stop();
            _videoHideTimer.Start();
        }
        VideoCover.Cursor = null;
        VideoHost.Cursor = null;
    }

    /// <summary>点击视频画面切换播放 / 暂停（按钮、进度条自身的点击不触发）。</summary>
    private void VideoSurface_Click(object sender, MouseButtonEventArgs e)
    {
        if (FindParent<System.Windows.Controls.Primitives.ButtonBase>(e.OriginalSource as DependencyObject) is not null) return;
        if (FindParent<Slider>(e.OriginalSource as DependencyObject) is not null) return;
        ToggleVideoPlayback();
        e.Handled = true;
    }

    private static T? FindParent<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match) return match;
            // 点击可能落在 TextBlock 的 Run（FrameworkContentElement）上，它不是 Visual，
            // 直接交给 VisualTreeHelper 会抛 “Run 不是 Visual 或 Visual3D”。
            if (source is System.Windows.Media.Visual || source is System.Windows.Media.Media3D.Visual3D)
                source = VisualTreeHelper.GetParent(source);
            else if (source is System.Windows.FrameworkContentElement content)
                source = content.Parent;
            else
                source = null;
        }
        return null;
    }

    private void SetToggleIcon(bool playing)
    {
        TogglePlayIcon.Visibility = playing ? Visibility.Collapsed : Visibility.Visible;
        TogglePauseIcon.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleVideoPlayback()
    {
        if (VideoCover.Visibility == Visibility.Visible ||
            (Media.NaturalDuration.HasTimeSpan && Media.Position >= Media.NaturalDuration.TimeSpan))
        {
            VideoPlay_Click(this, new RoutedEventArgs());
            return;
        }

        if (_videoTimer.IsEnabled)
        {
            Media.Pause();
            _videoTimer.Stop();
            SetToggleIcon(false);
        }
        else
        {
            Media.Play();
            _videoTimer.Start();
            SetToggleIcon(true);
        }
    }

    private void VideoPause_Click(object sender, RoutedEventArgs e)
    {
        Media.Pause();
        ShowCover();
    }

    private void VideoToggle_Click(object sender, RoutedEventArgs e) => ToggleVideoPlayback();

    private void UpdateVideoProgress()
    {
        if (_draggingVideo || !Media.NaturalDuration.HasTimeSpan) return;
        _updatingVideoSlider = true;
        var total = Media.NaturalDuration.TimeSpan.TotalSeconds;
        VideoProgress.Maximum = Math.Max(0.01, total);
        VideoProgress.Value = Math.Clamp(Media.Position.TotalSeconds, 0, total);
        VideoTime.Text = $"{Format(Media.Position)} / {Format(Media.NaturalDuration.TimeSpan)}";
        _updatingVideoSlider = false;
    }

    private void VideoProgress_DragStart(object sender, MouseButtonEventArgs e) => _draggingVideo = true;

    private void VideoProgress_DragEnd(object sender, MouseButtonEventArgs e)
    {
        _draggingVideo = false;
        TrySeekVideo();
    }

    private void VideoProgress_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingVideoSlider) return;
        TrySeekVideo();
    }

    private void TrySeekVideo()
    {
        if (!Media.NaturalDuration.HasTimeSpan) return;
        Media.Position = TimeSpan.FromSeconds(Math.Clamp(VideoProgress.Value, 0,
            Media.NaturalDuration.TimeSpan.TotalSeconds));
    }

    private async void VideoDownload_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = await _vm.DownloadVideoAsync();
            _vm.BufferText = "已保存到：" + path;
        }
        catch (Exception ex)
        {
            _vm.BufferText = "下载失败：" + ex.Message;
        }
    }

    private void ShowCover()
    {
        Media.Pause();
        VideoCover.Visibility = Visibility.Visible;
        VideoPauseButton.Visibility = Visibility.Collapsed;
        _videoHideTimer.Stop();
        VideoControls.Visibility = Visibility.Collapsed;
        _videoTimer.Stop();
    }

    // ================= 帖子视频全屏 =================

    private void VideoFullscreen_Click(object sender, RoutedEventArgs e)
    {
        if (Media.Source is null && !string.IsNullOrWhiteSpace(_vm.VideoLocalPath)) ApplyLocal();
        if (Media.Source is null) return;

        var wasPlaying = _videoTimer.IsEnabled;
        var position = Media.Position;
        Media.Pause();
        _videoTimer.Stop();
        _videoHideTimer.Stop();

        PostVideoFullscreen.Visibility = Visibility.Visible;
        FsBar.Visibility = Visibility.Visible;
        FsBar.Opacity = 1;
        FsMedia.Source = Media.Source;
        FsMedia.Volume = Media.Volume;

        // 等 MediaOpened 之后再定位，否则 NaturalDuration 还是空的
        RoutedEventHandler? onOpened = null;
        onOpened = (_, _) =>
        {
            FsMedia.MediaOpened -= onOpened;
            try
            {
                FsMedia.Position = position;
                FsProgress.Maximum = Math.Max(0.01, FsMedia.NaturalDuration.TimeSpan.TotalSeconds);
            }
            catch
            {
                // 忽略定位失败
            }
        };
        FsMedia.MediaOpened += onOpened;

        if (wasPlaying) FsMedia.Play();
        _fsPlaying = wasPlaying;
        SetFsToggleIcon(wasPlaying);
        _fsTimer.Start();
        _fsHideTimer.Stop();
        _fsHideTimer.Start();

        if (Window.GetWindow(this) is MainWindow window) window.EnterVideoFullscreen();
    }

    private void FsExit_Click(object sender, RoutedEventArgs e) => ExitPostFullscreen();

    private void ExitPostFullscreen()
    {
        if (PostVideoFullscreen.Visibility != Visibility.Visible) return;

        var position = TimeSpan.Zero;
        try { position = FsMedia.Position; } catch { /* 忽略 */ }
        var resume = _fsPlaying;

        _fsTimer.Stop();
        _fsHideTimer.Stop();
        FsMedia.Pause();
        PostVideoFullscreen.Visibility = Visibility.Collapsed;
        FsMedia.Source = null;
        _fsPlaying = false;

        if (Media.Source is not null)
        {
            try
            {
                Media.Position = position;
                VideoProgress.Value = Math.Clamp(position.TotalSeconds, 0,
                    Math.Max(0.01, Media.NaturalDuration.HasTimeSpan ? Media.NaturalDuration.TimeSpan.TotalSeconds : 1));
            }
            catch
            {
                // 忽略
            }

            if (resume)
            {
                Media.Play();
                VideoCover.Visibility = Visibility.Collapsed;
                VideoPauseButton.Visibility = Visibility.Collapsed;
                SetToggleIcon(true);
                _videoTimer.Start();
                ShowVideoControls();
            }
        }

        if (Window.GetWindow(this) is MainWindow window && window.IsVideoFullscreen)
            window.ExitVideoFullscreen();
    }

    private void FsMedia_Click(object sender, MouseButtonEventArgs e)
    {
        if (FindParent<System.Windows.Controls.Primitives.ButtonBase>(e.OriginalSource as DependencyObject) is not null) return;
        if (FindParent<Slider>(e.OriginalSource as DependencyObject) is not null) return;
        ToggleFsPlayback();
        if (FsBar.Visibility != Visibility.Visible) ShowFsBar();
        e.Handled = true;
    }

    private void FsToggle_Click(object sender, RoutedEventArgs e) => ToggleFsPlayback();

    private void ToggleFsPlayback()
    {
        if (FsMedia.Source is null) return;
        if (_fsPlaying)
        {
            FsMedia.Pause();
            _fsPlaying = false;
        }
        else
        {
            FsMedia.Play();
            _fsPlaying = true;
        }
        SetFsToggleIcon(_fsPlaying);
    }

    private void SetFsToggleIcon(bool playing)
    {
        FsPlayIcon.Visibility = playing ? Visibility.Collapsed : Visibility.Visible;
        FsPauseIcon.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateFsProgress()
    {
        if (_draggingFs || !FsMedia.NaturalDuration.HasTimeSpan) return;
        var total = FsMedia.NaturalDuration.TimeSpan.TotalSeconds;
        _updatingFsSlider = true;
        FsProgress.Maximum = Math.Max(0.01, total);
        FsProgress.Value = Math.Clamp(FsMedia.Position.TotalSeconds, 0, total);
        FsTime.Text = $"{Format(FsMedia.Position)} / {Format(FsMedia.NaturalDuration.TimeSpan)}";
        _updatingFsSlider = false;
    }

    private void FsProgress_DragStart(object sender, MouseButtonEventArgs e) => _draggingFs = true;

    private void FsProgress_DragEnd(object sender, MouseButtonEventArgs e)
    {
        _draggingFs = false;
        TrySeekFs();
    }

    private void FsProgress_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingFsSlider) return;
        TrySeekFs();
    }

    private void TrySeekFs()
    {
        if (!FsMedia.NaturalDuration.HasTimeSpan) return;
        FsMedia.Position = TimeSpan.FromSeconds(Math.Clamp(FsProgress.Value, 0,
            FsMedia.NaturalDuration.TimeSpan.TotalSeconds));
    }

    private async void FsDownload_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = await _vm.DownloadVideoAsync();
            _vm.BufferText = "已保存到：" + path;
        }
        catch (Exception ex)
        {
            _vm.BufferText = "下载失败：" + ex.Message;
        }
    }

    private void FsBar_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _fsHideTimer.Stop();
        ShowFsBar();
    }

    private void FsBar_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_fsPlaying) return;
        _fsHideTimer.Stop();
        _fsHideTimer.Start();
    }

    private void ShowFsBar()
    {
        _fsBarHiding = false;
        FsBar.Visibility = Visibility.Visible;
        FsBar.BeginAnimation(UIElement.OpacityProperty, null);
        FsBar.Opacity = 1;
    }

    private void HideFsBar()
    {
        if (FsBar.Visibility != Visibility.Visible) return;
        _fsBarHiding = true;
        var fade = new System.Windows.Media.Animation.DoubleAnimation(1, 0,
            new Duration(TimeSpan.FromMilliseconds(180)));
        fade.Completed += (_, _) =>
        {
            if (!_fsBarHiding) return;
            FsBar.Visibility = Visibility.Collapsed;
            FsBar.Opacity = 1;
        };
        FsBar.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    /// <summary>正文内嵌视频：在软件内播放，带可拖动进度条。</summary>
    private void InlineVideo_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string url } || string.IsNullOrWhiteSpace(url)) return;
        try
        {
            VideoOverlay.Visibility = Visibility.Visible;
            InlineMedia.Source = new Uri(url, UriKind.Absolute);
            InlineMedia.Volume = 0.7;
            InlineMedia.Play();
            _inlinePlaying = true;
            InlineToggleButton.Content = "❚❚";
            _inlineTimer.Start();
        }
        catch
        {
            _vm.BufferText = "视频打开失败";
        }
    }

    private void InlineToggle_Click(object sender, RoutedEventArgs e) => ToggleInlineMedia();

    private void InlineMedia_Click(object sender, MouseButtonEventArgs e) => ToggleInlineMedia();

    private void InlineMedia_MediaEnded(object sender, RoutedEventArgs e)
    {
        _inlinePlaying = false;
        InlineToggleButton.Content = "▶";
    }

    private void ToggleInlineMedia()
    {
        if (InlineMedia.Source is null) return;
        if (_inlinePlaying)
        {
            InlineMedia.Pause();
            _inlinePlaying = false;
            InlineToggleButton.Content = "▶";
        }
        else
        {
            InlineMedia.Play();
            _inlinePlaying = true;
            InlineToggleButton.Content = "❚❚";
        }
    }

    private void InlineProgress_DragStart(object sender, MouseButtonEventArgs e) => _draggingInline = true;

    private void InlineProgress_DragEnd(object sender, MouseButtonEventArgs e)
    {
        _draggingInline = false;
        TrySeekInline();
    }

    private void InlineProgress_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingInlineSlider) return;
        TrySeekInline();
    }

    private void TrySeekInline()
    {
        try
        {
            if (!InlineMedia.NaturalDuration.HasTimeSpan) return;
            InlineMedia.Position = TimeSpan.FromSeconds(Math.Clamp(InlineProgress.Value, 0,
                InlineMedia.NaturalDuration.TimeSpan.TotalSeconds));
            InlineTime.Text = $"{Format(InlineMedia.Position)} / {Format(InlineMedia.NaturalDuration.TimeSpan)}";
        }
        catch
        {
            // 拖动时视频尚未打开
        }
    }

    private void UpdateInlineProgress()
    {
        try
        {
            if (!InlineMedia.NaturalDuration.HasTimeSpan) return;
            var duration = InlineMedia.NaturalDuration.TimeSpan.TotalSeconds;
            if (!_draggingInline)
            {
                _updatingInlineSlider = true;
                InlineProgress.Maximum = Math.Max(1, duration);
                InlineProgress.Value = Math.Clamp(InlineMedia.Position.TotalSeconds, 0, InlineProgress.Maximum);
                _updatingInlineSlider = false;
            }

            InlineTime.Text = $"{Format(InlineMedia.Position)} / {Format(TimeSpan.FromSeconds(duration))}";
        }
        catch
        {
            // 忽略
        }
    }

    private void CloseInlineVideo_Click(object sender, RoutedEventArgs e)
    {
        _inlineTimer.Stop();
        InlineMedia.Pause();
        _inlinePlaying = false;
        InlineToggleButton.Content = "▶";
        InlineMedia.Source = null;
        VideoOverlay.Visibility = Visibility.Collapsed;
    }

    private static string Format(TimeSpan value)
        => $"{(int)value.TotalMinutes:00}:{value.Seconds:00}";

    /// <summary>点击正文图片，用应用内灯箱放大查看。</summary>
    private void InlineImage_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border { Tag: string url } || string.IsNullOrWhiteSpace(url)) return;
        _lightboxIndex = _vm.Images.IndexOf(url);
        ShowLightboxImage(url);
        ImageLightbox.Visibility = Visibility.Visible;
        e.Handled = true;
    }

    private void ShowLightboxImage(string url)
    {
        _lightboxUrl = url;
        LightboxImage.Source = new System.Windows.Media.Imaging.BitmapImage(new Uri(url, UriKind.Absolute));
        LightboxScale.ScaleX = LightboxScale.ScaleY = 1;
        LightboxTranslate.X = LightboxTranslate.Y = 0;
        LightboxStatus.Text = string.Empty;
        var count = _vm.Images.Count;
        LightboxCounter.Text = count > 1 ? $"{_lightboxIndex + 1} / {count}" : string.Empty;
        LightboxPrevButton.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
        LightboxNextButton.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LightboxPrev_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Images.Count == 0) return;
        _lightboxIndex = (_lightboxIndex - 1 + _vm.Images.Count) % _vm.Images.Count;
        ShowLightboxImage(_vm.Images[_lightboxIndex]);
    }

    private void LightboxNext_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Images.Count == 0) return;
        _lightboxIndex = (_lightboxIndex + 1) % _vm.Images.Count;
        ShowLightboxImage(_vm.Images[_lightboxIndex]);
    }

    private async void LightboxDownload_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lightboxUrl)) return;
        try
        {
            var directory = DownloadService.ResolveDirectory(App.SettingsService.Current);
            var path = await DownloadService.DownloadAsync(_lightboxUrl, directory, _vm.Title,
                DownloadService.GuessImageExtension(_lightboxUrl));
            LightboxStatus.Text = "已保存到：" + path;
        }
        catch (Exception ex)
        {
            LightboxStatus.Text = "下载失败：" + ex.Message;
        }
    }

    /// <summary>灯箱左键拖动：按住图片平移，不依赖滚动条。</summary>
    private void Lightbox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ImageLightbox.Visibility != Visibility.Visible) return;
        _lightboxPanning = true;
        _lightboxLastPoint = e.GetPosition(LightboxScroll);
        LightboxScroll.CaptureMouse();
        LightboxScroll.Cursor = System.Windows.Input.Cursors.SizeAll;
        e.Handled = true;
    }

    private void Lightbox_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_lightboxPanning || e.LeftButton != MouseButtonState.Pressed) return;
        var point = e.GetPosition(LightboxScroll);
        LightboxTranslate.X += point.X - _lightboxLastPoint.X;
        LightboxTranslate.Y += point.Y - _lightboxLastPoint.Y;
        _lightboxLastPoint = point;
        e.Handled = true;
    }

    private void Lightbox_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_lightboxPanning) return;
        _lightboxPanning = false;
        LightboxScroll.ReleaseMouseCapture();
        LightboxScroll.Cursor = System.Windows.Input.Cursors.Hand;
        e.Handled = true;
    }

    /// <summary>评论内回复框出现时自动聚焦。</summary>
    private void InlineReplyBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is System.Windows.Controls.TextBox box && box.IsVisible)
            Dispatcher.BeginInvoke(new Action(() => box.Focus()), DispatcherPriority.Input);
    }

    /// <summary>灯箱滚轮缩放（0.5×–6×），放大后可拖动滚动查看。</summary>
    private void Lightbox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var factor = e.Delta > 0 ? 1.12 : 1 / 1.12;
        var scale = Math.Clamp(LightboxScale.ScaleX * factor, 0.5, 6);
        LightboxScale.ScaleX = scale;
        LightboxScale.ScaleY = scale;
        e.Handled = true;
    }

    private void CloseImageLightbox_Click(object sender, MouseButtonEventArgs e)
    {
        ImageLightbox.Visibility = Visibility.Collapsed;
        LightboxImage.Source = null;
    }

    private void FloatingRefresh_Click(object sender, RoutedEventArgs e)
    {
        BodyScroll.ScrollToTop();
        _vm.ReloadCommand.Execute(null);
    }

    private void CloseImageLightbox_Click(object sender, RoutedEventArgs e)
    {
        ImageLightbox.Visibility = Visibility.Collapsed;
        LightboxImage.Source = null;
    }

    private void BackToTop_Click(object sender, RoutedEventArgs e) => BodyScroll.ScrollToTop();

    private void GoComments_Click(object sender, RoutedEventArgs e) => ScrollToComments();

    /// <summary>开发期截图用：滚到评论区。</summary>
    public void ScrollToComments()
    {
        BodyScroll.UpdateLayout();
        var y = CommentSection.TransformToAncestor(BodyScroll).Transform(new Point(0, 0)).Y;
        BodyScroll.ScrollToVerticalOffset(Math.Max(0, BodyScroll.VerticalOffset + y - 104));
    }

    /// <summary>开发期截图用：把评论输入框滚到顶部，检查多行输入是否完整可见。</summary>
    public void ScrollToCommentBox()
    {
        var offset = CommentComposer.TransformToAncestor(BodyScroll).Transform(new Point(0, 0)).Y
                     + BodyScroll.VerticalOffset;
        BodyScroll.ScrollToVerticalOffset(Math.Max(0, offset - 24));
    }
}
