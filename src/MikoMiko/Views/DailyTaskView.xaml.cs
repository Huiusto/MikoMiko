using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MikoMiko.Models;
using MikoMiko.Services;
using MikoMiko.Controls;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Cursors = System.Windows.Input.Cursors;
using Brushes = System.Windows.Media.Brushes;

namespace MikoMiko.Views;

/// <summary>每日任务：支持多个米游社账号，逐账号完成米游币任务与游戏角色签到。</summary>
public partial class DailyTaskView : UserControl
{
    private sealed class RoleRow
    {
        public SignRole Role = new();
        public SignService.GameCheckin? Game;
        public required Border RowBorder;
        public required CheckBox Include;
        public required TextBlock Status;
        public required Button Action;
        public bool Signed;
        public bool Busy;
    }

    /// <summary>账号行变淡：单行取消勾选、或该账号整组「签到当前账号」取消勾选时都会变灰。</summary>
    private void ApplyRoleDim(RoleRow row)
    {
        var signOn = _currentRoleSignOn;
        row.RowBorder.Opacity = signOn && row.Include.IsChecked == true ? 1 : 0.55;
        row.Action.IsEnabled = signOn && row.Game is { CheckinEnabled: true } && !row.Signed && !row.Busy;
    }

    /// <summary>整组签到开关变化后，重刷所有账号行的明暗。</summary>
    private void ApplyAllRoleDim()
    {
        foreach (var row in _roleRows) ApplyRoleDim(row);
    }

    // ---------- 勾选状态记忆（1.2.80）：写进 settings.json，下次打开软件继续沿用 ----------

    private static string OffBbsKey(string accountUid) => "bbs|" + accountUid;
    private static string OffSignKey(string accountUid) => "sign|" + accountUid;
    private static string OffRoleKey(string accountUid, SignRole role) =>
        $"role|{accountUid}|{role.GameBiz}|{role.Uid}";

    private static List<string>? OffFlags => App.SettingsService?.Current?.DailyTaskOffFlags;

    private static bool IsOffFlag(string key)
    {
        var list = OffFlags;
        return list is not null && list.Contains(key);
    }

    /// <summary>记住 / 取消记住某个勾选项的「未勾选」状态。</summary>
    private static void SetOffFlag(string key, bool off)
    {
        var settings = App.SettingsService?.Current;
        if (settings is null) return;
        var list = settings.DailyTaskOffFlags ?? new List<string>();
        if (off)
        {
            if (list.Contains(key)) return;
            list.Add(key);
        }
        else
        {
            if (!list.Remove(key)) return;
        }
        // 赋新实例以触发自动保存
        settings.DailyTaskOffFlags = new List<string>(list);
    }

    /// <summary>当前选中账号是否执行账号签到（每个账号各自记住）。</summary>
    private bool _currentRoleSignOn = true;
    /// <summary>当前选中账号是否执行全部频道打卡（每个账号各自记住）。</summary>
    private bool _currentBbsAllOn = true;
    /// <summary>代码回填勾选框时避免把状态写回账号。</summary>
    private bool _syncingHeaderFlags;

    /// <summary>把账号行上记住的两个开关回填到标题行的勾选框。</summary>
    private void SyncHeaderFlagsFrom(AccountRow? row)
    {
        _currentBbsAllOn = row?.BbsAllOn ?? true;
        _currentRoleSignOn = row?.RoleSignOn ?? true;
        _syncingHeaderFlags = true;
        try
        {
            ChkBbsAll.IsChecked = _currentBbsAllOn;
            ChkRoleSign.IsChecked = _currentRoleSignOn;
        }
        finally
        {
            _syncingHeaderFlags = false;
        }
    }

    /// <summary>标题行勾选框变化：只写回当前账号，别的账号保持自己的勾选状态。</summary>
    private void OnHeaderFlagsChanged()
    {
        if (_syncingHeaderFlags) return;
        _currentBbsAllOn = ChkBbsAll.IsChecked == true;
        _currentRoleSignOn = ChkRoleSign.IsChecked == true;
        var row = _account is null ? null : _accountRows.FirstOrDefault(r => r.Account.Uid == _account.Uid);
        if (row is not null)
        {
            row.BbsAllOn = _currentBbsAllOn;
            row.RoleSignOn = _currentRoleSignOn;
        }
        // 记住这次的选择，下次打开软件沿用
        if (_account is not null)
        {
            SetOffFlag(OffBbsKey(_account.Uid), !_currentBbsAllOn);
            SetOffFlag(OffSignKey(_account.Uid), !_currentRoleSignOn);
        }
        ApplyAllRoleDim();
    }

    /// <summary>取消勾选的账号排到列表最下面，重新勾选回到上面（各自内部保持原顺序）。</summary>
    private void ReorderRoleRows()
    {
        if (_roleRows.Count == 0) return;
        var ordered = _roleRows.Where(r => r.Include.IsChecked == true)
                               .Concat(_roleRows.Where(r => r.Include.IsChecked != true))
                               .ToList();
        RolePanel.Children.Clear();
        foreach (var row in ordered) RolePanel.Children.Add(row.RowBorder);
    }

    private sealed class AccountRow
    {
        public required HoyoAccount Account;
        public List<SignRole> Roles = new();
        public required Border RowBorder;
        public required Border Avatar;
        public required TextBlock Name;
        public required TextBlock Meta;
        public required TextBlock Status;
        public required Button Run;
        public string? Error;
        public int RoleCount;
        public int SignedCount;
        public int Points;
        public bool Busy;
        /// <summary>该账号是否执行「全部频道打卡」（每个账号各自记住，互不同步）。</summary>
        public bool BbsAllOn = true;
        /// <summary>该账号是否执行下面的账号签到任务（每个账号各自记住，互不同步）。</summary>
        public bool RoleSignOn = true;
    }

    private sealed record AccountLoadResult(HoyoAccount Account, List<SignRole> Roles, string? Error, bool LoginExpired);

