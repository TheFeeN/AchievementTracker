namespace AchievementTracker.Core.Xbox;

/// <summary>One side of the "which game are you playing?" choice: a title id and its display name.</summary>
public sealed record XboxGameChoice(string TitleId, string Name);

/// <summary>
/// Decides which of several simultaneously active Xbox titles is THE game being played: the
/// one the now-playing banner names, the status line describes, the toast announces and the
/// session recorder tracks (0.54.35), and lets the owner overrule it (0.54.36).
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
/// a newer game started would still win — presence alone cannot tell that from a real relaunch.
/// </para>
/// <para>
/// <b>The owner's override (0.54.36, his design: "a pop up that i can click to say 'which game
/// are you actively playing?'").</b> Whenever two or more titles are confirmed at once the others
/// are exposed as <see cref="Alternatives"/>, which the view model turns into the question toast
/// and the banner line. <see cref="Pin"/> makes his pick the primary for as long as it stays
/// listed beside another title; the pin clears on its own the moment either side leaves, and the
/// sole-active rule takes over. A pin never outlives the overlap it answered.
/// </para>
/// <para>
/// <b>Held records are retention, not sightings.</b> The watcher re-attaches a title whose
/// disappearance is not yet confirmed, marked <see cref="XboxActiveTitle.Held"/>. Such a record
/// keeps the title's arrival and does not advance its consecutive-read count: without that, a
/// one-read flap would be "confirmed" by its own hold on the very next read and win — the exact
/// case this class exists to stop. A held record is never an alternative either: the service has
/// just said it is gone, so offering it as "also active" would contradict the read.
/// </para>
/// <para>
/// Pure and single-threaded: the view model calls <see cref="Observe"/> once per presence report
/// on the UI thread, and the checks drive it with the sequences from the owner's log.
/// </para>
/// </remarks>
public sealed class XboxPrimaryTitle
{
    /// <summary>Consecutive reads a title must be reported on before it can become primary while
    /// another title already is, or be offered as an alternative to it.</summary>
    public const int ConfirmReads = 2;

    private sealed class Sighting
    {
        public long Arrival;
        public int Consecutive;
    }

    private readonly Dictionary<string, Sighting> _seen = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _deferred = [];
    private readonly List<XboxActiveTitle> _alternatives = [];
    private IReadOnlyList<XboxActiveTitle> _lastActive = [];
    private long _read;
    private string? _pinned;

    /// <summary>The primary title id after the last <see cref="Observe"/> or <see cref="Pin"/>, or null when nothing is active.</summary>
    public string? PrimaryId { get; private set; }

    /// <summary>The owner's pinned choice while its overlap lasts, otherwise null.</summary>
    public string? PinnedId => _pinned;

    /// <summary>
    /// Titles reported on the last read that were held back because they are not yet confirmed
    /// while another title is primary — for diagnostics, so a deferral is visible in the log.
    /// </summary>
    public IReadOnlyList<string> Deferred => _deferred;

    /// <summary>
    /// The other CONFIRMED, currently reported (not held) titles beside the primary — the
    /// candidates for "which game are you playing?". Empty whenever there is nothing to ask.
    /// </summary>
    public IReadOnlyList<XboxActiveTitle> Alternatives => _alternatives;

    /// <summary>
    /// Records one presence report and returns the title to treat as primary, or null when the
    /// report lists nothing active.
    /// </summary>
    public XboxActiveTitle? Observe(IReadOnlyList<XboxActiveTitle> active)
    {
        ArgumentNullException.ThrowIfNull(active);
        _read++;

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

        _lastActive = active;
        return Select(active);
    }

    /// <summary>
    /// The owner's answer to "which game are you playing?": makes <paramref name="titleId"/> the
    /// primary for as long as it stays listed beside another title, and returns the new primary.
    /// Returns null, and pins nothing, when the title is not in the last report — the overlap it
    /// would have answered is already over.
    /// </summary>
    public XboxActiveTitle? Pin(string titleId)
    {
        ArgumentNullException.ThrowIfNull(titleId);
        if (_lastActive.Count < 2
            || !_lastActive.Any(t => t.TitleId.Equals(titleId, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }
        _pinned = titleId;
        return Select(_lastActive);
    }

    /// <summary>Forgets every sighting and any pin — the watcher is being rebuilt, so the next report is a first read.</summary>
    public void Reset()
    {
        _seen.Clear();
        _deferred.Clear();
        _alternatives.Clear();
        _lastActive = [];
        _read = 0;
        _pinned = null;
        PrimaryId = null;
    }

    /// <summary>Chooses the primary and the alternatives from the current sightings, without counting a read.</summary>
    private XboxActiveTitle? Select(IReadOnlyList<XboxActiveTitle> active)
    {
        _deferred.Clear();
        _alternatives.Clear();

        if (active.Count == 0)
        {
            _pinned = null;
            PrimaryId = null;
            return null;
        }
        if (active.Count == 1)
        {
            // Nothing to resolve, and an overlap that has ended releases its pin.
            _pinned = null;
            PrimaryId = active[0].TitleId;
            return active[0];
        }

        XboxActiveTitle? best = null;
        if (_pinned is not null)
        {
            best = active.FirstOrDefault(t => t.TitleId.Equals(_pinned, StringComparison.OrdinalIgnoreCase));
            if (best is null) _pinned = null;   // the pinned title left: the overlap is over
        }

        if (best is null)
        {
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
        }

        PrimaryId = best!.TitleId;
        foreach (var title in active)
        {
            if (title.Held || title.TitleId.Equals(PrimaryId, StringComparison.OrdinalIgnoreCase)) continue;
            if (_seen[title.TitleId].Consecutive >= ConfirmReads) _alternatives.Add(title);
        }
        return best;
    }
}
