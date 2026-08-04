namespace AchievementTracker.Core.Services;

/// <summary>
/// Whether an unlock is recent enough to INTERRUPT — the banner and its sound — or whether it
/// is old news that should only be recorded.
/// </summary>
/// <remarks>
/// <para>
/// Owner-reported 4 August 2026: *"i noticed that when i launch the app and i have got an
/// achievement whilst it was closed, it pops up instantly… i got 'The Life Exotic' on Destiny 1
/// ~15 mins ago, i only just opened the app but it gave me the pop up."*
/// </para>
/// <para>
/// The app cannot see anything while it is closed, so the launch sync discovers those unlocks
/// as new and pushed them through the SAME funnel as a live one — there was no age or
/// provenance check anywhere on that path, so a fifteen-minute-old unlock and a five-second-old
/// one were indistinguishable. <b>The "While you were away" digest (0.50.7) already exists for
/// exactly this case</b> — its own remarks describe covering "unlocks dated inside the closed
/// period — console play the app could not toast live" — so the owner was getting TWO signals
/// for one unlock, which is the class of double-notification `0.51.43` exists to prevent
/// ("never both and never neither").
/// </para>
/// <para>
/// <b>Owner decision, 4 August 2026: a fifteen-minute window</b>, chosen over suppressing every
/// pre-launch unlock so that something earned seconds before opening the app still announces
/// itself. Only the INTERRUPTION is withheld: the unlock still joins the history feed, still
/// raises the unread count and the per-game badge, and still appears in the away digest. It is
/// old news, not absent news.
/// </para>
/// <para>
/// A future or skewed stamp reads as live rather than stale — the same direction the rest of
/// the app takes on unreliable clocks, and the harmless one, since it can only announce.
/// </para>
/// </remarks>
public static class UnlockRecency
{
    /// <summary>How recent an unlock must be to interrupt (owner-set, 4 August 2026).</summary>
    public static readonly TimeSpan InterruptWindow = TimeSpan.FromMinutes(15);

    /// <summary>
    /// True when the unlock is recent enough to announce. Exactly at the window it is already
    /// stale, which matches the owner's own example: a fifteen-minute-old unlock is the one he
    /// reported as unwanted.
    /// </summary>
    public static bool ShouldInterrupt(
        DateTimeOffset unlockedAt, DateTimeOffset now, TimeSpan? window = null) =>
        now - unlockedAt < (window ?? InterruptWindow);
}
