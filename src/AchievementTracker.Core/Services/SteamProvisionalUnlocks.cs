using AchievementTracker.Core.Models;

namespace AchievementTracker.Core.Services;

/// <summary>
/// Keeps locally detected Steam unlocks monotonic while the Web API catches up.
/// Shared state lets the watcher, background sync, and UI reconciliation protect
/// a provisional unlock from an in-flight stale snapshot.
/// </summary>
public sealed class SteamProvisionalUnlocks
{
    private readonly object _gate = new();
    private readonly Dictionary<uint, Dictionary<string, DateTimeOffset>> _pending = [];

    public void Mark(uint appId, string apiName, DateTimeOffset unlockedAt)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(appId, out var achievements))
            {
                achievements = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
                _pending[appId] = achievements;
            }
            achievements.TryAdd(apiName, unlockedAt);
        }
    }

    /// <summary>Clears provisional markers that a raw Steam API response has confirmed.</summary>
    public void Confirm(uint appId, IEnumerable<PlayerAchievement> state)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(appId, out var achievements)) return;
            foreach (var item in state)
            {
                if (item.Unlocked) achievements.Remove(item.ApiName);
            }
            if (achievements.Count == 0) _pending.Remove(appId);
        }
    }

    /// <summary>
    /// Overlays a pending local unlock on stale state used to build or reconcile
    /// the UI while retaining progress values from that state.
    /// </summary>
    public (PlayerAchievement? State, bool IsProvisional) Overlay(
        uint appId, string apiName, PlayerAchievement? state)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(appId, out var achievements) ||
                !achievements.TryGetValue(apiName, out var unlockedAt))
            {
                return (state, false);
            }

            var overlaid = state is null
                ? new PlayerAchievement(apiName, true, unlockedAt)
                : state with
                {
                    Unlocked = true,
                    UnlockTime = state.UnlockTime ?? unlockedAt,
                };
            return (overlaid, true);
        }
    }

    public bool IsPending(uint appId, string apiName)
    {
        lock (_gate)
        {
            return _pending.TryGetValue(appId, out var achievements) && achievements.ContainsKey(apiName);
        }
    }

    /// <summary>App ids still holding unconfirmed local unlocks (0.52.64's sweep source).</summary>
    public IReadOnlyList<uint> PendingAppIds()
    {
        lock (_gate) return [.. _pending.Keys];
    }

    /// <summary>Whether any local unlock for this app still awaits API confirmation.</summary>
    public bool HasPending(uint appId)
    {
        lock (_gate) return _pending.ContainsKey(appId);
    }

    public void Clear()
    {
        lock (_gate) _pending.Clear();
    }
}
