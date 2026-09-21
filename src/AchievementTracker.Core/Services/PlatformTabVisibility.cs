namespace AchievementTracker.Core.Services;

/// <summary>
/// The whole rule behind "Hide platforms that are not set up" (0.55.10; owner request
/// 21 September 2026: <i>"if someone only has Steam, then it hides Xbox, Playstation etc"</i>,
/// then <i>"make it a toggle in the settings rather than the default"</i>). Pure, so a check
/// can drive every combination without standing up WPF. With the option off every answer is
/// exactly what the app did before it existed: every platform tab shown, no Get started tab,
/// no selection moved.
/// <para>
/// Tabs are named by KEY, never by position (0.55.11; owner, 21 September 2026: <i>"if we add
/// more platforms then we need to make this easier to add them and stats/recap could always be
/// at the end of the list"</i>). The platform tabs are whatever list the caller passes, in tab
/// order, so a new platform is one more entry and nothing here changes.
/// </para>
/// </summary>
public static class PlatformTabVisibility
{
    public const string Steam = "Steam", Xbox = "Xbox", PlayStation = "PlayStation", Rpcs3 = "RPCS3";

    /// <summary>The tabs that are not platforms. They follow the platform tabs, in this order.</summary>
    public const string Stats = "Stats", Recap = "Recap", GetStarted = "GetStarted";

    /// <summary>A platform's main tab shows unless the option is on and the platform is not set up.</summary>
    public static bool ShowTab(bool hideUnconfigured, bool configured) => !hideUnconfigured || configured;

    /// <summary>The Get started tab stands in for the platform tabs only when the option has hidden all of them.</summary>
    public static bool ShowGetStarted(bool hideUnconfigured, IReadOnlyList<(string Key, bool Configured)> platforms) =>
        hideUnconfigured && platforms.All(p => !p.Configured);

    /// <summary>
    /// Where the selection belongs. A selected tab that is still shown stays put; one that has
    /// just been hidden (a platform disconnected, the option switched on, or Get started
    /// retiring once a platform connects) moves to the first platform tab still shown, then
    /// Get started, then Stats, which is always there.
    /// </summary>
    public static string ResolveSelection(
        string selected, bool hideUnconfigured, IReadOnlyList<(string Key, bool Configured)> platforms)
    {
        var getStarted = ShowGetStarted(hideUnconfigured, platforms);
        bool Shown(string key)
        {
            if (key == GetStarted) return getStarted;
            foreach (var (platform, configured) in platforms)
                if (platform == key) return ShowTab(hideUnconfigured, configured);
            return true; // Stats and Recap always stay.
        }
        if (Shown(selected)) return selected;
        foreach (var (platform, _) in platforms)
            if (Shown(platform)) return platform;
        return getStarted ? GetStarted : Stats;
    }
}
