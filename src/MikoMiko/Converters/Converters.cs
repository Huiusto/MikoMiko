using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace MikoMiko.Converters;

/// <summary>药丸按钮：把控件高度的一半换算成圆角半径，让左右两端始终是正半圆。</summary>
public sealed class HalfHeightToCornerRadiusConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var height = value is double d && !double.IsNaN(d) && d > 0 ? d : 0;
        if (parameter is string text && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var factor))
            height *= factor;
        return new CornerRadius(height / 2);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>true → Collapsed，false → Visible。</summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is Visibility.Collapsed;
}

/// <summary>bool 取反（用于 IsEnabled 等布尔属性）。</summary>
public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is not true;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is not true;
}

/// <summary>字符串为空 → Visible。</summary>
public sealed class EmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => string.IsNullOrWhiteSpace(value as string) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>字符串非空 → Visible。</summary>
public sealed class NotEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => string.IsNullOrWhiteSpace(value as string) ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>值与参数相同 → Visible。</summary>
public sealed class StringEqualsToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => string.Equals(value as string, parameter as string, StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible
            : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>数字 &gt; 0 → Visible。</summary>
public sealed class CountToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is int i && i > 0 ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>数字为 0（或空集合）→ Visible，用于「暂无数据」提示。</summary>
public sealed class ZeroToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is int i && i == 0 ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// 角色主题色 → 角色详情页横屏立绘面板的深色渐变底：
/// 深色主题用「主题色压暗 → 近黑」，浅色主题用「主题色提亮 → 近白」，保证两种主题都协调。
/// </summary>
public sealed class AccentBackdropConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var accent = Parse(value as string) ?? Color.FromRgb(0x4E, 0xA4, 0xDD);
        var dark = Services.ThemeService.IsDark;
        var top = dark ? Mix(accent, Colors.Black, 0.46) : Mix(accent, Colors.White, 0.72);
        var bottom = dark ? Color.FromRgb(0x0E, 0x0C, 0x10) : Mix(accent, Colors.White, 0.94);

        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0.12, 0),
            EndPoint = new Point(0.88, 1),
        };
        brush.GradientStops.Add(new GradientStop(top, 0));
        brush.GradientStops.Add(new GradientStop(bottom, 1));
        brush.Freeze();
        return brush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();

    private static Color? Parse(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        try
        {
            return (Color)System.Windows.Media.ColorConverter.ConvertFromString(hex.StartsWith('#') ? hex : "#" + hex);
        }
        catch
        {
            return null;
        }
    }

    internal static Color Mix(Color a, Color b, double ratio)
    {
        var r = (byte)Math.Round(a.R + (b.R - a.R) * ratio);
        var g = (byte)Math.Round(a.G + (b.G - a.G) * ratio);
        var bl = (byte)Math.Round(a.B + (b.B - a.B) * ratio);
        return Color.FromRgb(r, g, bl);
    }
}

/// <summary>角色详情页立绘面板上的正文颜色：深色主题白字、浅色主题深字。</summary>
public sealed class HeroInkConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var dark = Services.ThemeService.IsDark;
        var dim = string.Equals(parameter as string, "dim", StringComparison.OrdinalIgnoreCase);
        if (dim)
            return new SolidColorBrush(dark ? Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xC0, 0x1A, 0x1C, 0x20));

        return new SolidColorBrush(dark ? Colors.White : Color.FromRgb(0x14, 0x16, 0x1A));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>立绘面板内的卡片底色：深色主题半透明白，浅色主题更实的白，保证两种主题都读得清。</summary>
public sealed class HeroCardConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var dark = Services.ThemeService.IsDark;
        return new SolidColorBrush(dark
            ? Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0xC4, 0xFF, 0xFF, 0xFF));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>角色主题色 → 立绘面板内的半透明强调块（命座圆点、标签底色）。</summary>
public sealed class AccentChipConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var accent = Parse(value as string) ?? Color.FromRgb(0x4E, 0xA4, 0xDD);
        var ratio = Services.ThemeService.IsDark ? 0.72 : 0.86;
        var c = AccentBackdropConverter.Mix(accent, Services.ThemeService.IsDark ? Colors.Black : Colors.White, ratio);
        return new SolidColorBrush(Color.FromArgb(Services.ThemeService.IsDark ? (byte)0x66 : (byte)0x44, c.R, c.G, c.B));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();

    private static Color? Parse(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        try
        {
            return (Color)System.Windows.Media.ColorConverter.ConvertFromString(hex.StartsWith('#') ? hex : "#" + hex);
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// bool（HasDetailRightPanel，即右侧武器/圣遗物栏是否有内容）→ Grid.ColumnSpan：
/// 有内容时中间栏只占 1 列，没有内容时中间栏吃满 2 列。
/// 注意绑定的是「有右栏」这个正向布尔，所以 true→1、false→2。
/// </summary>
public sealed class BoolToColumnSpanConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? 1 : 2;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>bool → GridLength：true 时给默认宽度（parameter 可覆盖），false 时 0，用于隐藏空列且不占位。</summary>
public sealed class BoolToGridLengthConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not true) return new GridLength(0);
        var raw = parameter as string;
        return double.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var w)
            ? new GridLength(w)
            : new GridLength(1, GridUnitType.Star);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// 规则提示条可见性：MultiBinding 传入 [bool isOk, string message]；
/// parameter="bad" 时仅「失败且非空」可见，parameter="good" 时仅「通过且非空」可见。
/// </summary>
public sealed class BarVisibilityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is not bool ok || values[1] is not string msg)
            return Visibility.Collapsed;
        if (string.IsNullOrWhiteSpace(msg)) return Visibility.Collapsed;
        var wantBad = string.Equals(parameter as string, "bad", StringComparison.OrdinalIgnoreCase);
        return wantBad != ok ? Visibility.Visible : Visibility.Collapsed;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