    /// <summary>
    /// 签到行配色：按游戏给角色首字上色
    /// （原神蓝 / 星铁紫 / 绝区零橙 / 崩3粉 / 崩坏学园2青绿 / 未定事件簿玫红 / 星布谷地草绿）。
    /// </summary>
    private static readonly Dictionary<string, Color> GameColors = new()
    {
        ["hk4e"] = Color.FromRgb(0x4E, 0xA4, 0xDD),
        ["hkrpg"] = Color.FromRgb(0x8A, 0x6D, 0xF0),
        ["nap"] = Color.FromRgb(0xFF, 0x8A, 0x3D),
        ["zzz"] = Color.FromRgb(0xFF, 0x8A, 0x3D),
        ["bh3"] = Color.FromRgb(0xD9, 0x6B, 0xC7),
        ["bh2"] = Color.FromRgb(0x2F, 0xA3, 0x8C),
        ["nxx"] = Color.FromRgb(0xE0, 0x62, 0x8F),
        ["hyg"] = Color.FromRgb(0x57, 0xB1, 0x4B),
    };

    private readonly ObservableCollection<SignLogEntry> _logs = new();
    private readonly List<AccountRow> _accountRows = new();
    private readonly List<RoleRow> _roleRows = new();
    private HoyoAccount? _account;
    private bool _loadedOnce;
    private bool _busy;
    /// <summary>米游币任务区是否已经渲染过真实内容（骨架块不算），避免切账号时永远不拉任务。</summary>
    private bool _missionsLoaded;
    private bool _runningAll;
    private bool _loading = true;

    /// <summary>1.0.50：请求在软件内打开网页（由 ShellViewModel 接管，不跳外部浏览器）。</summary>
    public event Action<string>? OpenUrlRequested;

    /// <summary>1.0.50：米游社米游币兑换中心（积分兑换）。</summary>
    public const string RedeemUrl = "https://webstatic.miyoushe.com/app/community-shop/index.html?id=44#/myb/redeem";

    public DailyTaskView()
    {
        InitializeComponent();
        LogList.ItemsSource = _logs;
        // 两组勾选框按「当前选中的账号」各自记忆，切换账号时回填该账号自己的状态
        ChkBbsAll.Checked += (_, _) => OnHeaderFlagsChanged();
        ChkBbsAll.Unchecked += (_, _) => OnHeaderFlagsChanged();
        ChkRoleSign.Checked += (_, _) => OnHeaderFlagsChanged();
        ChkRoleSign.Unchecked += (_, _) => OnHeaderFlagsChanged();
        Loaded += (_, _) => _ = LoadPageAsync();
    }

    private async Task LoadPageAsync()
    {
        if (_busy) return;
        if (!_loadedOnce)
        {
            _loadedOnce = true;
            AppendLog(new SignLogEntry { Text = "正在读取米游社多账号…", Level = "INFO" });
            await RefreshAllAsync();
            return;
        }
        if (_accountRows.Count == 0) await RefreshAllAsync();
    }

    private async Task RefreshAllAsync()
    {
        if (_busy) return;
        _busy = true;
        BtnRefresh.IsEnabled = false;
        BtnRunAll.IsEnabled = false;
        ShowSkeleton();
        try
        {
            HoyoAccountService.Reload();
            var accounts = HoyoAccountService.All.ToList();
            TxtAccountBadge.Text = $"{accounts.Count} 个账号";
            if (accounts.Count == 0)
            {
                AccountPanel.Children.Clear();
                _accountRows.Clear();
                _account = null;
                ShowRolesEmpty("还没有添加米游社账号，请点击右上角「添加账号」。");
                ShowMissionsEmpty("未登录，无法读取米游社任务。", "需要先登录");
                TxtSubtitle.Text = "请先添加账号";
                BtnRunAll.IsEnabled = false;
                AppendLog(new SignLogEntry
                {
                    Text = "没有可用的米游社账号，请点击右上角「添加账号」扫码或粘贴 Cookie。",
                    Level = "ERROR",
                });
                return;
            }

            AppendLog(new SignLogEntry { Text = $"读取到 {accounts.Count} 个账号，正在并行拉取角色…", Level = "INFO" });
            var results = await Task.WhenAll(accounts.Select(LoadAccountRolesAsync));
            BuildAccountRows(results.ToList());

            var active = HoyoAccountService.Active ?? accounts[0];
            var activeRow = _accountRows.FirstOrDefault(r => r.Account.Uid == active.Uid) ?? _accountRows[0];
            await SelectAccountAsync(activeRow, false);
            BtnRunAll.IsEnabled = true;
        }
        catch (Exception ex)
        {
            AppendLog(new SignLogEntry { Text = "刷新失败：" + ex.Message, Level = "ERROR" });
        }
        finally
        {
            _busy = false;
            _loading = false;
            BtnRefresh.IsEnabled = true;
            if (_accountRows.Count > 0) BtnRunAll.IsEnabled = true;
        }
    }

    private static async Task<AccountLoadResult> LoadAccountRolesAsync(HoyoAccount account)
    {
        if (string.IsNullOrWhiteSpace(account.Cookie))
            return new AccountLoadResult(account, new List<SignRole>(), "Cookie 缺失，请重新添加账号。", true);
        try
        {
            var result = await SignService.GetAllRolesAsync(account.Cookie);
            if (result.Error is not null || result.LoginExpired)
                return new AccountLoadResult(account, result.Roles,
                    result.Error ?? "登录状态已失效，请重新扫码或更新 Cookie。", result.LoginExpired);
            return new AccountLoadResult(account, result.Roles, null, false);
        }
        catch (Exception ex)
        {
            return new AccountLoadResult(account, new List<SignRole>(), "读取角色失败：" + ex.Message, false);
        }
    }

