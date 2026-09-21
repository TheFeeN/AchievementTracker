namespace AchievementTracker.Core.Services;

/// <summary>
/// The whole rule behind "Hide platforms that are not set up" (0.55.10; owner request
/// 21 September 2026: <i>"if someone only has Steam, then it hides Xbox, Playstation etc"</i>,
/// then <i>"make it a toggle in the settings rather than the default"</i>). Pure, so a check
/// can drive every combination without standing up WPF. With the option off every answer is
/// exactly what the app did before it existed: all three platform tabs shown, no Get started
/// tab, no selection moved.
/// </summary>
public static class PlatformTabVisibility
{
    /// <summary>Tab positions in the main window. Hidden tabs are collapsed, never removed,
    /// so these never shift.</summary>
    public const int SteamIndex = 0, XboxIndex = 1, PsnIndex = 2, StatsIndex = 3, RecapIndex = 4, GetStartedIndex = 5;

    /// <summary>A platform's main tab shows unless the option is on and the platform is not set up.</summary>
    public static bool ShowTab(bool hideUnconfigured, bool configured) => !hideUnconfigured || configured;

    /// <summary>The Get started tab stands in for the platform tabs only when the option has hidden all of them.</summary>
    public static bool ShowGetStarted(bool hideUnconfigured, bool steam, bool xbox, bool psn) =>
        hideUnconfigured && !steam && !xbox && !psn;

    /// <summary>
    /// Where the selection belongs. A selected tab that is still shown stays put; one that has
    /// just been hidden (a platform disconnected, the option switched on, or Get started
    /// retiring once a platform connects) moves to the first platform tab still shown, then
    /// Get started, then Stats, which is always there.
    /// </summary>
    public static int ResolveSelection(int selected, bool hideUnconfigured, bool steam, bool xbox, bool psn)
    {
        var getStarted = ShowGetStarted(hideUnconfigured, steam, xbox, psn);
        bool Shown(int index) => index switch
        {
            SteamIndex => ShowTab(hideUnconfigured, steam),
            XboxIndex => ShowTab(hideUnconfigured, xbox),
            PsnIndex => ShowTab(hideUnconfigured, psn),
            GetStartedIndex => getStarted,
            _ => true,
        };
        if (Shown(selected)) return selected;
        foreach (var index in (int[])[SteamIndex, XboxIndex, PsnIndex, GetStartedIndex])
            if (Shown(index)) return index;
        return StatsIndex;
    }
}
