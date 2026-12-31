using MikoMiko.ViewModels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MikoMiko.Views;

public partial class SettingsView : UserControl
{
    public SettingsView(SettingsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    /// <summary>右侧目录按钮：平滑滚动到对应设置卡片。</summary>
    private void Section_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement button && button.Tag is string key)
        {
            if (DataContext is SettingsViewModel vm) vm.SelectSectionByKey(key);
            ScrollToSection(key);
        }
    }

    /// <summary>点击抽屉遮罩层（弹窗外任意位置）自动关闭更新日志。</summary>
    private void ChangelogOverlay_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, ChangelogOverlay) && DataContext is SettingsViewModel vm)
            vm.CloseChangelog();
    }
    /// <summary>开发期截图辅助：把「应用维护」里的卸载就地确认条滚到视口内。</summary>
    public void RevealUninstallConfirm()
    {
        ScrollToSection("Maintain");
        UpdateLayout();
        if (UninstallConfirmBar is null) return;
        try
        {
            var offset = UninstallConfirmBar.TransformToAncestor(ScrollHost).Transform(new Point(0, 0)).Y
                         + ScrollHost.VerticalOffset;
            ScrollHost.ScrollToVerticalOffset(Math.Max(0, offset - 120));
            UpdateLayout();
        }
        catch
        {
            // 布局还没就绪时忽略，交给下一次 UpdateLayout。
        }
    }

    public void ScrollToSection(string key)
    {
        foreach (var child in SectionsPanel.Children)
        {
            if (child is not FrameworkElement element || element.Tag is not string tag) continue;
            if (tag != key) continue;

            var offset = element.TransformToAncestor(ScrollHost).Transform(new Point(0, 0)).Y + ScrollHost.VerticalOffset;
            ScrollHost.ScrollToVerticalOffset(Math.Max(0, offset - 8));
            return;
        }
    }
}
