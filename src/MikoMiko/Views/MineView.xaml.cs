using MikoMiko.Controls;
using MikoMiko.Models;
using MikoMiko.Services;
using MikoMiko.ViewModels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Brushes = System.Windows.Media.Brushes;
using Cursors = System.Windows.Input.Cursors;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;

namespace MikoMiko.Views;

public partial class MineView : UserControl
{
    private readonly MineViewModel _vm;
    private Popup? _accountPopup;
    private GameAccount? _dragGame;
    private bool _dragMoved;
    private bool _dragArmed;
    private Point _dragStart;
    private FrameworkElement? _dragContainer;

    public MineView(MineViewModel viewModel)
    {
        InitializeComponent();
        _vm = viewModel;
        DataContext = viewModel;
        Loaded += (_, _) => UpdateFloatButtons();
        SizeChanged += (_, _) => UpdateFloatButtons();
        // 搜索框占位提示：有内容就隐藏，清空就恢复。
        if (MineSearchBox is not null)
        {
            MineSearchBox.TextChanged += (_, _) =>
                MineSearchHint.Visibility = string.IsNullOrEmpty(MineSearchBox.Text)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
        }
    }

    /// <summary>0.1.97：「我的」页右下角悬浮的刷新 / 回到顶部按钮，仅在内容可滚动时显示。</summary>
    private void MineScroll_ScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateFloatButtons();

    private void UpdateFloatButtons()
    {
        if (MineFloatButtons is null || MineScroll is null) return;
        MineFloatButtons.Visibility = MineScroll.ScrollableHeight > 4 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MineBackToTop_Click(object sender, RoutedEventArgs e) => MineScroll.ScrollToTop();

    private void MineFloatingRefresh_Click(object sender, RoutedEventArgs e)
    {
        MineScroll.ScrollToTop();
        if (_vm.RefreshCommand.CanExecute(null)) _vm.RefreshCommand.Execute(null);
    }

    /// <summary>角色卡设置里的游戏排序：按住鼠标左键上下拖动。</summary>
    private void GameOrderList_LeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragGame = null;
        _dragMoved = false;
        _dragArmed = false;
        _dragContainer = null;

        if (IsOrderButton(e.OriginalSource as DependencyObject)) return;
        var game = FindGame(e.OriginalSource as DependencyObject);
        if (game is null) return;

        _dragGame = game;
        _dragStart = e.GetPosition(GameOrderList);
        AnimateScale(FindContainer(game), 0.975, 90, false);
    }

