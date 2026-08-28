using AchievementTracker.Core.Models;

namespace AchievementTracker.Core.Steam;

/// <summary>
/// The player's achievement state for one app, read from the Steam client's own local
/// files (0.54.16, Steam local mode). Two sources, merged: the librarycache JSON carries
/// state with display text and real unlock times, and the binary stat store carries
/// achieved bits (with times when Steam stored them) that are written on time even when
/// the librarycache rewrite lags. Both are undocumented client internals and every read
/// fails soft — so the merge distinguishes "no source said anything" (null: this PC knows
/// nothing about the game) from a genuine, possibly partial, list. Callers present an
/// absent entry as locked the same way a live response's achieved=0 renders, but the null
/// return is what keeps a game with no local data honest ("not tracked on this PC yet")
/// instead of fabricating a 0-of-N the account may contradict on another device.
/// </summary>
public static class SteamLocalData
{
    public static IReadOnlyList<PlayerAchievement>? TryReadState(
        LocalSteamPaths paths, long? accountId, uint appId)
    {
        var byName = new Dictionary<string, PlayerAchievement>(StringComparer.OrdinalIgnoreCase);
        foreach (var local in LocalSteamFiles.ParseAppCache(paths.AppCachePath(appId)))
        {
            byName[local.ApiName] = new PlayerAchievement(
                local.ApiName, local.Achieved, local.UnlockedAt,
                DisplayName: local.Name.Length > 0 ? local.Name : null,
                Description: local.Description.Length > 0 ? local.Description : null);
        }

        // The binary store only lists ACHIEVED bits, so it can add or confirm an unlock
        // but never claims "locked" — a bin-only game with nothing achieved deliberately
        // still reads as null below (withhold rather than fabricate).
        if (accountId is { } acct)
        {
            var schema = UserGameStatsFiles.ReadSchemaAchievementMap(
                paths.UserGameStatsSchemaPath(appId));
            foreach (var unlock in UserGameStatsFiles.ReadAchievedAchievements(
                         paths.UserGameStatsPath(acct, appId), schema))
            {
                byName[unlock.ApiName] = byName.TryGetValue(unlock.ApiName, out var existing)
                    ? existing with { Unlocked = true, UnlockTime = existing.UnlockTime ?? unlock.UnlockedAt }
                    : new PlayerAchievement(unlock.ApiName, true, unlock.UnlockedAt);
            }
        }

        return byName.Count > 0 ? byName.Values.ToList() : null;
    }
}

/// <summary>
/// The instance handle local mode threads through the provider and the library walk: one
/// account's local Steam client files, located lazily on every read because Steam may start
/// (or the files may first appear) after the app did. The locate function is the test seam —
/// production uses the registry-backed <see cref="LocalSteamFiles.TryLocate"/>; checks point
/// it at a fixture directory. Null from <see cref="TryReadState"/> means "this PC knows
/// nothing about the game", which callers must keep distinct from an empty account.
/// </summary>
public sealed class SteamLocalSource(string steamId64, Func<string, LocalSteamPaths?>? locate = null)
{
    private readonly Func<string, LocalSteamPaths?> _locate = locate ?? LocalSteamFiles.TryLocate;

    public IReadOnlyList<PlayerAchievement>? TryReadState(uint appId) =>
        _locate(steamId64) is { } paths
            ? SteamLocalData.TryReadState(paths, LocalSteamFiles.TryGetAccountId(steamId64), appId)
            : null;
}
