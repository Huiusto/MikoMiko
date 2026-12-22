using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace MikoMiko.Controls;

/// <summary>弹窗结果：主按钮 / 次按钮 / 关闭（✕、Esc、点遮罩）。</summary>
public enum MikoChoice
{
    Primary,
    Secondary,
    Cancel,
}

/// <summary>弹窗图标类型：决定左侧徽章配色与字形。</summary>
public enum MikoIcon
{
    Info,
    Success,
    Warning,
    Error,
    Question,
}

/// <summary>
/// MikoMiko 全软件统一消息弹窗：浅蓝白主题、#4EA4DD 主色、白色圆角卡片、
/// 标题栏 + 右上角 ✕、主/次按钮统一，支持 Esc 与点遮罩关闭。
/// 由 <see cref="Services.DialogService"/> 统一对外调用，不在调用点直接 new。
/// </summary>
public partial class MikoMessageDialog : Window
{
    private readonly string? _secondaryText;
    private readonly bool _allowDrag;
    private bool _closed;

    /// <summary>用户最终选择；关闭时默认按取消处理（纯提示弹窗除外）。</summary>
    public MikoChoice Result { get; private set; } = MikoChoice.Cancel;

    private MikoMessageDialog(MikoIcon icon, string title, string message,
        string primaryText, string? secondaryText, bool allowDrag)
    {
        InitializeComponent();
        _secondaryText = secondaryText;
        _allowDrag = allowDrag;

        TitleText.Text = string.IsNullOrWhiteSpace(title) ? "提示" : title;
        MessageText.Text = message ?? string.Empty;
        PrimaryButton.Content = primaryText;

        if (!string.IsNullOrWhiteSpace(secondaryText))
        {
            SecondaryButton.Content = secondaryText;
            SecondaryButton.Visibility = Visibility.Visible;
        }

        ApplyIcon(icon);
        Loaded += OnLoaded;
    }

    internal static MikoMessageDialog Create(MikoIcon icon, string title, string message,
        string primaryText, string? secondaryText, Window? owner, bool allowDrag = true)
    {
        var dialog = new MikoMessageDialog(icon, title, message, primaryText, secondaryText, allowDrag);
        if (owner is not null && owner.IsVisible)
        {
            dialog.Owner = owner;
            dialog.Width = owner.ActualWidth;
            dialog.Height = owner.ActualHeight;
            dialog.Card.MaxHeight = Math.Max(320, owner.ActualHeight - 80);
        }
        else
        {
            var area = SystemParameters.WorkArea;
            dialog.Width = area.Width;
            dialog.Height = area.Height;
            dialog.Card.MaxHeight = Math.Max(320, area.Height - 80);
        }
        return dialog;
    }

    private void ApplyIcon(MikoIcon icon)
    {
        Color badge;
        string glyph;
        switch (icon)
        {
            case MikoIcon.Success:
                badge = Color.FromRgb(0x39, 0xB8, 0x6A);
                glyph = "✓";
                break;
            case MikoIcon.Warning:
                badge = Color.FromRgb(0xFF, 0x7A, 0x45);
                glyph = "!";
                break;
            case MikoIcon.Error:
                badge = Color.FromRgb(0xF2, 0x55, 0x5A);
                glyph = "×";
                break;
            case MikoIcon.Question:
                badge = Color.FromRgb(0x4E, 0xA4, 0xDD);
                glyph = "?";
                break;
            default:
                badge = Color.FromRgb(0x4E, 0xA4, 0xDD);
                glyph = "i";
                break;
        }

        var brush = new SolidColorBrush(badge);
        IconBadge.Background = brush;
        BodyIcon.Background = brush;
        IconGlyph.Text = glyph;
        BodyGlyph.Text = glyph;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 纯提示弹窗没有次按钮：焦点直接给主按钮，回车即可关闭。
        if (SecondaryButton.Visibility != Visibility.Visible)
        {
            PrimaryButton.Focus();
        }
        else
        {
            SecondaryButton.Focus();
        }
    }

    private void OnPrimaryClick(object sender, RoutedEventArgs e) => CloseWith(MikoChoice.Primary);

    private void OnSecondaryClick(object sender, RoutedEventArgs e) => CloseWith(MikoChoice.Secondary);

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseWith(DefaultDismiss());

    private void OnMaskClick(object sender, MouseButtonEventArgs e)
    {
        // 确认类点遮罩 = 取消；纯提示类点遮罩直接关闭。
        if (e.OriginalSource == Mask) CloseWith(DefaultDismiss());
    }

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseWith(DefaultDismiss());
        }
    }

    private void OnTitleBarDrag(object sender, MouseButtonEventArgs e)
    {
        // 部分弹窗（如「卸载应用」确认）明确要求不可拖动：直接忽略标题栏按下事件。
        if (!_allowDrag) return;
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    /// <summary>无次按钮的纯提示弹窗，关闭视为主按钮确认；确认类关闭视为取消。</summary>
    private MikoChoice DefaultDismiss() =>
        string.IsNullOrWhiteSpace(_secondaryText) ? MikoChoice.Primary : MikoChoice.Cancel;

    private void CloseWith(MikoChoice choice)
    {
        if (_closed) return;
        _closed = true;
        Result = choice;
        try { Close(); } catch { }
    }
}
