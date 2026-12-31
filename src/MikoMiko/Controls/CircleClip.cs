using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MikoMiko.Controls;

/// <summary>把 <see cref="Image"/> 裁成圆形（正圆头像 / 抽卡图标用），随尺寸变化自动更新。</summary>
public static class CircleClip
{
    public static readonly DependencyProperty OnProperty = DependencyProperty.RegisterAttached(
        "On", typeof(bool), typeof(CircleClip), new PropertyMetadata(false, OnChanged));

    public static void SetOn(DependencyObject element, bool value) => element.SetValue(OnProperty, value);

    public static bool GetOn(DependencyObject element) => (bool)element.GetValue(OnProperty);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;
        element.SizeChanged -= Element_SizeChanged;
        if (e.NewValue is true)
        {
            element.SizeChanged += Element_SizeChanged;
            Apply(element);
        }
        else
        {
            element.Clip = null;
        }
    }

    private static void Element_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is FrameworkElement element) Apply(element);
    }

    private static void Apply(FrameworkElement element)
    {
        var width = element.ActualWidth;
        var height = element.ActualHeight;
        if (width <= 0 || height <= 0) return;

        var radius = Math.Min(width, height) / 2;
        element.Clip = new EllipseGeometry(new Point(width / 2, height / 2), radius, radius);
    }
}
