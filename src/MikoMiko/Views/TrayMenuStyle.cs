using System;
using System.Drawing;
using DColor = System.Drawing.Color;
using DSize = System.Drawing.Size;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MikoMiko.Views;

/// <summary>托盘右键菜单：圆角深色卡片 + 软件蓝色高亮。</summary>
internal static class TrayMenuStyle
{
    private const int MenuRadius = 14;
    private const int ItemRadius = 9;
    internal static readonly DColor MenuBack = DColor.FromArgb(35, 39, 50);
    internal static readonly DColor MenuBorder = DColor.FromArgb(58, 65, 80);
    internal static readonly DColor TextColor = DColor.FromArgb(235, 241, 247);
    internal static readonly DColor Accent = DColor.FromArgb(78, 164, 221);

    public static void Apply(ContextMenuStrip menu)
    {
        menu.Renderer = new TrayMenuRenderer();
        menu.BackColor = MenuBack;
        menu.ForeColor = TextColor;
        menu.ShowImageMargin = false;
        menu.ShowCheckMargin = false;
        menu.ShowItemToolTips = false;
        menu.Padding = new Padding(7, 7, 7, 7);
        menu.Font = new Font("Microsoft YaHei UI", 11f, FontStyle.Regular, GraphicsUnit.Point);
        menu.SizeChanged += (_, _) => ApplyRegion(menu, MenuRadius);
        menu.Opened += (_, _) => ApplyRegion(menu, MenuRadius);
    }

    public static ToolStripMenuItem Item(string text)
    {
        var item = new ToolStripMenuItem(text)
        {
            AutoSize = false,
            Size = new DSize(184, 44),
            Padding = new Padding(16, 0, 12, 0),
            Margin = new Padding(0, 2, 0, 2),
            ForeColor = TextColor,
            BackColor = DColor.Transparent,
        };
        return item;
    }

    private static void ApplyRegion(Control control, int radius)
    {
        if (control.Width <= 0 || control.Height <= 0) return;
        var hRgn = CreateRoundRectRgn(0, 0, control.Width + 1, control.Height + 1, radius, radius);
        try
        {
            control.Region = Region.FromHrgn(hRgn);
        }
        finally
        {
            DeleteObject(hRgn);
        }
    }

    internal static GraphicsPath Rounded(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);
}

internal sealed class TrayMenuRenderer : ToolStripRenderer
{
    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var brush = new SolidBrush(TrayMenuStyle.MenuBack);
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new RectangleF(0.5f, 0.5f, e.ToolStrip.Width - 1.5f, e.ToolStrip.Height - 1.5f);
        using var path = TrayMenuStyle.Rounded(rect, 14f);
        using var pen = new Pen(TrayMenuStyle.MenuBorder, 1f);
        e.Graphics.DrawPath(pen, path);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected && !e.Item.Pressed) return;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var b = e.Item.Bounds;
        var rect = new RectangleF(b.X + 1, b.Y + 1, b.Width - 2, b.Height - 2);
        using var path = TrayMenuStyle.Rounded(rect, 9f);
        using var fill = new SolidBrush(DColor.FromArgb(e.Item.Pressed ? 58 : 40, TrayMenuStyle.Accent));
        e.Graphics.FillPath(fill, path);
        using var bar = new SolidBrush(TrayMenuStyle.Accent);
        var barRect = new RectangleF(rect.X + 4, rect.Y + 9, 3, rect.Height - 18);
        using var barPath = TrayMenuStyle.Rounded(barRect, 1.5f);
        e.Graphics.FillPath(bar, barPath);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Selected || e.Item.Pressed ? DColor.White : TrayMenuStyle.TextColor;
        e.TextFormat = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        using var pen = new Pen(DColor.FromArgb(52, 58, 71), 1f);
        var y = e.Item.Bounds.Top + e.Item.Bounds.Height / 2;
        e.Graphics.DrawLine(pen, 16, y, e.Item.Width - 16, y);
    }
}