    private void BuildAccountRows(List<AccountLoadResult> results)
    {
        AccountPanel.Children.Clear();
        _accountRows.Clear();
        foreach (var result in results)
        {
            var account = result.Account;
            var row = new Border
            {
                CornerRadius = new CornerRadius(11),
                Background = (Brush)FindResource("Brush.Surface"),
                BorderBrush = (Brush)FindResource("Brush.Border"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(11, 9, 10, 9),
                Margin = new Thickness(0, 0, 0, 7),
                Cursor = Cursors.Hand,
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var avatarText = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(account.Nickname) ? "米" : account.Nickname[..1],
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                Foreground = (Brush)FindResource("Brush.TextSecondary"),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var avatarGrid = new Grid();
            avatarGrid.Children.Add(avatarText);
            if (!string.IsNullOrWhiteSpace(account.AvatarUrl))
            {
                var avatarImage = new Image
                {
                    Stretch = System.Windows.Media.Stretch.UniformToFill,
                    Clip = new System.Windows.Media.EllipseGeometry(
                        new System.Windows.Point(17, 17), 17, 17),
                };
                MikoMiko.Controls.AsyncImage.SetUrl(avatarImage, account.AvatarUrl);
                avatarGrid.Children.Add(avatarImage);
            }
            var avatar = new Border
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(17),
                Background = (Brush)FindResource("Brush.Surface"),
                VerticalAlignment = VerticalAlignment.Center,
                ClipToBounds = true,
                Child = avatarGrid,
            };
            Grid.SetColumn(avatar, 0);
            grid.Children.Add(avatar);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            var top = new Grid();
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var name = new TextBlock
            {
                Text = account.DisplayName,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("Brush.TextPrimary"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(name, 0);
            top.Children.Add(name);
            var status = new TextBlock
            {
                Text = "就绪",
                FontSize = 10.5,
                Foreground = (Brush)FindResource("Brush.TextSecondary"),
                // 与右侧「执行」按钮同一条横线：状态独占一列，按整行垂直居中，右对齐贴住按钮
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                TextAlignment = TextAlignment.Right,
                Margin = new Thickness(0, 0, 10, 0),
            };
            Grid.SetColumn(status, 2);
            grid.Children.Add(status);
            info.Children.Add(top);

            var meta = new TextBlock
            {
                Text = result.Error is null ? $"{result.Roles.Count} 个角色 · 等待执行" : result.Error,
                FontSize = 10,
                Foreground = result.Error is null
                    ? (Brush)FindResource("Brush.TextTertiary")
                    : (Brush)FindResource("Brush.Danger"),
                Margin = new Thickness(0, 3, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = result.Error,
            };
            info.Children.Add(meta);
            Grid.SetColumn(info, 1);
            grid.Children.Add(info);

            var run = new Button
            {
                Content = "执行",
                Style = (Style)FindResource("TaskButton"),
                Padding = new Thickness(13, 5, 13, 5),
                VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = result.Error is null || !result.LoginExpired,
            };
            Grid.SetColumn(run, 3);
            grid.Children.Add(run);

            row.Child = grid;
            var accountRow = new AccountRow
            {
                Account = account,
                Roles = result.Roles,
                RowBorder = row,
                Avatar = (Border)grid.Children[0],
                Name = name,
                Meta = meta,
                Status = status,
                Run = run,
                Error = result.Error,
                RoleCount = result.Roles.Count,
                // 沿用上次的勾选状态（每个账号各自记住）
                BbsAllOn = !IsOffFlag(OffBbsKey(account.Uid)),
                RoleSignOn = !IsOffFlag(OffSignKey(account.Uid)),
            };
            if (result.Error is not null)
            {
                status.Text = "登录失效";
                status.Foreground = (Brush)FindResource("Brush.Danger");
            }
            else if (result.LoginExpired)
            {
                status.Text = "需重新登录";
                status.Foreground = (Brush)FindResource("Brush.Danger");
            }

            run.Click += async (_, _) => await ExecuteAccountAsync(accountRow);
            row.MouseLeftButtonUp += async (_, _) =>
            {
                if (accountRow.Busy) return;
                await SelectAccountAsync(accountRow, true);
            };

            _accountRows.Add(accountRow);
            AccountPanel.Children.Add(row);
        }
    }

    private async Task SelectAccountAsync(AccountRow row, bool reloadMissions)
    {
        HoyoAccountService.SetActive(row.Account.Uid);
        _account = HoyoAccountService.Active ?? row.Account;
        TxtSubtitle.Text = $"已登录 {_accountRows.Count} 个账号";

        foreach (var item in _accountRows)
        {
            var active = item.Account.Uid == _account.Uid;
            item.RowBorder.Background = active
                ? (Brush)FindResource("Brush.AccentSoft")
                : (Brush)FindResource("Brush.Surface");
            item.RowBorder.BorderBrush = active
                ? (Brush)FindResource("Brush.AccentOverlay")
                : (Brush)FindResource("Brush.Border");
            item.RowBorder.BorderThickness = new Thickness(active ? 1.5 : 1);
        }

        // 标题行右侧显示当前账号的米游社网名，勾选框回填该账号自己的开关状态
        TxtRoleOwner.Text = string.IsNullOrWhiteSpace(_account.Nickname) ? _account.DisplayName : _account.Nickname;
        TxtRoleOwner.ToolTip = TxtRoleOwner.Text;
        SyncHeaderFlagsFrom(row);
        BuildRoles(row.Roles);
        foreach (var roleRow in _roleRows.Take(30))
            _ = LoadRoleStateAsync(roleRow);
        // 首次进入时 MissionPanel 里还是骨架块（Children.Count 不为 0），
        // 不能只看 Children.Count，否则任务永远不拉、骨架一直挂着。
        if (reloadMissions || !_missionsLoaded)
            await RefreshMissionsInternalAsync();
    }

    private async Task RefreshMissionsInternalAsync()
    {
        if (_account is null) return;
        var result = await SignService.GetMissionsAsync(_account.Cookie);
        if (result.snapshot is null)
        {
            ShowMissionsEmpty(result.error ?? "米游社任务暂时无法读取", "获取失败");
            if (!string.IsNullOrWhiteSpace(result.error))
                AppendLog(new SignLogEntry { Text = result.error!, Level = "WARN" });
            return;
        }
        RenderMissions(result.snapshot);
    }

    private void RenderMissions(SignService.MissionSnapshot snapshot)
    {
        MissionPanel.Children.Clear();
        _missionsLoaded = true;
        TxtPoints.Text = snapshot.UserPoints > 0 ? $"{snapshot.UserPoints:N0}" : "—";
        TxtMissionBadge.Text = $"{snapshot.TodayPoints}/{Math.Max(50, snapshot.TodayPoints)} 米游币";
        TxtMissionHint.Text = "任务状态来自米游社，完成后米游币自动发放。";
        var activeRow = _accountRows.FirstOrDefault(r => r.Account.Uid == _account?.Uid);
        if (activeRow is not null)
        {
            activeRow.Points = snapshot.UserPoints;
            UpdateAccountMeta(activeRow);
        }

        if (snapshot.Items.Count == 0)
        {
            MissionPanel.Children.Add(new TextBlock
            {
                Text = "暂无米游币任务数据，稍后再刷新试试。",
                FontSize = 11.5,
                Foreground = (Brush)FindResource("Brush.TextTertiary"),
                Margin = new Thickness(0, 4, 0, 4),
            });
            return;
        }

        foreach (var item in snapshot.Items)
        {
            var grid = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });

            var mark = new Border
            {
                Width = 17,
                Height = 17,
                CornerRadius = new CornerRadius(9),
                Background = item.Done ? (Brush)FindResource("Brush.Success") : (Brush)FindResource("Brush.Surface"),
                BorderBrush = item.Done ? Brushes.Transparent : (Brush)FindResource("Brush.Border"),
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = item.Done ? "✓" : "",
                    FontSize = 10,
                    Foreground = Brushes.White,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            Grid.SetColumn(mark, 0);
            grid.Children.Add(mark);

            var name = new TextBlock
            {
                Text = item.Name,
                FontSize = 12,
                Foreground = item.Done ? (Brush)FindResource("Brush.TextTertiary") : (Brush)FindResource("Brush.TextPrimary"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 8, 0),
            };
            Grid.SetColumn(name, 1);
            grid.Children.Add(name);

            var progress = new TextBlock
            {
                Text = $"{item.Process}/{item.Total}",
                FontSize = 10,
                Foreground = (Brush)FindResource("Brush.TextTertiary"),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                Margin = new Thickness(0, 0, 8, 0),
            };
            Grid.SetColumn(progress, 2);
            grid.Children.Add(progress);

            var reward = new TextBlock
            {
                Text = item.Reward > 0 ? $"+{item.Reward}" : "",
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("Brush.TextSecondary"),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            };
            Grid.SetColumn(reward, 3);
            grid.Children.Add(reward);

            MissionPanel.Children.Add(grid);
        }
    }

    private void BuildRoles(List<SignRole> roles)
    {
        RolePanel.Children.Clear();
        _roleRows.Clear();
        TxtRoleBadge.Text = $"{roles.Count} 个角色";
        if (roles.Count == 0)
        {
            ShowRolesEmpty("当前账号下没有读取到游戏角色，请确认账号已绑定游戏角色。");
            return;
        }

        foreach (var role in roles)
        {
            var game = SignService.GetByBiz(role.GameBiz);
            var gameName = game?.Name ?? role.GameBiz;
            // 1.0.00：头像首字用游戏色
            var gameColor = game is not null && GameColors.TryGetValue(game.Host, out var c)
                ? c
                : Color.FromRgb(0x8F, 0x98, 0xA3);

            var grid = new Grid { Margin = new Thickness(0, 5, 0, 5) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // 1.2.72：每行前面加一个勾选框，取消勾选后「一键签到当前账号」会跳过该账号
            // 1.2.80：勾选状态写进设置，下次打开软件沿用上次的选择
            var roleOffKey = OffRoleKey(_account?.Uid ?? string.Empty, role);
            var include = new CheckBox
            {
                IsChecked = !IsOffFlag(roleOffKey),
                Style = (Style)FindResource("RoundCheckBox"),
                Margin = new Thickness(0, 0, 8, 0),
                ToolTip = "取消勾选后，签到会跳过这个角色",
                Tag = role,
            };
            Grid.SetColumn(include, 0);
            grid.Children.Add(include);

            var avatar = new Border
            {
                Width = 32,
                Height = 32,
                CornerRadius = new CornerRadius(16),
                Background = new SolidColorBrush(Color.FromArgb(0x20, gameColor.R, gameColor.G, gameColor.B)),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(role.Nickname) ? "角" : role.Nickname[..1],
                    FontSize = 12,
                    FontWeight = FontWeights.Bold,
                    Foreground = new SolidColorBrush(gameColor),
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            Grid.SetColumn(avatar, 1);
            grid.Children.Add(avatar);

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock
            {
                Text = role.Nickname,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("Brush.TextPrimary"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            text.Children.Add(new TextBlock
            {
                Text = $"{gameName} · {role.Uid} · {SignService.RegionLabel(role)}",
                FontSize = 10,
                Foreground = (Brush)FindResource("Brush.TextTertiary"),
                Margin = new Thickness(0, 2, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            Grid.SetColumn(text, 2);
            grid.Children.Add(text);

            var status = new TextBlock
            {
                Text = "查询中…",
                FontSize = 11,
                Foreground = (Brush)FindResource("Brush.TextTertiary"),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                Margin = new Thickness(0, 0, 8, 0),
            };
            Grid.SetColumn(status, 3);
            grid.Children.Add(status);

            var action = new Button
            {
                Content = "签到",
                Style = (Style)FindResource("TaskButton"),
                Padding = new Thickness(14, 5, 14, 5),
                VerticalAlignment = VerticalAlignment.Center,
                Tag = role,
                IsEnabled = game is { CheckinEnabled: true },
            };
            var row = new RoleRow
            {
                Role = role,
                Game = game,
                RowBorder = new Border(),
                Include = include,
                Status = status,
                Action = action,
            };
            action.Click += async (_, _) => await SignOneAsync(row);
            Grid.SetColumn(action, 4);
            grid.Children.Add(action);

            var border = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = (Brush)FindResource("Brush.Surface"),
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 0, 4),
                Child = grid,
            };
            row.RowBorder = border;
            include.Checked += (_, _) =>
            {
                SetOffFlag(roleOffKey, false);
                ApplyRoleDim(row);
                ReorderRoleRows();
            };
            include.Unchecked += (_, _) =>
            {
                SetOffFlag(roleOffKey, true);
                ApplyRoleDim(row);
                ReorderRoleRows();
            };
            ApplyRoleDim(row);
            _roleRows.Add(row);
            RolePanel.Children.Add(border);

            if (game is null)
            {
                status.Text = "暂不支持";
                action.IsEnabled = false;
            }
        }

        // 1.3.60：按上次记住的勾选状态排一次——取消勾选的账号直接从最底下开始，重启软件后位置也不变
        ReorderRoleRows();
    }

    private async Task LoadRoleStateAsync(RoleRow row)
    {
        if (_account is null || row.Game is null) return;
        try
        {
            var state = await SignService.GetSignStateAsync(_account.Cookie, row.Game, row.Role);
            if (state.Signed == true)
            {
                row.Signed = true;
                row.Status.Text = "已签到";
                row.Status.Foreground = (Brush)FindResource("Brush.Success");
                row.Action.Content = "已签到";
                row.Action.IsEnabled = false;
                row.RowBorder.Background = (Brush)FindResource("Brush.Surface");
            }
            else if (state.Signed == false)
            {
                row.Status.Text = "未签到";
                row.Status.Foreground = (Brush)FindResource("Brush.Accent");
            }
            else
            {
                row.Status.Text = "状态未知";
                row.Status.Foreground = (Brush)FindResource("Brush.TextTertiary");
            }
        }
        catch
        {
            row.Status.Text = "状态未知";
        }
    }

    private async Task<SignService.ActionResult> SignRoleWithVerifyAsync(HoyoAccount account,
        SignService.GameCheckin game, SignRole role)
    {
        var result = await SignService.SignRoleAsync(account.Cookie, game, role);
        if (result.Retcode != 1034) return result;

        AppendLog(new SignLogEntry
        {
            Text = $"{game.Name} 触发验证码（1034），请在弹出的极验窗口中手动完成验证…",
            Level = "WARN",
        });
        var validate = await RequestCaptchaAsync(account, result.Aigis, "签到");
        if (string.IsNullOrWhiteSpace(validate)) return result;

        AppendLog(new SignLogEntry { Text = "验证完成，正在校验验证结果…", Level = "INFO" });
        var (challenge, verifyError) = await SignService.VerifyCaptchaAsync(account.Cookie, validate);
        if (string.IsNullOrWhiteSpace(challenge))
        {
            AppendLog(new SignLogEntry { Text = "安全验证未通过：" + (verifyError ?? "请稍后重试"), Level = "ERROR" });
            return result;
        }

        AppendLog(new SignLogEntry { Text = "验证通过，正在重试签到…", Level = "INFO" });
        return await SignService.SignRoleAsync(account.Cookie, game, role, challenge);
    }

    private async Task<SignService.ActionResult> BbsCheckInWithVerifyAsync(HoyoAccount account, string cookie,
        int gid = SignService.DefaultGid)
    {
        var result = await SignService.BbsCheckInAsync(cookie, gid);
        if (result.Retcode != 1034) return result;

        AppendLog(new SignLogEntry
        {
            Text = "米游社打卡触发验证码（1034），请在弹出的极验窗口中手动完成验证…",
            Level = "WARN",
        });
        var validate = await RequestCaptchaAsync(account, result.Aigis, "打卡");
        if (string.IsNullOrWhiteSpace(validate)) return result;

        AppendLog(new SignLogEntry { Text = "验证完成，正在校验验证结果…", Level = "INFO" });
        var (challenge, verifyError) = await SignService.VerifyCaptchaAsync(account.Cookie, validate);
        if (string.IsNullOrWhiteSpace(challenge))
        {
            AppendLog(new SignLogEntry { Text = "安全验证未通过：" + (verifyError ?? "请稍后重试"), Level = "ERROR" });
            return result;
        }

        AppendLog(new SignLogEntry { Text = "验证通过，正在重试米游社打卡…", Level = "INFO" });
        return await SignService.BbsCheckInAsync(cookie, gid, challenge: challenge);
    }

    /// <summary>
    /// 1034 极验验证弹窗：优先复用官方 aigis 版 WebView2 窗口（极验 v4 图形验证面板，用户手动完成）；
    /// 仅当 aigis 为空或解析不支持时，才回退旧的 stoken 申请 + popup 流程。
    /// 返回 getValidate() 原始 JSON（交由 <see cref="SignService.VerifyCaptchaAsync"/> 校验）；
    /// 用户取消 / 验证失败返回 null，日志已在内部记录清楚。
    /// </summary>
    private async Task<string?> RequestCaptchaAsync(HoyoAccount account, string? aigis, string actionLabel)
    {
        // 1) 优先走官方 aigis 版窗口：直接用响应头 x-rpc-aigis 里的 gt / challenge 等参数弹出 v4 验证。
        if (!string.IsNullOrWhiteSpace(aigis))
        {
            var (header, aigisError) = await VerifyDialog.ShowAigisAsync(Window.GetWindow(this), aigis);
            if (!string.IsNullOrWhiteSpace(header))
            {
                var validate = DecodeAigisHeader(header);
                if (!string.IsNullOrWhiteSpace(validate)) return validate;
                AppendLog(new SignLogEntry
                {
                    Text = "极验返回结果解析失败，正在尝试旧版验证流程…",
                    Level = "WARN",
                });
            }
            else if (aigisError?.Contains("取消") == true)
            {
                AppendLog(new SignLogEntry
                {
                    Text = $"已取消安全验证，本次{actionLabel}未完成",
                    Level = "WARN",
                });
                return null;
            }
            else if (!string.IsNullOrWhiteSpace(aigisError))
            {
                AppendLog(new SignLogEntry
                {
                    Text = "官方极验窗口不可用：" + aigisError + "，正在尝试旧版验证流程…",
                    Level = "WARN",
                });
            }
            else
            {
                AppendLog(new SignLogEntry
                {
                    Text = $"已取消安全验证，本次{actionLabel}未完成",
                    Level = "WARN",
                });
                return null;
            }
        }
        else
        {
            AppendLog(new SignLogEntry
            {
                Text = "接口未返回 aigis 风控数据，正在使用旧版验证流程…",
                Level = "WARN",
            });
        }

        // 2) 兜底：旧流程，先申请 stoken 版极验再以 popup 形态显示。
        var legacy = await VerifyDialog.ShowAsync(Window.GetWindow(this), account, aigis);
        if (!string.IsNullOrWhiteSpace(legacy.Error))
        {
            AppendLog(new SignLogEntry { Text = "安全验证初始化失败：" + legacy.Error, Level = "ERROR" });
            return null;
        }
        if (string.IsNullOrWhiteSpace(legacy.Validation))
        {
            AppendLog(new SignLogEntry
            {
                Text = $"已取消安全验证，本次{actionLabel}未完成",
                Level = "WARN",
            });
            return null;
        }
        return legacy.Validation;
    }

    /// <summary>
    /// 解析 ShowAigisAsync 返回的请求头值「session_id;base64(JSON.stringify(getValidate()))」，
    /// 按第一个 ';' 分割并 base64 解码为 UTF-8 的 validate JSON；解析失败返回 null。
    /// </summary>
    private static string? DecodeAigisHeader(string header)
    {
        try
        {
            var idx = header.IndexOf(';');
            var payload = idx >= 0 ? header[(idx + 1)..] : header;
            if (string.IsNullOrWhiteSpace(payload)) return null;
            var bytes = Convert.FromBase64String(payload);
            var text = Encoding.UTF8.GetString(bytes);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch
        {
            return null;
        }
    }

    private async Task SignOneAsync(RoleRow row)
    {
        if (_account is null || row.Game is null || row.Busy) return;
        row.Busy = true;
        row.Action.IsEnabled = false;
        row.Action.Content = "签到中";
        try
        {
            var result = await SignRoleWithVerifyAsync(_account, row.Game, row.Role);
            foreach (var line in result.Log)
                AppendLog(new SignLogEntry { Text = line.Text, Level = line.Level });
            if (result.Ok)
            {
                row.Signed = true;
                row.Status.Text = "已签到";
                row.Status.Foreground = (Brush)FindResource("Brush.Success");
                row.Action.Content = "已签到";
                row.RowBorder.Background = (Brush)FindResource("Brush.Surface");
            }
            else
            {
                row.Status.Text = result.Message;
                row.Status.Foreground = (Brush)FindResource("Brush.Danger");
                row.Action.Content = "重试";
            }
        }
        catch (Exception ex)
        {
            AppendLog(new SignLogEntry { Text = "签到失败：" + ex.Message, Level = "ERROR" });
            row.Action.Content = "重试";
        }
        finally
        {
            row.Busy = false;
            row.Action.IsEnabled = !row.Signed && _currentRoleSignOn;
        }
    }

    private async Task ExecuteAccountAsync(AccountRow row, bool fromAll = false)
    {
        if ((_runningAll && !fromAll) || row.Busy) return;
        row.Busy = true;
        row.Run.IsEnabled = false;
        row.Run.Content = "执行中";
        row.Status.Text = "执行中…";
        row.Status.Foreground = (Brush)FindResource("Brush.TextSecondary");
        try
        {
            AppendLog(new SignLogEntry { Text = $"===== {row.Account.DisplayName} =====", Level = "INFO" });
            var cookie = row.Account.Cookie;
            if (string.IsNullOrWhiteSpace(cookie))
            {
                row.Error = "Cookie 缺失";
                row.Status.Text = "Cookie 缺失";
                row.Status.Foreground = (Brush)FindResource("Brush.Danger");
                return;
            }

            var check = await BbsCheckInWithVerifyAsync(row.Account, cookie);
            foreach (var line in check.Log)
                AppendLog(new SignLogEntry { Text = line.Text, Level = check.Ok ? "OK" : line.Level });
            // 短信/网页登录态缺 stoken：社区打卡被跳过，不算角色签到失败，其余任务照常执行。
            var communitySkipped = !check.Ok && check.Retcode == -1;

            var actions = await SignService.DoCommunityActionsAsync(cookie);
            foreach (var line in actions)
                AppendLog(new SignLogEntry { Text = line.Text, Level = line.Level });

            var roles = row.Roles;
            if (roles.Count == 0)
            {
                var roleResult = await SignService.GetAllRolesAsync(cookie);
                roles = roleResult.Roles;
                row.Roles = roles;
                row.RoleCount = roles.Count;
            }

            var success = 0;
            var attempted = 0;
            var roleSignOn = row.RoleSignOn;
            if (!roleSignOn)
                AppendLog(new SignLogEntry { Text = "已取消勾选「签到当前账号」，本次跳过账号签到。", Level = "INFO" });
            // 每个角色自己那一行也被取消勾选过的，同样跳过（选择记在设置里，跨启动生效）
            var pickable = roles.Where(r => !IsOffFlag(OffRoleKey(row.Account.Uid, r))).ToList();
            var roleSkipped = roles.Count - pickable.Count;
            if (roleSkipped > 0)
                AppendLog(new SignLogEntry { Text = $"已按勾选跳过 {roleSkipped} 个角色。", Level = "INFO" });
            foreach (var role in roleSignOn ? pickable : new List<SignRole>())
            {
                var game = SignService.GetByBiz(role.GameBiz);
                if (game is not { CheckinEnabled: true }) continue;
                attempted++;
                var result = await SignRoleWithVerifyAsync(row.Account, game, role);
                if (result.Ok) success++;
                foreach (var line in result.Log)
                    AppendLog(new SignLogEntry { Text = line.Text, Level = line.Level });
                await Task.Delay(220);
            }
            row.SignedCount = success;
            row.RoleCount = roles.Count;
            var snapshot = await SignService.GetMissionsAsync(cookie);
            if (snapshot.snapshot is not null) row.Points = snapshot.snapshot.UserPoints;
            var communityNote = communitySkipped
                ? "社区打卡需 stoken（短信/网页登录不支持，已跳过）"
                : "打卡/浏览已执行";
            row.Status.Text = attempted == 0
                ? (communitySkipped ? "游戏签到完成；社区打卡待补 stoken" : "任务完成")
                : $"完成 {success}/{attempted}";
            row.Status.Foreground = attempted > 0 && success < attempted
                ? (Brush)FindResource("Brush.Danger")
                : (Brush)FindResource("Brush.Success");
            AppendLog(new SignLogEntry
            {
                Text = $"{row.Account.Nickname} 完成：{communityNote}，角色签到 {success}/{attempted}",
                Level = success == attempted && !communitySkipped ? "OK" : "WARN",
            });

            if (_account?.Uid == row.Account.Uid)
            {
                BuildRoles(roles);
                // 0.1.83：一键执行所有账号后，下方「签到任务」卡片同步刷新签到状态，不再停留在「查询中…」
                foreach (var roleRow in _roleRows.Take(30))
                    await LoadRoleStateAsync(roleRow);
                await RefreshMissionsInternalAsync();
            }
            UpdateAccountMeta(row);
        }
        catch (Exception ex)
        {
            row.Status.Text = "执行失败";
            row.Status.Foreground = (Brush)FindResource("Brush.Danger");
            AppendLog(new SignLogEntry { Text = "执行账号任务失败：" + ex.Message, Level = "ERROR" });
        }
        finally
        {
            row.Busy = false;
            row.Run.IsEnabled = true;
            row.Run.Content = "执行";
        }
    }

    private void UpdateAccountMeta(AccountRow row)
    {
        var parts = new List<string> { $"{row.RoleCount} 个角色" };
        if (row.Points > 0) parts.Add($"米游币 {row.Points}");
        if (row.SignedCount > 0) parts.Add($"签到 {row.SignedCount}");
        if (row.Error is not null) parts.Add(row.Error);
        row.Meta.Text = string.Join(" · ", parts);
        row.Meta.Foreground = row.Error is null
            ? (Brush)FindResource("Brush.TextTertiary")
            : (Brush)FindResource("Brush.Danger");
    }

    /// <summary>#10 骨架屏：账号行 / 任务行 / 角色行先铺与真实行同高的占位块，加载完成后由真实内容替换。</summary>
    private void ShowSkeleton()
    {
        _missionsLoaded = false;
        AccountPanel.Children.Clear();
        MissionPanel.Children.Clear();
        RolePanel.Children.Clear();
        for (var i = 0; i < 3; i++)
        {
            AccountPanel.Children.Add(new Skeleton
            {
                Height = 62, CornerRadius = new CornerRadius(11), Margin = new Thickness(0, 0, 0, 7),
            });
            MissionPanel.Children.Add(new Skeleton
            {
                Height = 34, CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 4, 0, 4),
            });
            RolePanel.Children.Add(new Skeleton
            {
                Height = 44, CornerRadius = new CornerRadius(10), Margin = new Thickness(0, 0, 0, 4),
            });
        }
    }

    private void ShowRolesEmpty(string text)
    {
        RolePanel.Children.Clear();
        TxtRoleBadge.Text = "0 个角色";
        RolePanel.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            Foreground = (Brush)FindResource("Brush.TextTertiary"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 6),
        });
    }

    private void ShowMissionsEmpty(string text, string badge)
    {
        MissionPanel.Children.Clear();
        _missionsLoaded = true;
        TxtMissionBadge.Text = badge;
        MissionPanel.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            Foreground = (Brush)FindResource("Brush.TextTertiary"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 6),
        });
    }

    private void AppendLog(SignLogEntry entry)
    {
        _logs.Add(entry);
        while (_logs.Count > 260) _logs.RemoveAt(0);
        TxtLogCount.Text = _logs.Count.ToString();
        Dispatcher.BeginInvoke(new Action(() => LogScroll.ScrollToEnd()), DispatcherPriority.Background);
    }

    private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        AppendLog(new SignLogEntry { Text = "开始刷新账号与任务状态…", Level = "INFO" });
        await RefreshAllAsync();
    }

    private void BtnRedeem_Click(object sender, RoutedEventArgs e)
    {
        OpenUrlRequested?.Invoke(RedeemUrl);
    }

    private async void BtnAddAccount_Click(object sender, RoutedEventArgs e)
    {
        var window = new AddAccountWindow { Owner = Window.GetWindow(this) };
        if (window.ShowDialog() == true)
        {
            AppendLog(new SignLogEntry { Text = "账号已添加，正在刷新多账号列表…", Level = "OK" });
            await RefreshAllAsync();
        }
    }

    private async void BtnMissionReload_Click(object sender, RoutedEventArgs e)
    {
        if (_account is null) return;
        BtnMissionReload.IsEnabled = false;
        try
        {
            AppendLog(new SignLogEntry { Text = "正在刷新当前账号的米游社任务…", Level = "INFO" });
            await RefreshMissionsInternalAsync();
        }
        finally
        {
            BtnMissionReload.IsEnabled = true;
        }
    }

    private async void BtnRunAll_Click(object sender, RoutedEventArgs e)
    {
        if (_runningAll || _accountRows.Count == 0) return;
        _runningAll = true;
        BtnRunAll.IsEnabled = false;
        BtnAddAccount.IsEnabled = false;
        BtnRefresh.IsEnabled = false;
        foreach (var row in _accountRows) row.Run.IsEnabled = false;
        try
        {
            AppendLog(new SignLogEntry
            {
                Text = $"开始执行 { _accountRows.Count } 个账号的所有任务…",
                Level = "INFO",
            });
            var skipBbs = _accountRows.Where(r => !r.BbsAllOn).Select(r => r.Account.Nickname).ToList();
            if (skipBbs.Count > 0)
                AppendLog(new SignLogEntry
                {
                    Text = $"以下账号已取消勾选「全部频道打卡」，本次跳过频道打卡：{string.Join("、", skipBbs)}",
                    Level = "INFO",
                });
            foreach (var row in _accountRows.ToList())
            {
                if (row.Busy) continue;
                await ExecuteAccountAsync(row, true);
                if (row.BbsAllOn) await BbsAllChannelsAsync(row.Account);
                await Task.Delay(250);
            }
            AppendLog(new SignLogEntry { Text = "所有账号执行完成。", Level = "OK" });
        }
        finally
        {
            _runningAll = false;
            BtnRunAll.IsEnabled = true;
            BtnAddAccount.IsEnabled = true;
            BtnRefresh.IsEnabled = true;
            foreach (var row in _accountRows) row.Run.IsEnabled = true;
        }
    }

    private async void BtnSignAll_Click(object sender, RoutedEventArgs e)
    {
        if (_account is null || _busy) return;
        if (!_currentRoleSignOn)
        {
            AppendLog(new SignLogEntry { Text = "已取消勾选「签到当前账号」，本次未执行账号签到。", Level = "WARN" });
            return;
        }
        BtnSignAll.IsEnabled = false;
        try
        {
            AppendLog(new SignLogEntry { Text = "开始签到当前账号…", Level = "INFO" });
            var skipped = _roleRows.Count(r => !r.Signed && r.Game is not null && r.Include.IsChecked != true);
            if (skipped > 0)
                AppendLog(new SignLogEntry { Text = $"已按勾选跳过 {skipped} 个账号。", Level = "INFO" });
            foreach (var row in _roleRows.Where(r => !r.Signed && !r.Busy && r.Game is not null
                                                     && r.Include.IsChecked == true))
            {
                await SignOneAsync(row);
                await Task.Delay(250);
            }
            var activeRow = _accountRows.FirstOrDefault(r => r.Account.Uid == _account.Uid);
            if (activeRow is not null)
            {
                activeRow.SignedCount = _roleRows.Count(r => r.Signed);
                UpdateAccountMeta(activeRow);
            }
        }
        finally
        {
            BtnSignAll.IsEnabled = true;
        }
    }

    private void BtnClearLog_Click(object sender, RoutedEventArgs e)
    {
        _logs.Clear();
        TxtLogCount.Text = "0";
    }

    /// <summary>米游社各社区频道（gid 与名称取自官方版块表）。</summary>
    private static readonly (int Gid, string Name)[] BbsChannels =
    {
        (5, "大别野"), (2, "原神"), (6, "崩坏：星穹铁道"), (1, "崩坏3"),
        (3, "崩坏学园2"), (4, "未定事件簿"), (8, "绝区零"),
        (9, "崩坏：因缘精灵"), (10, "星布谷地"),
    };

    /// <summary>给某个账号把所有社区频道逐个打一次卡（各频道独立计数，缺 stoken 时中断余下频道）。</summary>
    private async Task<(int Ok, int Failed)> BbsAllChannelsAsync(HoyoAccount account)
    {
        var cookie = account.Cookie;
        if (string.IsNullOrWhiteSpace(cookie))
        {
            AppendLog(new SignLogEntry { Text = $"{account.Nickname}：没有登录态，无法频道打卡。", Level = "WARN" });
            return (0, BbsChannels.Length);
        }

        AppendLog(new SignLogEntry
        {
            Text = $"开始为全部 {BbsChannels.Length} 个社区频道打卡（{account.Nickname}）…",
            Level = "INFO",
        });

        var ok = 0;
        var failed = 0;
        foreach (var (gid, name) in BbsChannels)
        {
            var result = await BbsCheckInWithVerifyAsync(account, cookie, gid);
            foreach (var line in result.Log)
            {
                AppendLog(new SignLogEntry
                {
                    Text = $"{name}：{line.Text}",
                    Level = result.Ok ? "OK" : line.Level,
                });
            }

            if (result.Ok)
            {
                ok++;
            }
            else if (result.Retcode == -1)
            {
                // 缺 stoken：后面每个频道都会是同一句提示，直接停下，避免刷屏
                failed = BbsChannels.Length - ok;
                AppendLog(new SignLogEntry { Text = "缺少 stoken，已中断剩余频道打卡。", Level = "WARN" });
                break;
            }
            else
            {
                failed++;
            }

            await Task.Delay(350);
        }

        AppendLog(new SignLogEntry
        {
            Text = $"全部频道打卡结束：成功 {ok} 个，失败 {failed} 个。",
            Level = failed == 0 ? "OK" : "WARN",
        });
        return (ok, failed);
    }

    /// <summary>给当前账号把所有社区频道逐个打一次卡（按钮入口）。</summary>
    private async void BtnBbsAll_Click(object sender, RoutedEventArgs e)
    {
        if (_account is null || _busy) return;
        if (!_currentBbsAllOn)
        {
            AppendLog(new SignLogEntry { Text = "已取消勾选「全部频道打卡」，本次未执行。", Level = "WARN" });
            return;
        }

        _busy = true;
        BtnBbsAll.IsEnabled = false;
        BtnSignAll.IsEnabled = false;
        try
        {
            await BbsAllChannelsAsync(_account);
        }
        finally
        {
            _busy = false;
            BtnBbsAll.IsEnabled = true;
            BtnSignAll.IsEnabled = true;
        }
    }
}
