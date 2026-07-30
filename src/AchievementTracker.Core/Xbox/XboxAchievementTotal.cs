namespace AchievementTracker.Core.Xbox;

/// <summary>
/// How an Xbox library row may present its achievement total, given whether the definitions
/// behind that total were last written by a response the app could read in FULL
/// (<c>xbox_games_v2.defs_complete</c>, schema v9).
///
/// **Why this exists (CR-12 §8.5c, 28 July 2026).** <c>CacheDb.SaveXboxSnapshot</c> authors
/// <c>ach_total</c> from the count it could PARSE, not the count the service shipped: both Xbox
/// parsers drop rows whose id is missing or blank and feed that only into
/// <see cref="XboxSnapshot.IsComplete"/>. A title whose stored total is still 0 or low — one Xbox
/// title history has not corrected — can therefore have a SHORT total established by a degraded
/// response, after which the row reads e.g. 30 / 30 when 31 exist: a completion badge, a
/// "closest to 100%" bottom-block placement and a Stats 100% that nothing in the app earned.
///
/// **Why the number itself is NOT corrected here, deliberately.** The obvious fix — withhold the
/// write unless the response was read in full — was designed, judged and then REFUTED on
/// 28 July 2026. <c>ach_total</c> is not only a display value: <c>CacheDb.GetXboxAchTotal</c> is
/// documented as "the truncation hint" and feeds <c>expectedTotal</c> into
/// <c>OpenXblClient.GetAchievementsCoreAsync</c>, whose route test is
/// <c>routeCount == 0 || (expectedTotal &gt; 0 &amp;&amp; routeCount &lt; expectedTotal)</c>. At
/// <c>expectedTotal == 0</c> that second disjunct is DEAD, so the short write — wrong as it is —
/// is the floor that ARMS the app's only truncation detector. Withholding it lets the next
/// clean-but-short response be trusted whole, prune the cached definitions, author the total from
/// itself with <c>defs_complete = 1</c>, and seal: the fallback can never re-engage
/// (<c>routeCount == expectedTotal</c>), the re-fetch test is dead (<c>N &lt; N</c>), and
/// title-history's MAX cannot raise it. Two independent refuters constructed unrecoverable false
/// 100%s from exactly that. **Do not "finish the job" by gating the write without first giving
/// the router another expectation to compare against.**
///
/// So this type takes the honest half that needs no such trade: the stored number stays a LOWER
/// BOUND and the row stops presenting it as exact. Every rule here can only ever subtract a
/// claim, never add one — under-fire, never false-fire, the same contract
/// <see cref="XboxUnlockCompletion"/> already keeps.
/// </summary>
public static class XboxAchievementTotal
{
    /// <summary>
    /// The counts fragment of a row's achievement line. When the total is not exact it is
    /// suffixed "+" — "30 / 30+" reads as "at least 30", which is precisely what the app knows.
    /// A title with no total at all keeps showing the bare unlocked count, unchanged.
    /// </summary>
    /// <param name="exact">
    /// Whether the definitions behind <paramref name="total"/> were last written in full. False
    /// marks the total as a floor; it never changes the number.
    /// </param>
    public static string CountText(int unlocked, int total, bool exact) =>
        total > 0 ? $"{unlocked} / {total}{(exact ? "" : "+")}" : $"{unlocked}";

    /// <summary>
    /// Whether a row may claim completion from its counts. A total that is only a lower bound
    /// proves nothing: <c>unlocked == total</c> is satisfiable by a total that is simply too
    /// small, which is the whole defect. Kept as <c>==</c> to match the row's historical rule —
    /// Stats uses <c>&gt;=</c>, and unifying the two is a separate change.
    /// </summary>
    public static bool ProvesCompletion(int unlocked, int total, bool exact) =>
        exact && total > 0 && unlocked == total;

    /// <summary>
    /// Tooltip line for a row whose total is a floor. Deliberately says what the app does not
    /// know rather than accusing the service of anything: the cause is a response this app could
    /// not read, and the next clean sync clears it.
    /// </summary>
    public const string PartialTotalNote =
        "Some achievements couldn't be read — the real total may be higher";

