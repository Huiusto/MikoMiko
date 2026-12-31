using System.Windows;

namespace MikoMiko.Controls;

/// <summary>
/// 骨架屏占位块：一个圆角矩形 + 轻微呼吸动画，用来在异步加载时先占住空间，
/// 加载完成后由页面切换为真实内容，避免出现「转圈 → 空白 → 内容」的跳变。
/// 用法：&lt;controls:Skeleton Height="14" Width="120" CornerRadius="4" /&gt;
/// 颜色取主题中性色（浅色 #EEF1F4 / 深色 #222427），跟随 Palette 切换。
/// </summary>
public sealed class Skeleton : System.Windows.Controls.Control
{
    static Skeleton()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(Skeleton), new FrameworkPropertyMetadata(typeof(Skeleton)));
    }

    public static readonly DependencyProperty CornerRadiusProperty =
        DependencyProperty.Register(nameof(CornerRadius), typeof(CornerRadius), typeof(Skeleton),
            new FrameworkPropertyMetadata(new CornerRadius(6)));

    /// <summary>圆角半径，默认 6。头像类占位给 999 之类的值即成正圆。</summary>
    public CornerRadius CornerRadius
    {
        get => (CornerRadius)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public static readonly DependencyProperty PulseProperty =
        DependencyProperty.Register(nameof(Pulse), typeof(bool), typeof(Skeleton),
            new FrameworkPropertyMetadata(true));

    /// <summary>是否呼吸。静态骨架（例如一次铺很多块）可关掉，减少动画开销。</summary>
    public bool Pulse
    {
        get => (bool)GetValue(PulseProperty);
        set => SetValue(PulseProperty, value);
    }

    public static readonly DependencyProperty WidthRatioProperty =
        DependencyProperty.Register(nameof(WidthRatio), typeof(double), typeof(Skeleton),
            new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.None, OnWidthRatioChanged));

    /// <summary>
    /// 按父容器宽度的比例决定骨架宽度（0~1）。WPF 的长度不接受「60%」这种字符串，
    /// 想表达「占父宽 60%」时用这个属性，例如 WidthRatio="0.6"。0 表示不启用。
    /// </summary>
    public double WidthRatio
    {
        get => (double)GetValue(WidthRatioProperty);
        set => SetValue(WidthRatioProperty, value);
    }

    private static void OnWidthRatioChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Skeleton skeleton) return;
        skeleton.ApplyWidthRatio();
        if (skeleton.IsLoaded)
        {
            if (skeleton.Parent is System.Windows.FrameworkElement parent)
            {
                parent.SizeChanged -= skeleton.OnRatioParentSizeChanged;
                parent.SizeChanged += skeleton.OnRatioParentSizeChanged;
            }
        }
    }

    protected override void OnRenderSizeChanged(System.Windows.SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (WidthRatio <= 0) return;
        if (Parent is System.Windows.FrameworkElement parent)
        {
            parent.SizeChanged -= OnRatioParentSizeChanged;
            parent.SizeChanged += OnRatioParentSizeChanged;
        }
        ApplyWidthRatio();
    }

    private void OnRatioParentSizeChanged(object sender, System.Windows.SizeChangedEventArgs e) => ApplyWidthRatio();

    private void ApplyWidthRatio()
    {
        if (WidthRatio <= 0) return;
        if (Parent is not System.Windows.FrameworkElement parent) return;
        var available = parent.ActualWidth;
        if (double.IsNaN(available) || available <= 0) return;
        Width = Math.Round(available * Math.Clamp(WidthRatio, 0.01, 1));
    }
}
