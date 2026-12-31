using System.Collections.Generic;
using System.Linq;
using System.Windows;
using MikoMiko.Controls;

namespace MikoMiko.Services;

/// <summary>
/// 全软件统一弹窗服务：替代散落各处的 <see cref="System.Windows.MessageBox"/>。
/// 分级原则：
/// · 纯信息/轻提醒（成功、失败、请先登录、网络错误等无需决策）→ 非模态浮层轻提示，不拦截点击，约 2.6 秒自动淡出；
/// · 确认/输入类（卸载确认、三态选择等）→ 模态弹窗（浅蓝白底、不压暗页面），主/次按钮 + 右上角 ✕；
///   0.1.99 起确认类一律禁用「点空白处 / Esc 关闭」，只能点「取消」等次按钮或右上角 ✕。
/// 线程安全（非 UI 线程调用自动切回 UI 线程）。
/// </summary>
public static class DialogService
{
    private static readonly List<MikoToastWindow> _toasts = new();

    // ---------------- 纯提示（非模态、自动淡出） ----------------

    /// <summary>信息提示，蓝色图标，非模态自动关闭。</summary>
    public static void ShowInfo(string message, string title = "提示", Window? owner = null)
        => ShowNotice(MikoIcon.Info, message, owner);

    /// <summary>成功提示，绿色图标，非模态自动关闭。</summary>
    public static void ShowSuccess(string message, string title = "提示", Window? owner = null)
        => ShowNotice(MikoIcon.Success, message, owner);

    /// <summary>警告提示，橙色图标，非模态自动关闭。</summary>
    public static void ShowWarning(string message, string title = "提示", Window? owner = null)
        => ShowNotice(MikoIcon.Warning, message, owner);

    /// <summary>错误提示，红色图标，非模态自动关闭。</summary>
    public static void ShowError(string message, string title = "错误", Window? owner = null)
        => ShowNotice(MikoIcon.Error, message, owner);

    // ---------------- 确认（模态弹窗） ----------------

    /// <summary>
    /// 确认弹窗：返回 <see langword="true"/> 表示点了主按钮（确认），
    /// 次按钮 / ✕ 返回 <see langword="false"/>（点空白处与 Esc 不关闭）。
    /// </summary>
    public static bool Confirm(string title, string message,
        string primaryText = "确定", string secondaryText = "取消",
        MikoIcon icon = MikoIcon.Warning, Window? owner = null, bool allowDrag = true)
        => ShowModal(icon, title, message, primaryText, secondaryText, owner, allowDrag) == MikoChoice.Primary;

    /// <summary>
    /// 三选一弹窗：主按钮 / 次按钮 / 关闭（✕ = <see cref="MikoChoice.Cancel"/>；点空白处与 Esc 不关闭）。
    /// </summary>
    public static MikoChoice Ask(string title, string message,
        string primaryText, string secondaryText, string cancelText,
        MikoIcon icon = MikoIcon.Question, Window? owner = null)
    {
        _ = cancelText;
        return ShowModal(icon, title, message, primaryText, secondaryText, owner);
    }

    // ---------------- 内部实现 ----------------

    private static void ShowNotice(MikoIcon icon, string message, Window? owner)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            ShowNoticeCore(icon, message, owner);
            return;
        }
        dispatcher.Invoke(() => ShowNoticeCore(icon, message, owner));
    }

    private static void ShowNoticeCore(MikoIcon icon, string message, Window? owner)
    {
        // 1.2.30：同一句提示正在显示时不再叠一条 —— 用户连续点多少次都只看到一个。
        if (_toasts.Any(t => string.Equals(t.Message, message, System.StringComparison.Ordinal) && t.Icon == icon))
        {
            return;
        }

        owner ??= ResolveOwner();
        // 独立非模态顶层窗口：不拦截点击、Topmost 置顶、约 2.6 秒自动淡出；多条纵向堆叠。
        var toast = new MikoToastWindow(message, icon, _toasts.Count * 54);
        _toasts.Add(toast);
        toast.Closed += (_, _) => _toasts.Remove(toast);
        if (owner is not null && owner.IsVisible) toast.Owner = owner;
        toast.Show();
    }

    private static MikoChoice ShowModal(MikoIcon icon, string title, string message,
        string primaryText, string? secondaryText, Window? owner, bool allowDrag = true)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            return ShowModalCore(icon, title, message, primaryText, secondaryText, owner, allowDrag);
        }
        return dispatcher.Invoke(() => ShowModalCore(icon, title, message, primaryText, secondaryText, owner, allowDrag));
    }

    private static MikoChoice ShowModalCore(MikoIcon icon, string title, string message,
        string primaryText, string? secondaryText, Window? owner, bool allowDrag = true)
    {
        owner ??= ResolveOwner();
        var dialog = MikoMessageDialog.Create(icon, title, message, primaryText, secondaryText, owner, allowDrag);
        dialog.ShowDialog();
        return dialog.Result;
    }

    private static Window? ResolveOwner() =>
        Application.Current?.Windows.OfType<Window>()
            .FirstOrDefault(w => w.IsActive)
        ?? Application.Current?.MainWindow;
}
