using System.Text;

namespace MikoMiko.Services;

/// <summary>
/// 千星奇域颂愿物品名称表（数据来源：Starward 公开资源 GenshinBeyondGachaInfo.json）。
/// 名称表编译进程序集，旧记录只有 item_id 时也能还原名称和图标首字。
/// </summary>
public static class GenshinBeyondItems
{
    private static readonly object Gate = new();
    private static Dictionary<string, Entry>? _items;

    public sealed class Entry
    {
        public string Name { get; set; } = "";
        public int Rank { get; set; }
        public string Type { get; set; } = "";
    }

    public static bool TryGet(string itemId, out Entry entry)
    {
        EnsureLoaded();
        entry = null!;
        if (string.IsNullOrWhiteSpace(itemId)) return false;
        return _items!.TryGetValue(itemId.Trim(), out entry!);
    }

    /// <summary>返回非空名称；查不到时原样返回。</summary>
    public static string ResolveName(string itemId, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(fallback)) return fallback;
        return TryGet(itemId, out var entry) ? entry.Name : fallback;
    }

    public static string ResolveType(string itemId, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(fallback)) return fallback;
        return TryGet(itemId, out var entry) ? entry.Type : fallback;
    }

    private static void EnsureLoaded()
    {
        if (_items is not null) return;
        lock (Gate)
        {
            if (_items is not null) return;
            var map = new Dictionary<string, Entry>(StringComparer.Ordinal);
            foreach (var line in GenshinBeyondItemData.Raw.Split('\n'))
            {
                var parts = line.Trim().Split('|');
                if (parts.Length < 4 || !long.TryParse(parts[0], out var id)) continue;
                map[id.ToString()] = new Entry
                {
                    Name = parts[1],
                    Rank = int.TryParse(parts[2], out var rank) ? rank : 0,
                    Type = parts[3],
                };
            }
            _items = map;
        }
    }
}
