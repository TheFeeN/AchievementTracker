using AchievementTracker.Core.Psn;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.Core.Services;

/// <summary>
/// The owner-triggered one-time walk over the ENTIRE cached PSN library
/// (owner direction 30 July 2026: "the safe 90 minute version"): every title
/// whose cached trophy list is absent or predates the v10 group storage gets
/// one full fetch (plus the group-names request when the title has DLC
/// groups), so the whole library carries group data and the cross-platform
/// import can name every Xbox/Steam sibling.
///
/// Budget shape: ~2 requests per fetched title at one title per
/// <see cref="TitleInterval"/> (default 12 s) ≈ 11 requests/minute — under
/// half the community-observed PSN ceiling (~300 per 15 min). Resumable by
/// construction: already-grouped titles are SKIPPED, so cancelling and
/// re-running never re-spends requests. A rate-limited title waits out the
/// (clamped) Retry-After and retries once; dead credentials stop the walk
/// (the standing actionable-auth rule); other failures skip the title and
/// the tally stays honest (the D-M01 rule — never claim complete).
/// </summary>
public sealed class PsnFullTrophySync
{
    public sealed record Tally(int Done, int Total, int Synced, int Skipped, int Failed)
    {
        public string Line =>
            $"{Done} of {Total} ({Synced} synced, {Skipped} already up to date" +
            (Failed > 0 ? $", {Failed} couldn't be reached)" : ")");
    }

    /// <summary>Fetches one title's trophies (defs + earned state).</summary>
    public required Func<string, string, CancellationToken, Task<PsnSnapshot>> FetchTrophies { get; init; }

    /// <summary>Fetches one title's group names/icons.</summary>
    public required Func<string, string, CancellationToken, Task<IReadOnlyList<PsnTrophyGroup>>> FetchGroups { get; init; }

    /// <summary>Cancellation-aware delay seam (checks pump it synchronously).</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } =
        static (interval, ct) => Task.Delay(interval, ct);

    /// <summary>Pace between FETCHED titles; skips cost nothing and wait for nothing.</summary>
    public TimeSpan TitleInterval { get; init; } = TimeSpan.FromSeconds(12);

    /// <summary>Retry-After ceiling — a skewed header must not park the walk for hours.</summary>
    public TimeSpan MaxRetryWait { get; init; } = TimeSpan.FromMinutes(5);

    public async Task<Tally> RunAsync(
        CacheDb cache, string accountId, Action<Tally>? onProgress, CancellationToken ct)
    {
        var games = cache.GetPsnGames(accountId);
        int synced = 0, skipped = 0, failed = 0, done = 0;
        var fetchedAny = false;

        foreach (var game in games)
        {
            ct.ThrowIfCancellationRequested();

            // Skip rule = the resume rule: a cached list that is present, not
            // obviously short, and already group-aware costs zero requests.
            var cached = cache.TryLoadPsnSnapshot(accountId, game.NpCommunicationId);
            if (cached is not null &&
                cached.Defs.Count >= game.Defined.Total &&
                !PsnTrophyGrouping.NeedsGroupHeal(cached.Defs))
            {
                skipped++;
                onProgress?.Invoke(new Tally(++done, games.Count, synced, skipped, failed));
                continue;
            }

            if (fetchedAny) await Delay(TitleInterval, ct).ConfigureAwait(false);
            fetchedAny = true;

            var attemptsLeft = 2;
            while (true)
            {
                try
                {
                    var snapshot = await FetchTrophies(
                        game.NpCommunicationId, game.NpServiceName, ct).ConfigureAwait(false);
                    if (snapshot.Defs.Count > 0)
                        cache.SavePsnSnapshot(accountId, snapshot);

                    if (PsnTrophyGrouping.ShouldGroup(snapshot.Defs) &&
                        PsnTrophyGrouping.NeedsGroupFetch(
                            snapshot.Defs,
                            cache.GetPsnTrophyGroups(accountId, game.NpCommunicationId).Keys))
                    {
                        try
                        {
                            var groups = await FetchGroups(
                                game.NpCommunicationId, game.NpServiceName, ct).ConfigureAwait(false);
                            cache.UpsertPsnTrophyGroups(accountId, game.NpCommunicationId, groups);
                        }
                        catch (PsnApiException ex) when (!ex.Unauthorized)
                        {
                            // Fail-soft: defs (with group ids) are saved; the
                            // names heal via the existing lazy per-open fetch.
                        }
                    }
                    synced++;
                    break;
                }
                catch (PsnApiException ex) when (ex.Unauthorized)
                {
                    throw; // dead credentials: stop ALL automatic traffic
                }
                catch (PsnApiException ex)
                {
                    if (--attemptsLeft > 0 && ex.RetryAfter is { } retry)
                    {
                        var wait = retry > MaxRetryWait ? MaxRetryWait : retry;
                        await Delay(wait, ct).ConfigureAwait(false);
                        continue; // one paced retry for a rate-limited title
                    }
                    failed++;
                    break; // transient/service: skip this title, keep walking
                }
            }
            onProgress?.Invoke(new Tally(++done, games.Count, synced, skipped, failed));
        }
        return new Tally(done, games.Count, synced, skipped, failed);
    }
}
