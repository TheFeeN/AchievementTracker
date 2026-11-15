using AchievementTracker.Core.Models;

namespace AchievementTracker.Core.Xbox;

/// <summary>The connected Xbox network account (never contains credentials).</summary>
public sealed record XboxAccount(string Xuid, string Gamertag, string? AvatarUrl, int Gamerscore);

/// <summary>A title from the account's Xbox title history ("games played", not owned).</summary>
public sealed record XboxGame(
    string TitleId,
    string Name,
    string? IconUrl,
    DateTimeOffset? LastPlayed,
    int AchUnlocked,
    int AchTotal,          // 0 = unknown until the achievement list is fetched
    int ScoreEarned,
    int ScoreTotal)
{
    /// <summary>
    /// Total minutes played, from the separate per-title stats fetch. Null means
    /// the stats service has never reported this title (Xbox 360-era titles are
    /// silently omitted from its responses) — the UI shows no playtime line.
    /// Title-history upserts never touch the stored value.
    /// </summary>
    public int? PlaytimeMinutes { get; init; }

    /// <summary>
    /// Whether the definitions behind <see cref="AchTotal"/> were last written by a snapshot the
    /// app could read in FULL (<c>xbox_games_v2.defs_complete</c>, schema v9). False means the
    /// total is a LOWER BOUND — see <see cref="XboxAchievementTotal"/> for why the number itself
    /// is not corrected.
    ///
    /// Defaults to TRUE, and that default is load-bearing rather than lazy: <c>UpsertXboxGames</c>
    /// never names the column, so every library row created after the v9 migration reads NULL
    /// until its first snapshot save, and the migration itself backfilled every pre-existing row
    /// to 1 deliberately. Unknown must therefore read "complete" — flagging the whole library on
    /// first launch is the cry-wolf outcome that makes the marker worthless.
    ///
    /// Added as a body member, NOT a positional parameter: a positional <c>bool</c> after
    /// <c>ScoreTotal</c> would silently rebind existing positional constructions instead of
    /// failing the build.
    /// </summary>
    public bool DefsComplete { get; init; } = true;
}

public sealed record XboxAchievementDef(
    string Id,
    string Scid,           // service config id; part of achievement identity
    string Name,
    string Description,
    string LockedDescription,
    bool Secret,
    string IconUrl,
    int Gamerscore,
    double? RarityPercent);

public sealed record XboxAchievementState(
    string Id,
    string Scid,
    string State,          // achieved | inProgress | notStarted | unknown
    DateTimeOffset? UnlockTime,
    double? ProgressCurrent,
    double? ProgressTarget,
    // True when the response POSITIVELY said this achievement has no real
    // progress tracking (only the zero-GUID completion pseudo-requirement) —
    // the save then clears any stale fake bar instead of COALESCE-keeping it.
    // False (the default) means "no progress info in this response": partial
    // sources (360 legacy, RTA promotions) keep known progress as before.
    bool ProgressKnownAbsent = false,
    // 0.54.50: null = higher is better (the old assumption everywhere);
    // XboxProgressRequirements.KindMinimum = lower is better (a par time);
    // KindCount = requirements met of requirements in all.
    string? ProgressKind = null)
{
    public bool Unlocked => State.Equals("achieved", StringComparison.OrdinalIgnoreCase);

    /// <summary>Composite identity — never match achievements by display name.</summary>
    public string Key => $"{Scid}:{Id}";
}

public sealed record XboxSnapshot(
    string TitleId,
    IReadOnlyList<XboxAchievementDef> Defs,
    IReadOnlyDictionary<string, XboxAchievementState> PlayerState, // keyed by "{scid}:{id}"
    DateTimeOffset FetchedAt,
    bool IsComplete = true)
{
    /// <summary>
    /// The contract-6 group data the SAME response carried, when the source forwarded any
    /// (<c>groupIds</c> on the rows or a <c>completion</c> block) — the OpenXBL half of the
    /// "Mythic" data path (0.55.28, owner decision "Both"). Null when the response had neither,
    /// so every fixture and cache load built before groups existed is unchanged. A body
    /// member, not a positional parameter, for the same reason as <see cref="XboxGame.DefsComplete"/>.
    /// </summary>
    public XboxGroupReport? Groups { get; init; }
}

/// <summary>Why the presence poll is running at whatever cadence it currently is.</summary>
public enum XboxPresenceCadenceReason
{
    /// <summary>No decision published yet — the watcher loop has not run a tick.</summary>
    Unknown,

