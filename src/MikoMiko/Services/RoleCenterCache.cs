using System.IO;
using System.Linq;
using System.Text.Json;
using MikoMiko.Models;

namespace MikoMiko.Services;

/// <summary>
/// 角色中心本地缓存：按「米游社账号 + 游戏」分文件落盘，账号页整份数据（统计 / 我的角色 / 便笺）
/// 与单个角色详情分开存，都带写入时间戳。打开页面时先读缓存直出，再由后台刷新替换。
/// 目录：&lt;数据目录&gt;\cache\role-center\&lt;米游社账号&gt;\
/// </summary>
public static class RoleCenterCache
{
    /// <summary>缓存新鲜期：超过 30 分钟页面仍然直接出缓存，但会标记「正在后台刷新」。</summary>
    public static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(30);

    /// <summary>超过 7 天的缓存不再当作当前数据展示（界面上会走网络读取）。</summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    public sealed class ProfileEntry
    {
        public DateTime SavedUtc { get; set; }
        public string AccountUid { get; set; } = string.Empty;
        public string GameKey { get; set; } = string.Empty;
        public double FetchMs { get; set; }
        public ShowcaseProfile? Profile { get; set; }
    }

    public sealed class CharacterEntry
    {
        public DateTime SavedUtc { get; set; }
        public string GameKey { get; set; } = string.Empty;
        public string CharacterId { get; set; } = string.Empty;
        public ShowCharacter? Character { get; set; }
    }

    /// <summary>
    /// 缓存根目录（便于排查：资源管理器可直接打开）。
    /// other=true 时使用独立的「他人战绩」根目录 role-center-others，
    /// 与本人账号缓存物理隔离，绝不可能写进自己账号的子目录。
    /// </summary>
    public static string RootPath(bool other = false)
    {
        var dir = Path.Combine(SettingsService.CacheDirectory, other ? "role-center-others" : "role-center");
        TryCreate(dir);
        return dir;
    }

    /// <summary>某个米游社账号的缓存目录。</summary>
    public static string AccountPath(string accountUid, bool other = false)
    {
        var dir = Path.Combine(RootPath(other), Safe(accountUid));
        TryCreate(dir);
        return dir;
    }

    /// <summary>缓存该账号在某款游戏的账号页数据。</summary>
    public static void SaveProfile(string accountUid, string gameKey, ShowcaseProfile profile, double fetchMs = 0, bool other = false)
    {
        if (profile is null || string.IsNullOrWhiteSpace(accountUid) || string.IsNullOrWhiteSpace(gameKey)) return;
        try
        {
            var entry = new ProfileEntry
            {
                SavedUtc = DateTime.UtcNow,
                AccountUid = accountUid,
                GameKey = gameKey,
                FetchMs = Math.Round(fetchMs, 1),
                Profile = profile,
            };
            File.WriteAllText(ProfileFile(accountUid, gameKey, other), JsonSerializer.Serialize(entry));
        }
        catch
        {
            // 缓存写失败不影响页面。
        }
    }

    /// <summary>读该账号在某款游戏的账号页缓存（不做新鲜度过滤，age 交给调用方判断）。</summary>
    public static bool TryLoadProfile(string accountUid, string gameKey, out ProfileEntry entry, out TimeSpan age, bool other = false)
    {
        entry = new ProfileEntry();
        age = TimeSpan.MaxValue;
        if (string.IsNullOrWhiteSpace(accountUid) || string.IsNullOrWhiteSpace(gameKey)) return false;
        try
        {
            var path = ProfileFile(accountUid, gameKey, other);
            if (!File.Exists(path)) return false;
            var parsed = JsonSerializer.Deserialize<ProfileEntry>(File.ReadAllText(path));
            if (parsed?.Profile is null) return false;
            age = DateTime.UtcNow - parsed.SavedUtc;
            if (age < TimeSpan.Zero || age > MaxAge) return false;
            // 缓存里的账号/游戏必须与请求一致，避免串号。
            if (!string.Equals(parsed.AccountUid, accountUid, StringComparison.Ordinal)) return false;
            if (!string.Equals(parsed.GameKey, gameKey, StringComparison.Ordinal)) return false;
            entry = parsed;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>该账号在这款游戏是否已有 30 分钟内的缓存（预取时用来决定要不要再拉一次）。</summary>
    public static bool IsFresh(string accountUid, string gameKey, TimeSpan? maxAge = null, bool other = false)
        => TryLoadProfile(accountUid, gameKey, out _, out var age, other) && age <= (maxAge ?? FreshFor);

    /// <summary>缓存单个角色详情（原神 character/detail 这类按角色拉的补充字段）。</summary>
    public static void SaveCharacter(string accountUid, string gameKey, ShowCharacter character, bool other = false)
    {
        if (character is null || string.IsNullOrWhiteSpace(character.Id)) return;
        try
        {
            var entry = new CharacterEntry
            {
                SavedUtc = DateTime.UtcNow,
                GameKey = gameKey,
                CharacterId = character.Id,
                Character = character,
            };
            File.WriteAllText(CharacterFile(accountUid, gameKey, character.Id, other), JsonSerializer.Serialize(entry));
        }
        catch
        {
        }
    }

    /// <summary>读单个角色详情缓存。</summary>
    public static bool TryLoadCharacter(string accountUid, string gameKey, string characterId, out CharacterEntry entry, out TimeSpan age, bool other = false)
    {
        entry = new CharacterEntry();
        age = TimeSpan.MaxValue;
        if (string.IsNullOrWhiteSpace(characterId)) return false;
        try
        {
            var path = CharacterFile(accountUid, gameKey, characterId, other);
            if (!File.Exists(path)) return false;
            var parsed = JsonSerializer.Deserialize<CharacterEntry>(File.ReadAllText(path));
            if (parsed?.Character is null) return false;
            age = DateTime.UtcNow - parsed.SavedUtc;
            if (age < TimeSpan.Zero || age > MaxAge) return false;
            entry = parsed;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>切换账号 / 退出登录时清掉该账号的全部缓存，避免把上一个号的数据显示给下一个号。</summary>
    public static void ClearAccount(string accountUid, bool other = false)
    {
        if (string.IsNullOrWhiteSpace(accountUid)) return;
        try
        {
            var dir = Path.Combine(RootPath(other), Safe(accountUid));
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
        }
    }

    /// <summary>清掉全部账号的缓存（调试用）。</summary>
    public static void ClearAll()
    {
        try
        {
            if (Directory.Exists(RootPath(false))) Directory.Delete(RootPath(false), recursive: true);
            if (Directory.Exists(RootPath(true))) Directory.Delete(RootPath(true), recursive: true);
        }
        catch
        {
        }
    }

    private static string ProfileFile(string accountUid, string gameKey, bool other)
        => Path.Combine(AccountPath(accountUid, other), Safe(gameKey) + ".json");

    private static string CharacterFile(string accountUid, string gameKey, string characterId, bool other)
        => Path.Combine(AccountPath(accountUid, other), Safe(gameKey) + "-char-" + Safe(characterId) + ".json");

    private static string Safe(string? raw)
    {
        var text = raw ?? string.Empty;
        var safe = new string(text.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
        return safe.Length == 0 ? "_" : safe;
    }

    private static void TryCreate(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch
        {
        }
    }
}