    private void GameOrderList_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_dragGame is null || e.LeftButton != MouseButtonState.Pressed) return;

        if (!_dragArmed)
        {
            var pos = e.GetPosition(GameOrderList);
            if (Math.Abs(pos.X - _dragStart.X) < 4 && Math.Abs(pos.Y - _dragStart.Y) < 4) return;
            _dragArmed = true;
            GameOrderList.CaptureMouse();
            _dragContainer = FindContainer(_dragGame);
            AnimateScale(_dragContainer, 1.035, 120, true);
        }

        var target = FindGame(e.OriginalSource as DependencyObject);
        if (target is null || ReferenceEquals(target, _dragGame)) return;
        _vm.MoveGameForDrag(_dragGame, target);
        _dragMoved = true;
    }

    private void GameOrderList_LeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragGame is null) return;

        if (_dragArmed && GameOrderList.IsMouseCaptured) GameOrderList.ReleaseMouseCapture();
        AnimateScale(_dragContainer ?? FindContainer(_dragGame), 1.0, 140, false);
        if (_dragMoved) _vm.PersistGameOrder();
        if (_dragArmed) e.Handled = true;

        _dragGame = null;
        _dragMoved = false;
        _dragArmed = false;
        _dragContainer = null;
    }

    private FrameworkElement? FindContainer(GameAccount? game)
    {
        if (game is null) return null;
        return GameOrderList.ItemContainerGenerator.ContainerFromItem(game) as FrameworkElement;
    }

    private static void AnimateScale(FrameworkElement? element, double scale, int milliseconds, bool shadow)
    {
        if (element is null) return;
        element.RenderTransformOrigin = new Point(0.5, 0.5);
        if (element.RenderTransform is not ScaleTransform transform)
        {
            transform = new ScaleTransform(1, 1);
            element.RenderTransform = transform;
        }

        var duration = TimeSpan.FromMilliseconds(milliseconds);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        transform.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(scale, duration) { EasingFunction = ease });
        transform.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(scale, duration) { EasingFunction = ease });

        if (shadow && element.Effect is null)
        {
            element.Effect = new DropShadowEffect
            {
                BlurRadius = 14,
                ShadowDepth = 2,
                Direction = 270,
                Opacity = 0.28,
                Color = Colors.Black,
            };
        }
        else if (!shadow && element.Effect is not null)
        {
            element.Effect = null;
        }
    }

    /// <summary>按资源键找画刷，找不到时回退给定画刷（不写死十六进制）。</summary>
    private static Brush ResolveBrush(string resourceKey, Brush fallback) =>
        Application.Current?.TryFindResource(resourceKey) is Brush brush ? brush : fallback;

    private static bool IsOrderButton(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is FrameworkElement { Tag: "order" }) return true;
            if (source is System.Windows.Controls.Button) return false;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private static GameAccount? FindGame(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is FrameworkElement element && element.DataContext is GameAccount game) return game;
            source = VisualTreeHelper.GetParent(source);
        }
        return null;
    }

    private void SwitchAccount_Click(object sender, RoutedEventArgs e)
    {
        _accountPopup?.SetCurrentValue(Popup.IsOpenProperty, false);
        _accountPopup = BuildAccountPopup();
        _accountPopup.IsOpen = true;
    }

    /// <summary>切换账号浮层：顶部「添加新账号」，下面列出头像、用户名与米游社 UID。</summary>
    private Popup BuildAccountPopup()
    {
        HoyoAccountService.Reload();
        var accounts = HoyoAccountService.All.ToList();
        var active = HoyoAccountService.Active;
        var activeId = active?.Id;

        var stack = new StackPanel();

        var addButton = new Border
        {
            Height = 44,
            CornerRadius = new CornerRadius(11),
            Background = ResolveBrush("Brush.AccentSoft", Brushes.Transparent),
            BorderBrush = ResolveBrush("Brush.Border", Brushes.Transparent),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock
                    {
                        Text = "+",
                        FontSize = 19,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = ResolveBrush("Brush.Accent", Brushes.Gray),
                        Margin = new Thickness(0, 0, 7, 1),
                    },
                    new TextBlock
                    {
                        Text = "添加新账号",
                        FontSize = 13,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = ResolveBrush("Brush.Accent", Brushes.Gray),
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                },
            },
        };
        addButton.MouseLeftButtonUp += (_, _) =>
        {
            _accountPopup?.SetCurrentValue(Popup.IsOpenProperty, false);
            var dialog = new AddAccountWindow { Owner = Window.GetWindow(this) };
            if (dialog.ShowDialog() != true) return;
            HoyoAccountService.Reload();
            _accountPopup = BuildAccountPopup();
            _accountPopup.IsOpen = true;
        };
        stack.Children.Add(addButton);

        stack.Children.Add(new Border
        {
            Height = 1,
            Background = ResolveBrush("Brush.Border", Brushes.Transparent),
            Margin = new Thickness(0, 10, 0, 6),
        });

        if (accounts.Count == 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "还没有添加账号",
                FontSize = 12,
                Foreground = ResolveBrush("Brush.TextTertiary", Brushes.Gray),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 18, 0, 18),
            });
        }
        else
        {
            var rows = new StackPanel();
            foreach (var account in accounts)
            {
                rows.Children.Add(BuildAccountRow(account, account.Id == activeId));
            }
            stack.Children.Add(new ScrollViewer
            {
                MaxHeight = 330,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = rows,
            });
        }

        var border = new Border
        {
            Width = 336,
            Background = ResolveBrush("Brush.Surface", Brushes.White),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(12),
            BorderBrush = ResolveBrush("Brush.Border", Brushes.Transparent),
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 24,
                ShadowDepth = 5,
                Direction = 270,
                Opacity = 0.18,
            },
            Child = stack,
        };

        var popup = new Popup
        {
            PlacementTarget = BtnSwitchMineAccount,
            Placement = PlacementMode.Custom,
            AllowsTransparency = true,
            StaysOpen = false,
            PopupAnimation = PopupAnimation.Fade,
            Child = border,
            CustomPopupPlacementCallback = (popupSize, targetSize, _) =>
                new[] { new CustomPopupPlacement(
                    new Point(targetSize.Width + 10, 0),
                    PopupPrimaryAxis.Vertical) },
        };
        return popup;
    }

    private Border BuildAccountRow(HoyoAccount account, bool active)
    {
        var avatar = new Border
        {
            Width = 42,
            Height = 42,
            CornerRadius = new CornerRadius(21),
            Background = ResolveBrush("Brush.ControlBg", Brushes.Transparent),
            ClipToBounds = true,
        };
        var avatarGrid = new Grid();
        var fallback = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(account.Nickname) ? "?" :
                   account.Nickname[..Math.Min(1, account.Nickname.Length)],
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            Foreground = ResolveBrush("Brush.TextSecondary", Brushes.Gray),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        avatarGrid.Children.Add(fallback);
        if (!string.IsNullOrWhiteSpace(account.AvatarUrl))
        {
            var image = new Image { Stretch = Stretch.UniformToFill };
            try
            {
                image.Source = new BitmapImage(new Uri(account.AvatarUrl, UriKind.Absolute));
            }
            catch
            {
                image.Source = null;
            }
            image.ImageFailed += (_, _) => image.Visibility = Visibility.Collapsed;
            avatarGrid.Children.Add(image);
        }
        avatar.Child = avatarGrid;

        var name = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(account.Nickname) ? "米游社账号" : account.Nickname,
            FontSize = 13.5,
            FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = ResolveBrush("Brush.TextPrimary", Brushes.Black),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var uid = new TextBlock
        {
            Text = $"米游社 UID：{(string.IsNullOrWhiteSpace(account.Uid) ? "未获取" : account.Uid)}",
            FontSize = 10.5,
            Foreground = ResolveBrush("Brush.TextTertiary", Brushes.Gray),
            Margin = new Thickness(0, 3, 0, 0),
        };
        var text = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(11, 0, 8, 0),
            Children = { name, uid },
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(avatar, 0);
        Grid.SetColumn(text, 1);
        grid.Children.Add(avatar);
        grid.Children.Add(text);

        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (active)
        {
            right.Children.Add(new Border
            {
                Background = ResolveBrush("Brush.AccentSoft", Brushes.Transparent),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(8, 3, 8, 3),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "当前",
                    FontSize = 10,
                    Foreground = ResolveBrush("Brush.Accent", Brushes.Gray),
                },
            });
        }

        // 每个账号行右侧的删除图标：删掉该账号，不再需要到账号页单独退出。
        var delete = new System.Windows.Controls.Button
        {
            Width = 28,
            Height = 28,
            Margin = new Thickness(6, 0, 0, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            ToolTip = "删除该账号",
            Focusable = false,
        };
        var deleteBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = Brushes.Transparent,
            Child = new TextBlock
            {
                Text = "🗑",
                FontSize = 13,
                Foreground = ResolveBrush("Brush.TextSecondary", Brushes.Gray),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        delete.Template = new ControlTemplate(typeof(System.Windows.Controls.Button))
        {
            VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)),
        };
        delete.Content = deleteBorder;
        deleteBorder.MouseEnter += (_, _) =>
            deleteBorder.Background = ResolveBrush("Brush.CardHover", Brushes.Transparent);
        deleteBorder.MouseLeave += (_, _) => deleteBorder.Background = Brushes.Transparent;
        delete.PreviewMouseLeftButtonUp += async (_, e) =>
        {
            e.Handled = true;
            var confirm = DialogService.Confirm(
                "删除账号",
                $"确定删除账号「{(string.IsNullOrWhiteSpace(account.Nickname) ? account.Uid : account.Nickname)}」吗？\n删除后需要重新登录才能恢复该账号。",
                "删除", "取消", MikoIcon.Warning, Window.GetWindow(this));
            if (!confirm) return;

            _accountPopup?.SetCurrentValue(Popup.IsOpenProperty, false);
            await _vm.RemoveAccountAsync(account);
            HoyoAccountService.Reload();
            if (HoyoAccountService.All.Count > 0)
            {
                _accountPopup = BuildAccountPopup();
                _accountPopup.IsOpen = true;
            }
        };
        // 当前标记与删除按钮并排放在最右侧。
        right.Children.Add(delete);
        Grid.SetColumn(right, 2);
        grid.Children.Add(right);

        var rowBackground = active
            ? ResolveBrush("Brush.AccentSoft", Brushes.Transparent)
            : Brushes.Transparent;
        var row = new Border
        {
            Background = rowBackground,
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(8, 8, 8, 8),
            Margin = new Thickness(0, 2, 0, 2),
            Cursor = Cursors.Hand,
            Child = grid,
        };
        row.MouseEnter += (_, _) => row.Background = ResolveBrush("Brush.CardHover", Brushes.Transparent);
        row.MouseLeave += (_, _) => row.Background = rowBackground;
        row.MouseLeftButtonUp += async (_, _) =>
        {
            _accountPopup?.SetCurrentValue(Popup.IsOpenProperty, false);
            await _vm.SwitchAccountAsync(account);
        };
        return row;
    }
}
