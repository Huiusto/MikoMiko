using System.Windows.Controls;
using System.Windows.Input;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace MikoMiko.Controls;

/// <summary>「手机没有米游社？」提示：iPhone下载 / Android下载 两个按钮，鼠标悬浮时在按钮下方浮出对应二维码。</summary>
public partial class MiyousheDownloadHint : UserControl
{
    public MiyousheDownloadHint()
    {
        InitializeComponent();
        Unloaded += (_, _) =>
        {
            PopIphone.IsOpen = false;
            PopAndroid.IsOpen = false;
        };
    }

    private void Iphone_MouseEnter(object sender, MouseEventArgs e)
    {
        PopAndroid.IsOpen = false;
        PopIphone.IsOpen = true;
    }

    private void Iphone_MouseLeave(object sender, MouseEventArgs e) => PopIphone.IsOpen = false;

    private void Android_MouseEnter(object sender, MouseEventArgs e)
    {
        PopIphone.IsOpen = false;
        PopAndroid.IsOpen = true;
    }

    private void Android_MouseLeave(object sender, MouseEventArgs e) => PopAndroid.IsOpen = false;
}