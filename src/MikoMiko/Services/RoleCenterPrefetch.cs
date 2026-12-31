using System.Diagnostics;
using System.IO;
using System.Linq;

namespace MikoMiko.Services;

/// <summary>
/// 角色中心后台预取：登录成功后、软件冷启动后各静默跑一轮，把「所有已绑定游戏」的账号页数据
/// 写进 <see cref="RoleCenterCache"/>，打开详情页就能先出缓存、再无缝换成最新数据。
/// 全程不弹窗、不阻塞 UI；失败（含 1034 风控）只写日志，绝不清空已有缓存。
/// </summary>
public static class RoleCenterPrefetch
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>后台预取不弹极验：遇到风控直接放弃这一款，等用户真正打开页面时再处理。</summary>
    private static Func<string, Task<(string? Header, string? Message)>> SilentSolver
        => _ => Task.FromResult<(string?, string?)>((null, "后台预取跳过人机验证"));

    public static bool IsRunning { get; private set; }
    public static DateTime? LastFinishedUtc { get; private set; }
    public static string LastSummary { get; private set; } = string.Empty;

    /// <summary>预取日志（失败原因、耗时），便于验收时核对。</summary>
    public static string LogPath => Path.Combine(Path.GetTempPath(), "role-prefetch.txt");

    /// <summary>
    /// 安排一次后台预取。延迟是为了不在窗口首帧 / 刚登录的瞬间抢带宽（默认 6 秒）。
    /// </summary>
    public static void Schedule(string? cookie, string reason, int delayMs = 6000)
    {
        if (string.IsNullOrWhiteSpace(cookie)) return;
        var snapshot = cookie!;
        _ = Task.Run(async () =>
        {
            try
            {
                if (delayMs > 0) await Task.Delay(delayMs).ConfigureAwait(false);
                await RunAsync(snapshot, reason).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"{reason}: 预取异常 {ex.GetType().Name}: {ex.Message}");
            }
        });
    }

    /// <summary>跑一轮预取：账号页数据逐游戏入库，随后预热首屏角色详情。</summary>
    public static async Task RunAsync(string cookie, string reason)
    {
        if (string.IsNullOrWhiteSpace(cookie)) return;
        if (!await Gate.WaitAsync(0).ConfigureAwait(false))
        {
            Log($"{reason}: 已有一轮预取在跑，跳过");
            return;
        }

        IsRunning = true;
        var total = Stopwatch.StartNew();
        var saved = 0;
        var failed = 0;
        var skipped = 0;
        try
        {
            var accountUid = RoleAccountService.AccountUid(cookie);
            if (accountUid.Length == 0)
            {
                Log($"{reason}: Cookie 里没有账号 ID，跳过");
                return;
            }

            Log($"{reason}: 开始 account={accountUid}");
            var (ok, cards, cardError) = await new MiHoYoLoginService()
                .GetRecordCardsWithStateAsync(cookie, accountUid).ConfigureAwait(false);
            if (!ok)
            {
                Log($"{reason}: 取战绩卡片失败 {cardError}");
                failed++;
                return;
            }

            var bound = cards.Where(c => c.HasRole && !string.IsNullOrWhiteSpace(c.RoleUid))
                .Select(c => (Card: c, GameKey: RoleAccountService.GameKeyOf(c)))
                .Where(x => !string.IsNullOrWhiteSpace(x.GameKey))
                .GroupBy(x => x.GameKey)
                .Select(g => g.First())
                .ToList();
            Log($"{reason}: 已绑定游戏 {bound.Count} 款（{string.Join('/', bound.Select(b => b.GameKey))}）");

            foreach (var item in bound)
            {
                if (RoleCenterCache.IsFresh(accountUid, item.GameKey))
                {
                    skipped++;
                    Log($"{reason}: {item.GameKey} 缓存仍在 30 分钟内，跳过");
                    continue;
                }

                var sw = Stopwatch.StartNew();
                try
                {
                    var (profile, error) = await RoleAccountService
                        .FetchAsync(item.GameKey, cookie, SilentSolver)
                        .ConfigureAwait(false);
                    sw.Stop();
                    if (profile is null)
                    {
                        failed++;
                        Log($"{reason}: {item.GameKey} 预取失败 {sw.ElapsedMilliseconds}ms {error}");
                        continue;
                    }

                    RoleCenterCache.SaveProfile(accountUid, item.GameKey, profile, sw.ElapsedMilliseconds);
                    saved++;
                    Log($"{reason}: {item.GameKey} 入库 {profile.Facts.Count} 项统计 / {profile.Characters.Count} 位角色 {sw.ElapsedMilliseconds}ms src={profile.Source}");

                    // 角色详情预热：先首屏 6 个（原神走 character/detail），其余留给用户按需。
                    await WarmCharactersAsync(accountUid, item.GameKey, profile, cookie, reason).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    failed++;
                    Log($"{reason}: {item.GameKey} 异常 {ex.GetType().Name}: {ex.Message}");
                }
            }

            LastSummary = $"入库 {saved} / 失败 {failed} / 跳过 {skipped} · {total.ElapsedMilliseconds}ms";
            Log($"{reason}: 完成 {LastSummary}");
        }
        finally
        {
            total.Stop();
            LastFinishedUtc = DateTime.UtcNow;
            IsRunning = false;
            Gate.Release();
        }
    }

    /// <summary>
    /// 角色详情预热：官方 character/detail 只有原神有；其余游戏的角色属性随角色列表一起返回，
    /// 已在账号页缓存里，不需要额外请求。这里只补原神首屏 6 个角色，失败静默。
    /// </summary>
    private static async Task WarmCharactersAsync(string accountUid, string gameKey, Models.ShowcaseProfile profile, string cookie, string reason)
    {
        if (!string.Equals(gameKey, "genshin", StringComparison.Ordinal)) return;
        var server = profile.ServerCode;
        if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(profile.Uid)) return;

        var targets = profile.Characters
            .Where(c => !c.HasArtifacts || string.IsNullOrWhiteSpace(c.SplashUrl))
            .Take(6)
            .ToList();
        if (targets.Count == 0) return;

        var done = 0;
        foreach (var character in targets)
        {
            var cached = RoleCenterCache.TryLoadCharacter(accountUid, gameKey, character.Id, out _, out var age)
                         && age <= RoleCenterCache.FreshFor;
            if (cached) continue;
            var sw = Stopwatch.StartNew();
            try
            {
                var (detail, error) = await RoleAccountService
                    .FetchGenshinDetailAsync(profile.Uid, server, cookie, character.Id, SilentSolver)
                    .ConfigureAwait(false);
                sw.Stop();
                if (detail is null)
                {
                    Log($"{reason}: 角色详情 {character.Name}({character.Id}) 失败 {sw.ElapsedMilliseconds}ms {error}");
                    continue;
                }

                RoleCenterCache.SaveCharacter(accountUid, gameKey, detail);
                done++;
                Log($"{reason}: 角色详情 {character.Name}({character.Id}) 入库 {sw.ElapsedMilliseconds}ms 圣遗物={detail.Artifacts.Count}");
            }
            catch (Exception ex)
            {
                sw.Stop();
                Log($"{reason}: 角色详情 {character.Name} 异常 {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (done > 0) Log($"{reason}: {gameKey} 角色详情预热 {done}/{targets.Count}");
    }

    internal static void Log(string message)
    {
        try
        {
            File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }
}
