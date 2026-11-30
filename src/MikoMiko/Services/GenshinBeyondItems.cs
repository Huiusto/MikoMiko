using System.IO;
using System.Text.Json;

namespace MikoMiko.Services;

/// <summary>
/// 千星奇域颂愿物品名称表（数据来源：Starward 公开资源 GenshinBeyondGachaInfo.json）。
/// 颂愿接口历史版本的记录只带回 item_id，名称字段可能为空；
/// 用这张本地表兜底，旧记录无需重新同步也能显示名称和图标首字。
/// </summary>
public static class GenshinBeyondItems
{
    private static readonly object Gate = new();
    private static Dictionary<string, Entry>? _items;
    private static bool _loaded;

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
        if (_loaded) return;
        lock (Gate)
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                var uri = new Uri("pack://application:,,,/Assets/Data/GenshinBeyondGachaItems.json", UriKind.Absolute);
                using var stream = System.Windows.Application.GetResourceStream(uri)?.Stream;
                if (stream is null) return;
                using var reader = new StreamReader(stream);
                var list = JsonSerializer.Deserialize<List<EntryJson>>(reader.ReadToEnd());
                var map = new Dictionary<string, Entry>(StringComparer.Ordinal);
                if (list is null) return;
                foreach (var item in list)
                {
                    if (item.Id <= 0 || string.IsNullOrWhiteSpace(item.Name)) continue;
                    map[item.Id.ToString()] = new Entry { Name = item.Name, Rank = item.Rank, Type = item.Type };
                }
                _items = map;
            }
            catch
            {
                _items = new Dictionary<string, Entry>(StringComparer.Ordinal);
            }
        }
    }

    private sealed class EntryJson
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public int Rank { get; set; }
        public string Type { get; set; } = "";
    }
}
