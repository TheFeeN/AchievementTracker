namespace AchievementTracker.Core.Psn;

/// <summary>
/// Consecutive PlayStation sign-in refusals seen by one caller, and whether they have reached
/// the renewal prompt (code review M8, approved default, 26 September 2026).
/// </summary>
/// <remarks>
/// The watcher has worked this way since 0.52.10: Sony's authorize endpoint refuses a VALID
/// token now and then, so one refusal is evidence, not a verdict. The pane's own loads (the
/// startup library load, opening a game) did not: their first refusal raised the "NPSSO no
/// longer valid" banner, and only the watcher's recovery could clear it, which never fires
/// when the watcher itself had no refusal. So the banner stayed up all session while every
/// sync worked, the false alarm of 7 August in a new place. Thread-safe: the watcher's success
/// is noted from its own loop.
/// </remarks>
public sealed class SignInRefusalStreak(int threshold)
{
    private int _count;

    /// <summary>Counts a refusal; true when the streak has reached the prompt.</summary>
    public bool Refused() => Interlocked.Increment(ref _count) >= threshold;

    /// <summary>A sign-in worked: the streak is over.</summary>
    public void Succeeded() => Interlocked.Exchange(ref _count, 0);

    /// <summary>Whether any refusal is outstanding.</summary>
    public bool Any => Volatile.Read(ref _count) > 0;
}