    /// <summary>Push healthy and nothing playing: the safety poll, the relaxed state.</summary>
    Idle,

    /// <summary>Push healthy and a game is running: the `0.52.22` quit guarantor.</summary>
    Playing,

    /// <summary>Inside the post-poke attention window while a transition settles (`0.52.20`).</summary>
    Settling,

    /// <summary>The account-wide push channel is not healthy: the pre-arc cadence logic.</summary>
    Degraded,
}

/// <summary>
/// The presence cadence the watcher last decided on, with the reason for it. A record so
/// the pair is published and read atomically — a tooltip that quoted an interval from one
/// tick beside a reason from another would be exactly the kind of lie this replaced.
/// </summary>
public sealed record XboxPresenceCadence(TimeSpan Interval, XboxPresenceCadenceReason Reason)
{
    public static readonly XboxPresenceCadence Unknown =
        new(TimeSpan.Zero, XboxPresenceCadenceReason.Unknown);
}

/// <param name="Held">
/// True when the watcher is re-attaching a title whose disappearance is not yet confirmed
/// (0.54.5's hold), rather than reporting a fresh sighting. Retention, not evidence: the
/// primary-title rule (<see cref="XboxPrimaryTitle"/>) must not count a held record as another
/// consecutive read, or a one-read flap would confirm itself through its own hold (0.54.35).
/// </param>
public sealed record XboxActiveTitle(string TitleId, string? Name, string? DeviceType, bool Held = false);

/// <summary>
/// A title the presence read LISTED but did not count as playing (not Active, or a placement
/// other than Full, such as the guide open), kept only so a drop can say why (0.55.108,
/// owner pick, 15 November 2026). The state and placement are Microsoft's enum words.
/// </summary>
public sealed record XboxListedTitle(string TitleId, string? State, string? Placement);

public sealed record XboxPresence(bool Online, IReadOnlyList<XboxActiveTitle> ActiveTitles)
{
    /// <summary>0.55.108: titles listed but not counted as playing (see <see cref="XboxListedTitle"/>).
    /// Diagnostics only; nothing decides on it.</summary>
    public IReadOnlyList<XboxListedTitle> NotActive { get; init; } = [];

    // Convenience properties for the UI's primary-title banner.
    public string? ActiveTitleId => ActiveTitles.FirstOrDefault()?.TitleId;
    public string? ActiveTitleName => ActiveTitles.FirstOrDefault()?.Name;
    public string? DeviceType => ActiveTitles.FirstOrDefault()?.DeviceType;
}

