using CommunityToolkit.Mvvm.ComponentModel;
using System.Windows.Media;

namespace MikoMiko.Models;

/// <summary>绑定的游戏账号（原神 / 星穹铁道 / 绝区零）。</summary>
public sealed partial class GameAccount : ObservableObject
{
    public int GameId { get; set; }
    public string GameBiz { get; set; } = string.Empty;
    public string GameName { get; set; } = string.Empty;
    public string RoleName { get; set; } = string.Empty;
    public string Uid { get; set; } = string.Empty;
    public string Server { get; set; } = string.Empty;
    public string LevelLabel { get; set; } = string.Empty;
    public string Level { get; set; } = string.Empty;
    public string ExtraLabel { get; set; } = string.Empty;
    public string Extra { get; set; } = string.Empty;
    public string AccentHex { get; set; } = "#FF7DA6";
    public string Badge { get; set; } = string.Empty;
    public ImageSource? Logo { get; set; }
    public List<GameStatItem> Stats { get; set; } = new();
    /// <summary>该卡片对应的米游社战绩卡片（他人主页用），保留 role_id / server / region 等原始字段。</summary>
    public Services.MiHoYoLoginService.GameRecordCard? SourceCard { get; set; }
    /// <summary>对方是否在米游社把这款游戏设为公开。</summary>
    public bool IsPublic { get; set; } = true;
    [ObservableProperty] private bool _isVisible = true;

    public string Key => GameId.ToString();

    public bool HasStats => Stats.Count > 0;

    public void SetStats(List<GameStatItem> stats)
    {
        Stats = stats;
        OnPropertyChanged(nameof(Stats));
        OnPropertyChanged(nameof(HasStats));
    }

    public Brush Accent => new SolidColorBrush((Color)System.Windows.Media.ColorConverter.ConvertFromString(AccentHex));
    public Brush AccentSoft => new SolidColorBrush(Color.FromArgb(28, ((SolidColorBrush)Accent).Color.R,
        ((SolidColorBrush)Accent).Color.G, ((SolidColorBrush)Accent).Color.B));
}
