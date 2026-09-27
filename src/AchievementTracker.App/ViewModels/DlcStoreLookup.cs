using AchievementTracker.Core.Services;
using AchievementTracker.Core.Steam;

namespace AchievementTracker.App.ViewModels;

/// <summary>
/// The DLC sorter's store half, shared by the Steam and Xbox panes (0.54.52, sorter stage 2):
/// the Steam store's DLC list for an app and the newest entries' blurbs, and the proposal
/// (<see cref="DlcSorter.Plan"/>) built from them. Moved here from <c>MainViewModel</c>
/// unchanged, so the Xbox pane could ask the same questions of a title's Steam twin.
/// </summary>
/// <remarks>
/// 0.54.46: the store's answers are kept for the session, so a second opening (after X, or
/// after a failed first try) costs no calls and cannot be throttled into a blank sorter. Only
/// ANSWERS are kept: a list or blurb that did not arrive is asked for again next time. One
/// instance serves both panes (the main view model hands its own to the Xbox pane), so a game
/// opened on either side pays for its list once.
/// </remarks>
internal sealed class DlcStoreLookup
{
    /// <summary>Test seam: the store's DLC list (one keyless call).</summary>
    internal Func<uint, Task<IReadOnlyList<StoreDlc>?>> ListFetcher { get; set; } =
        appId => new SteamStoreCatalog(App.Http).GetDlcListAsync(appId);

    /// <summary>Test seam: a DLC's store blurb, for the names it introduces.</summary>
    internal Func<uint, Task<string?>> BlurbFetcher { get; set; } =
        appId => new SteamStoreCatalog(App.Http).GetShortDescriptionAsync(appId);

    /// <summary>How many DLC blurbs one sorting session may fetch; older entries match by name only.</summary>
    internal const int MaxBlurbLookups = 24;

    /// <summary>How long a kept DLC list is trusted (STM-18, code review 26 September 2026, the
    /// approved default): the app lives in the tray for days, and a list kept for the whole run
    /// never learned of a DLC released after the first opening.</summary>
    internal static readonly TimeSpan ListLifetime = TimeSpan.FromHours(24);

    /// <summary>Test seam: the clock the list's age is read from.</summary>
    internal Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;

    private readonly Dictionary<uint, (IReadOnlyList<StoreDlc> List, DateTimeOffset At)> _lists = [];
    private readonly Dictionary<uint, string> _blurbs = [];

    /// <summary>
    /// The store's DLC list for an app: the session's answer, or one call. <b>Null</b> when the
    /// store did not answer, which is logged as a Warning under <paramref name="platform"/>
    /// (0.54.46: a store that did not answer is not a game with no DLC, and the old path opened
    /// a blank sorter and wrote no log line); the caller says so and opens nothing.
    /// </summary>
    internal async Task<IReadOnlyList<StoreDlc>?> ListAsync(uint appId, string platform)
    {
        var hasKept = _lists.TryGetValue(appId, out var kept);
        if (hasKept && Now() - kept.At < ListLifetime) return kept.List;
        var store = await ListFetcher(appId);
        if (store is null)
        {
            if (hasKept)
            {
                // An old list beats a blank sorter (the 0.54.46 reason the list is kept at all).
                DiagnosticLog.Current.WriteNote(platform, "Store.DlcList",
                    "The store's DLC list did not arrive, so the sorter used the list from its last answer.",
                    severity: "Warning");
                return kept.List;
            }
            DiagnosticLog.Current.WriteNote(platform, "Store.DlcList",
                "The store's DLC list did not arrive, so the sorter did not open; the next opening asks again.",
                severity: "Warning");
            return null;
        }
        _lists[appId] = (store, Now());
        return store;
    }

    /// <summary>
    /// The proposal for the rows: the window rule needs no blurbs, so the plan is built once
    /// from names and dates; only when that does not settle every row are the newest entries'
    /// blurbs fetched (the ones a back catalogue is most likely to be missing) and the plan
    /// rebuilt with them.
    /// </summary>
    internal async Task<DlcSortPlan> PlanAsync(
        IReadOnlyList<DlcSortRow> rows, IReadOnlyList<StoreDlc> store, string gameName,
        DlcSortScope scope, string platform)
    {
        var candidates = store
            .Select(d => new DlcSortCandidate(d.Id, d.Name, d.Released, null))
            .ToList();
        var freshKeys = scope.FreshKeys.Count == 0 ? null : scope.FreshKeys;
        var plan = DlcSorter.Plan(rows, candidates, gameName, scope.WindowStart, scope.WindowEnd, freshKeys);
        if (rows.Count == 0 || (plan.Sections.Count == 1 && plan.Unsorted.Count == 0)) return plan;

        var withBlurbs = new List<DlcSortCandidate>(candidates.Count);
        var newest = candidates.OrderByDescending(c => c.Released ?? DateTimeOffset.MinValue).ToList();
        var asked = 0;
        var missed = 0;
        for (var i = 0; i < newest.Count; i++)
        {
            var c = newest[i];
            if (i >= MaxBlurbLookups)
            {
                withBlurbs.Add(c);
                continue;
            }
            if (!_blurbs.TryGetValue(c.Id, out var blurb))
            {
                asked++;
                blurb = await BlurbFetcher(c.Id);
                if (blurb is null) missed++;
                else _blurbs[c.Id] = blurb;
            }
            withBlurbs.Add(c with { Description = blurb });
        }
        if (missed > 0)
        {
            DiagnosticLog.Current.WriteNote(platform, "Store.DlcBlurbs",
                $"{missed} of {asked} DLC blurb lookups returned nothing; those entries match by name only this time.",
                severity: "Warning");
        }
        return DlcSorter.Plan(rows, withBlurbs, gameName, scope.WindowStart, scope.WindowEnd, freshKeys);
    }
}