public sealed record XboxWatcherOptions(
    TimeSpan TickInterval,
    TimeSpan PresenceInterval,
    TimeSpan MinimumAchievementInterval,
    TimeSpan FinalRefreshDelay,
    TimeSpan MaxBackoff)
{
    /// <summary>[0,1) sample source for backoff jitter — injectable so checks stay deterministic (M-10).</summary>
    public Func<double> JitterSource { get; init; } = Random.Shared.NextDouble;

    /// <summary>
    /// Per-title achievement poll interval while the RTA push channel covers that title
    /// (candidate 5 poll relief, owner-set cadence 26 July 2026: 5 minutes). Applied as a
    /// floor via max() — it can only stretch a poll, never shorten one — and only for
    /// titles the coverage seam reports as subscribed on a healthy connection.
    /// </summary>
    public TimeSpan RtaCoveredAchievementInterval { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The FASTER presence cadence while real-time unlocks are paying the bill
    /// (owner request, 31 July 2026: start/stop detection sooner, spending the
    /// budget RTA freed). Applies via min() — it can only shorten presence,
    /// never stretch it — and ONLY while the RTA socket is healthy AND every
    /// active title is covered, because that is what relieves the achievement
    /// polls to 5 min: 30 s presence (120/h) + covered polls (~12-24/h) stays
    /// inside the 150/h allowance, while 30 s beside full-rate 60 s polls
    /// would not. An uncovered active title or a socket drop restores the base
    /// cadence within one tick.
    /// </summary>
    public TimeSpan RtaPresenceInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Presence device types whose sessions are ignored entirely — they contribute no presence
    /// state and receive no achievement polling. Case-insensitive; empty tracks every reported
    /// device. Used to hide cross-platform Microsoft-account sessions: the PS5 version of
    /// Minecraft reports Xbox Live presence on device type "PlayStation" but earns PlayStation
    /// trophies rather than Xbox achievements, and the PlayStation tab tracks it natively.
    /// </summary>
    public IReadOnlyCollection<string> HiddenPresenceDeviceTypes { get; init; } = [];

    /// <summary>
    /// The base presence cadence while the presence PUSH channel is healthy (owner
    /// decision 8 Aug 2026: five minutes). Launches are detected by push — probe-proven
    /// within seconds on PC and console — so this poll only catches what a
    /// dead-but-undetected socket might miss; a poke still runs a pass immediately, and
    /// any unhealthiness restores the normal cadence within one tick. Cuts presence
    /// spend from ~60–120 calls/hour to ~12 plus one confirm per pushed change.
    /// </summary>
    public TimeSpan PresenceSafetyInterval { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long after a poke the presence poll stays at the FAST cadence before
    /// relaxing again (owner-reported 8 Aug 2026: quitting Halo took "over a minute"
    /// to clear — Microsoft's REST presence lags its own push on quits, so the single
    /// poked confirm still saw the game running and the next look was the safety poll).
    /// A material push now opens this attention window of 30 s confirms, which
    /// out-waits the REST lag on transitions while quiet hours stay quiet: a handful
    /// of extra calls per transition, none while nothing changes.
    /// <para>
    /// Since the `U-POKERATE` fix the window ANCHORS to the poke that opened it: pokes
    /// arriving while it is open do not slide it, so a sub-2-minute event stream can no
    /// longer hold the fast cadence forever (~120 calls/hour, the audit's sustained
    /// sliding-window rate). A poke after expiry opens a fresh window.
    /// </para>
    /// <para>
    /// Since confirm-until-settled (register item 18, 14 Aug 2026) this span is the
    /// STALE-CASE CAP, not the typical duration: the window closes the moment a confirm
    /// shows a presence state different from the one the opening poke interrupted, so a
    /// transition REST already reflects costs 1–2 reads. The full span runs only while
    /// REST still shows the pre-poke state — or when a fail-open poke (unreadable
    /// payload) announced a change that never manifests, which is why the cap stays.
    /// </para>
    /// </summary>
    public TimeSpan PresenceAttentionWindow { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long a tracked title may be missing from presence before its quit is published
    /// (0.55.108, owner pick "Hold by time, not one read", 15 November 2026). It replaced the
    /// one-read hold, which ended Gears of War: E-Day after three hours and Guitar Hero 2 while
    /// he was still playing (4 October 2026): Microsoft's presence lost each title for longer
    /// than the ~5 s between two reads. A real quit now shows up to this much later.
    /// </summary>
    public TimeSpan QuitHold { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Activity that vetoes a quit (0.55.108, owner pick "Recent activity keeps it alive"): a
    /// missing title with a real-time frame (progress or unlock) or a polled unlock within this
    /// span is still being played and stays tracked. Gears sent progress two minutes before it
    /// was dropped. The quit is published once both this and <see cref="QuitHold"/> have run.
    /// </summary>
    public TimeSpan ActivityVeto { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Rolling ceiling on PUSH-ATTRIBUTABLE presence reads — every read taken EARLIER
    /// than the base cadence would have taken it, i.e. the immediate poke confirms and
    /// the attention window's fast follow-ups. Base-cadence reads (safety poll, the
    /// active-session quit guarantor) are never counted and never blocked: they are the
    /// floor that keeps invariant 4 when this ceiling defers a confirm.
    /// <para>
    /// The audit's `U-POKERATE` (HIGH, both passes): the poke path had NO rate limit of
    /// its own — a sustained producer could force one read per 5 s tick (720/hour), and
    /// any sub-2-minute stream held the sliding attention window's 30 s cadence forever
    /// (120/hour), before the safety poll, achievement reconciliation, library work or a
    /// manual Refresh spent a call. Owner contract (9 Aug 2026, chosen from three
    /// packages): a push is confirmed within ~30 s in ordinary operation — in practice
    /// the next 5 s tick — this ceiling caps push-driven spend at 30 reads/hour, and the
    /// remaining ~100/hour of the 150 key stays reserved for everything else. When the
    /// ceiling is exhausted the pending confirm is DEFERRED, never dropped (the sticky
    /// flag survives until a read succeeds), so the worst case for a real launch during
    /// a pathological storm is the base cadence — exactly the pre-push app's bound.
    /// </para>
    /// </summary>
    public int PushPresenceReadsPerHour { get; init; } = 30;

    public static XboxWatcherOptions Default { get; } = new(
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(45),
        TimeSpan.FromMinutes(15));
}

/// <summary>
/// Abstracts where Xbox data comes from (OpenXBL today, official Microsoft
/// services later). The rest of the app only sees the normalized models above.
/// </summary>
public interface IXboxDataSource
{
    Task<XboxAccount> GetAccountAsync(CancellationToken ct = default);
    Task<IReadOnlyList<XboxGame>> GetTitleHistoryAsync(CancellationToken ct = default);
    Task<XboxPresence> GetPresenceAsync(string xuid, CancellationToken ct = default);

    /// <summary>
    /// One title's artwork from the store catalogue (0.54.32): the display URL of its BoxArt,
    /// or the next best of Poster, TitledHeroArt, Logo; null when the catalogue has nothing
    /// usable. The ONLY way a title that joined the library from its first achievement
    /// snapshot (0.54.7) can get an image before the next title-history walk, because
    /// presence carries no image and neither does the achievements response (verified by
    /// probe, 5 September 2026). Default null so every fake source keeps compiling.
    /// </summary>
    Task<string?> GetTitleArtAsync(string titleId, CancellationToken ct = default) =>
        Task.FromResult<string?>(null);

    /// <summary>
    /// Fetches per-title achievements. <paramref name="expectedTotal"/> is the achievement count
    /// title history reported (0 = unknown), used ONLY to pick the route.
    ///
    /// **Corrected 28 July 2026 from a live probe.** This remark used to say that for Xbox 360
    /// titles the modern endpoint returns only EARNED achievements, so a list shorter than the
    /// expected total triggers the legacy x360 fallback. That is WRONG, and it contradicted
    /// <c>OpenXblClient.GetAchievementsCoreAsync</c>'s own comment for weeks — a contradiction
    /// that misled an entire design run, because the safety of any change to the
    /// <c>ach_total</c> writer turns on which one is true.
    ///
    /// Measured against the owner's real library (one call per title, `l=english`):
    ///   * RESIDENT EVIL 5 (Xbox 360, 52 of 70 earned) → envelope 200 with
    ///     <c>{"achievements":[],"pagingInfo":{"totalRecords":0}}</c> — an EMPTY list. An
    ///     earned-only list would have carried 52 entries.
    ///   * Forza Horizon 6 (modern, 24 of 57) → the FULL 57, including 23 NotStarted and 10
    ///     InProgress, with <c>totalRecords: 57</c>.
    /// So the modern endpoint returns NOTHING for a 360 title, and it is <c>routeCount == 0</c>
    /// — not the <c>expectedTotal</c> comparison — that discovers a 360 title and triggers the
    /// legacy fallback.
    /// </summary>
    Task<XboxSnapshot> GetAchievementsAsync(string xuid, string titleId, int expectedTotal = 0, CancellationToken ct = default);

    /// <summary>
    /// Fetches the MinutesPlayed stat for the given titles in bulk. Returns only
    /// titles the stats service actually reported a value for — omitted titles
    /// and entries without a value (both live-observed, 25 July 2026) mean "no
    /// playtime available" and are simply absent from the result.
    /// </summary>
    Task<IReadOnlyDictionary<string, int>> GetPlaytimeMinutesAsync(
        string xuid, IReadOnlyCollection<string> titleIds, CancellationToken ct = default);
}

public sealed class XboxApiException : Exception
{
    public XboxApiException(string message, bool unauthorized = false, TimeSpan? retryAfter = null,
        ApiFailureKind kind = ApiFailureKind.Unknown, Exception? inner = null)
        : base(message, inner)
    {
        RetryAfter = retryAfter;
        Kind = unauthorized ? ApiFailureKind.Authentication
            : kind != ApiFailureKind.Unknown ? kind
            : retryAfter is not null ? ApiFailureKind.RateLimited
            : ApiFailureKind.Unknown;
    }

    /// <summary>Shared failure classification (audit M-03).</summary>
    public ApiFailureKind Kind { get; }

    /// <summary>The API key was rejected — stop retrying and ask the user to reconnect.</summary>
    public bool Unauthorized => Kind == ApiFailureKind.Authentication;

    /// <summary>Populated from Retry-After on 429 responses; honor it exactly.</summary>
    public TimeSpan? RetryAfter { get; }

    public bool IsTransient => Kind is ApiFailureKind.TransientNetwork
        or ApiFailureKind.Timeout
        or ApiFailureKind.RateLimited
        or ApiFailureKind.Service;
}
