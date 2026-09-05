namespace AchievementTracker.Core.Xbox;

/// <summary>
/// Decides which of several simultaneously active Xbox titles is THE game being played: the
/// one the now-playing banner names, the status line describes, the toast announces and the
/// session recorder tracks (0.54.35).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists (owner-reported 5 September 2026, playing Warhammer 40,000: Space Marine 2
/// on PC).</b> Until 0.54.34 the primary was simply <c>presence.ActiveTitles[0]</c>, the first
/// title the service listed, and the service lists the OLDER title first. His PC presence kept
/// naming Microsoft Mahjong — a title he had closed half an hour earlier and, in his words, was
/// "100% not open in the background" — as Active beside the game he was really playing, and even
/// re-listed it for a single read after it had dropped out. Each time, the first-listed rule made
/// Mahjong the primary: the banner flipped, and because the session recorder ends a session the
/// moment a different game is reported, his Warhammer session was cut in two and a Mahjong
/// session nobody played was created.
/// </para>
/// <para>
/// <b>The rule: the newest CONFIRMED arrival wins.</b> A title becomes eligible only once it has
/// been reported on <see cref="ConfirmReads"/> consecutive reads, the same "confirm before
/// believing" stance the watcher takes on a quit. Among the eligible titles the one that arrived
/// most recently is primary; the service order breaks ties, so a first read that already lists
/// several titles behaves exactly as before. A title that is the only active one is primary at
/// once — there is nothing to resolve. The current primary stays eligible for as long as it is
/// listed, so an unconfirmed newcomer never displaces it. Consequences, in the owner's terms:
/// a title the service flaps in for one read never flips anything; a game he genuinely launches
/// beside a running one takes over one read later (about a minute at the base cadence, seconds
/// inside an attention window); a stale title that the service keeps listing for two reads after
/// a newer game started would still win — presence alone cannot tell that from a real relaunch,
/// which is what the owner's "which game are you playing?" popup (the second half of this work)
/// is for.
/// </para>
/// <para>
/// <b>Held records are retention, not sightings.</b> The watcher re-attaches a title whose
/// disappearance is not yet confirmed, marked <see cref="XboxActiveTitle.Held"/>. Such a record
/// keeps the title's arrival and does not advance its consecutive-read count: without that, a
/// one-read flap would be "confirmed" by its own hold on the very next read and win — the exact
/// case this class exists to stop.
/// </para>
/// <para>
/// Pure and single-threaded: the view model calls <see cref="Observe"/> once per presence report
/// on the UI thread, and the checks drive it with the sequences from the owner's log.
/// </para>
/// </remarks>
public sealed class XboxPrimaryTitle
{
    /// <summary>Consecutive reads a title must be reported on before it can become primary while
    /// another title already is.</summary>
    public const int ConfirmReads = 2;

    private sealed class Sighting
    {
        public long Arrival;
        public int Consecutive;
    }

    private readonly Dictionary<string, Sighting> _seen = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _deferred = [];
    private long _read;

    /// <summary>The primary title id after the last <see cref="Observe"/>, or null when nothing is active.</summary>
    public string? PrimaryId { get; private set; }

    /// <summary>
    /// Titles reported on the last read that were held back because they are not yet confirmed
    /// while another title is primary — for diagnostics, so a deferral is visible in the log.
    /// </summary>
    public IReadOnlyList<string> Deferred => _deferred;

    /// <summary>
    /// Records one presence report and returns the title to treat as primary, or null when the
    /// report lists nothing active.
    /// </summary>
    public XboxActiveTitle? Observe(IReadOnlyList<XboxActiveTitle> active)
    {
        ArgumentNullException.ThrowIfNull(active);
        _read++;
        _deferred.Clear();

        foreach (var title in active)
        {
            if (_seen.TryGetValue(title.TitleId, out var sighting))
            {
                if (!title.Held) sighting.Consecutive++;
            }
            else
            {
                _seen[title.TitleId] = new Sighting { Arrival = _read, Consecutive = title.Held ? 0 : 1 };
            }
        }
        foreach (var gone in _seen.Keys
                     .Where(id => !active.Any(t => t.TitleId.Equals(id, StringComparison.OrdinalIgnoreCase)))
                     .ToList())
        {
            _seen.Remove(gone);
        }

        if (active.Count == 0)
        {
            PrimaryId = null;
            return null;
        }
        if (active.Count == 1)
        {
            PrimaryId = active[0].TitleId;
            return active[0];
        }

        XboxActiveTitle? best = null;
        long bestArrival = -1;
        foreach (var title in active)
        {
            var sighting = _seen[title.TitleId];
            var eligible = sighting.Consecutive >= ConfirmReads
                || title.TitleId.Equals(PrimaryId, StringComparison.OrdinalIgnoreCase);
            if (!eligible)
            {
                _deferred.Add(title.TitleId);
                continue;
            }
            // Strictly greater: on equal arrivals the service order stands.
            if (sighting.Arrival > bestArrival)
            {
                best = title;
                bestArrival = sighting.Arrival;
            }
        }
        if (best is null)
        {
            // Nothing confirmed and no primary yet — a first read that already lists several
            // titles. Newest arrival, service order on ties: the pre-0.54.35 behaviour. A held
            // record is retention, not a sighting, so it yields to any fresh one here too.
            _deferred.Clear();
            var fresh = active.Where(t => !t.Held).ToList();
            IEnumerable<XboxActiveTitle> pool = fresh.Count > 0 ? fresh : active;
            foreach (var title in pool)
            {
                var sighting = _seen[title.TitleId];
                if (sighting.Arrival > bestArrival)
                {
                    best = title;
                    bestArrival = sighting.Arrival;
                }
            }
        }
        PrimaryId = best!.TitleId;
        return best;
    }

    /// <summary>Forgets every sighting — the watcher is being rebuilt, so the next report is a first read.</summary>
    public void Reset()
    {
        _seen.Clear();
        _deferred.Clear();
        _read = 0;
        PrimaryId = null;
    }
}