    /// <summary>
    /// Whether a cached snapshot is too incomplete to serve, so opening the game must re-fetch.
    /// </summary>
    /// <remarks>
    /// CR-18 (audit 2026-07 finding #4). The view model used to ask only
    /// <c>cachedDefs &lt; rowTotal</c>, which reads <c>ach_total</c> as EXACT — the one thing this
    /// file exists to say it is not. After a degraded save the row's total was itself authored from
    /// the parsed count (<c>MAX(ach_total, parsed)</c>), so a title whose history reported no total
    /// stored 30 of its 50 definitions, <c>ach_total</c> became 30, and <c>30 &lt; 30</c> was false
    /// forever: the cache-sufficiency test could never fire again and re-opening the game — the
    /// obvious remedy, and what the code's own comment promised — made no request at all.
    ///
    /// <paramref name="cachedComplete"/> is the persisted <c>defs_complete</c> flag (schema v9,
    /// <c>0.48.14</c>) carried on the loaded snapshot, and it is the honest input: it records
    /// whether the response behind those definitions was read in full, independently of any count.
    /// Both producers of a false flag are real — the modern parser's dropped-row path and the 360
    /// leg's <c>earned with { IsComplete = false }</c>.
    ///
    /// Cost, accepted: while a title keeps coming back degraded, every open spends one OpenXBL
    /// request. That is owner-initiated and bounded by his own clicks, and it is strictly what the
    /// "incomplete — re-fetch" comment always claimed to do.
    /// </remarks>
    /// <param name="retriedThisSession">
    /// verify-xbox-cache finding 3 (30 July 2026, 0.48.33): <c>defs_complete</c> records whether
    /// the last SAVE was readable in full — NOT whether the cached list is short. A degraded save
    /// prunes nothing (the DELETE is gated on completeness), so the store frequently still holds
    /// the full prior list while the flag says 0, and nothing but a clean response clears it —
    /// re-fetching on the flag alone therefore paid the OpenXBL request on EVERY open of a
    /// permanently-degraded title, forever. Changing the WRITE is not available: the flag is the
    /// common precondition <c>XboxUnlockCompletion</c> uses to suppress three constructed false
    /// 100% celebrations, and it arms the "+" lower-bound marker everywhere else. So the
    /// CONSUMER throttles: the flag-only reason re-fetches at most once per title per process
    /// (this parameter is the caller's session memo), while the count reason — title history
    /// knows more than the cache holds — always re-fetches, and an explicit owner Refresh
    /// bypasses this method entirely.
    /// </param>
    public static bool NeedsRefetch(
        int cachedDefs, int rowTotal, bool cachedComplete, bool retriedThisSession = false) =>
        cachedDefs < rowTotal || (!cachedComplete && !retriedThisSession);

    /// <summary>
    /// Cached definitions veto an empty LIVE answer (verify-xbox-cache finding 2, 0.48.32).
    /// </summary>
    /// <remarks>
    /// OpenXBL was observed (28 July 2026 probe, RESIDENT EVIL 5) answering a healthy Xbox 360
    /// title with a 200-empty envelope mid-wobble — and an all-legs-empty fetch reaches the view
    /// model as a SUCCESS, because at the client layer that shape is indistinguishable from a
    /// title that genuinely has no achievements. The consumer holding the cache is the only layer
    /// that can tell them apart: definitions already stored are direct evidence the game HAS
    /// achievements, so an empty live answer for it is an outage shape, not data — the same rule
    /// <c>CacheDb.RecordEmptyPlayerStateCheck</c> applies on the Steam side (0.48.29). Serving
    /// the cache instead must pair with WITHHOLDING the freshness stamp (the 0.48.13 rule), so
    /// the cached age keeps climbing.
    /// </remarks>
    public static bool EmptyLiveContradicted(int liveDefs, int cachedDefs) =>
        liveDefs == 0 && cachedDefs > 0;
}
