using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Orientation = System.Windows.Controls.Orientation;
using Brushes = System.Windows.Media.Brushes;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace MikoMiko.Controls;

/// <summary>图标配色与字形映射（模态弹窗与轻提示共用）。</summary>
internal static class MikoIconPalette
{
    public static (Brush Badge, string Glyph) Get(MikoIcon icon)
    {
        Color color;
        string glyph;
        switch (icon)
        {
            case MikoIcon.Success:
                color = Color.FromRgb(0x39, 0xB8, 0x6A);
                glyph = "✓";
                break;
            case MikoIcon.Warning:
                color = Color.FromRgb(0xFF, 0x7A, 0x45);
                glyph = "!";
                break;
            case MikoIcon.Error:
                color = Color.FromRgb(0xF2, 0x55, 0x5A);
                glyph = "×";
                break;
            case MikoIcon.Question:
                color = Color.FromRgb(0x4E, 0xA4, 0xDD);
                glyph = "?";
                break;
            default:
                color = Color.FromRgb(0x4E, 0xA4, 0xDD);
                glyph = "i";
                break;
        }
        return (new SolidColorBrush(color), glyph);
    }
}

/// <summary>
/// 非模态轻提示窗口：独立顶层窗口、Owner 主窗、IsHitTestVisible=False（不拦截点击/滚动/播放）、
/// Topmost 置顶于窗口顶部、不挡主要操作区；约 2.6 秒自动淡出关闭。
/// 独立顶层窗口是为了盖在启动页 WebView2/D3D 合成层之上；窗内 WPF 覆盖层无法压住该合成层。
/// </summary>
internal sealed class MikoToastWindow : Window
{
    private readonly DispatcherTimer _timer;

    /// <summary>这条提示的文案：同一句提示正在显示时不再重复弹一条。</summary>
    public string Message { get; }

    /// <summary>这条提示的图标等级。</summary>
    public MikoIcon Icon { get; }

    public MikoToastWindow(string message, MikoIcon icon, int topOffset)
    {
        Message = message;
        Icon = icon;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        IsHitTestVisible = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SizeToContent = SizeToContent.WidthAndHeight;
        Opacity = 0;

        var bubble = BuildBubble(message, icon);
        Content = bubble;

        // 定位到 Owner 窗口顶部居中，多条纵向堆叠。
        Loaded += (_, _) => PositionTopCenter(topOffset);

        var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };
        BeginAnimation(OpacityProperty, fadeIn);

        var dwell = System.Environment.GetEnvironmentVariable("MIKOMIKO_PROBE") != null
            ? TimeSpan.FromSeconds(12.0)
            : TimeSpan.FromSeconds(2.6);
        _timer = new DispatcherTimer { Interval = dwell };
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
            };
            fadeOut.Completed += (_, _) => { try { Close(); } catch { } };
            BeginAnimation(OpacityProperty, fadeOut);
        };
        _timer.Start();
    }

    private void PositionTopCenter(int topOffset)
    {
        var o = Owner;
        if (o is null) return;
        var ownerLeft = o.Left;
        var ownerTop = o.Top;
        var ownerW = o.ActualWidth > 0 ? o.ActualWidth : o.Width;
        var ownerH = o.ActualHeight > 0 ? o.ActualHeight : o.Height;
        var left = ownerLeft + (ownerW - ActualWidth) / 2;
        var top = ownerTop + 24 + topOffset;
        Left = left;
        Top = top;
    }

    private Border BuildBubble(string message, MikoIcon icon)
    {
        var (badge, glyph) = MikoIconPalette.Get(icon);

        var badgeBorder = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            Background = badge,
            Margin = new Thickness(0, 1, 0, 0),
            Child = new TextBlock
            {
                Text = glyph,
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };

        var text = new TextBlock
        {
            Text = message ?? string.Empty,
            Foreground = ThemeBrush("Brush.TextPrimary", Color.FromRgb(0x1F, 0x2A, 0x33)),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 520,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
        };

        var inner = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        inner.Children.Add(badgeBorder);
        inner.Children.Add(text);

        return new Border
        {
            Background = ThemeBrush("Brush.Card", Color.FromRgb(0xF2, 0xFF, 0xFF)),
            BorderBrush = ThemeBrush("Brush.Border", Color.FromRgb(0xDC, 0xEC, 0xF7)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16, 9, 16, 9),
            Effect = new DropShadowEffect
            {
                Color = Color.FromRgb(0x1B, 0x6F, 0xA3),
                Opacity = 0.18,
                BlurRadius = 14,
                ShadowDepth = 2,
                Direction = 270,
            },
            Child = inner,
        };
    }

    /// <summary>1.1.20：轻提示跟随当前浅色 / 深色主题取色，深色下不再是浅色卡片。</summary>
    private static Brush ThemeBrush(string key, Color fallback)
    {
        if (Application.Current?.TryFindResource(key) is Brush brush) return brush;
        return new SolidColorBrush(fallback);
    }
}
