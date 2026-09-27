using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AchievementTracker.Core.Storage;

public sealed class AppSettings
{
    public const int MinUnlockBannerSeconds = 3;
    public const int MaxUnlockBannerSeconds = 60;
    public const int DefaultUnlockBannerSeconds = 10;
    public const int MinUiScalePercent = 100;
    public const int MaxUiScalePercent = 175;
    public const int DefaultUiScalePercent = 100;
    public const string DefaultUnlockToastPosition = "BottomRight";

    /// <summary>The eight canonical unlock-toast positions (corners + edge midpoints).</summary>
    public static readonly IReadOnlyList<string> UnlockToastPositions =
    [
        "TopLeft", "TopMiddle", "TopRight",
        "MiddleLeft", "MiddleRight",
        "BottomLeft", "BottomMiddle", "BottomRight",
    ];

    public string? SteamId64 { get; set; }
    public string? PersonaName { get; set; }

    /// <summary>The SteamID/profile input as entered in Settings; may be unvalidated.</summary>
    public string? SteamAccountInput { get; set; }

    /// <summary>Steam Web API key, DPAPI-encrypted for the current Windows user, base64-encoded.</summary>
    public string? ApiKeyProtected { get; set; }

    /// <summary>How often to poll for new unlocks while a game is running (min 15).</summary>
    public int PollIntervalSeconds { get; set; } = 20;

    /// <summary>How long the in-app unlock banner stays visible, in seconds (3–60).</summary>
    public int UnlockBannerSeconds { get; set; } = DefaultUnlockBannerSeconds;

    /// <summary>Play a short ping when an achievement/trophy unlock notification appears.</summary>
    public bool UnlockSoundEnabled { get; set; } = true;

    /// <summary>
    /// Bring the app above other windows — never taking focus — when an unlock
    /// notification appears (owner request, 25 July 2026). Default off; a minimized
    /// window stays minimized (owner decision).
    /// </summary>
    public bool RaiseWindowOnUnlock { get; set; }

    /// <summary>Show a quiet click-to-view toast when a game is first detected as
    /// playing on any platform (owner request, 25 July 2026; default on).</summary>
    public bool ShowNowPlayingToast { get; set; } = true;

    /// <summary>Where the unlock toast appears on the monitor the app window is on
    /// (one of <see cref="UnlockToastPositions"/>).</summary>
    public string UnlockToastPosition { get; set; } = DefaultUnlockToastPosition;

    /// <summary>UI scale as a percentage; 100 is the standard size (100–175).</summary>
    public int UiScalePercent { get; set; } = DefaultUiScalePercent;

    /// <summary>
    /// Open the app when the user signs in to Windows (owner request, 14 September 2026;
    /// default off). Honoured only by a published build, which registers its own path under
    /// the current user's Run key and corrects it on every launch; a Debug build shows the
    /// option disabled and leaves both the value and this setting alone.
    /// </summary>
    public bool StartWithWindows { get; set; }

    /// <summary>
    /// How long a sign-in launch waits before the app starts tracking, in whole minutes
    /// (owner request, 25 September 2026: *"allowing other processes to finish first"*;
    /// 0 = no wait, at most <see cref="MaxStartupDelayMinutes"/>). Only the launch the Run
    /// value makes carries the wait; a manual launch never does. The wait spends nothing:
    /// no window, no cache, no sync, no connection until it ends.
    /// </summary>
    public int StartupDelayMinutes { get; set; }

    public const int MaxStartupDelayMinutes = 5;

    /// <summary>The stored value clamped to what the option offers (0 to 5 minutes).</summary>
    public static int ClampStartupDelayMinutes(int minutes) =>
        Math.Clamp(minutes, 0, MaxStartupDelayMinutes);

    /// <summary>
    /// Closing the main window hides it to the system tray and keeps the app tracking
    /// (owner request, 17 September 2026; default off, so closing quits as it always did
    /// until the option is chosen). Exit is on the tray icon's menu either way.
    /// </summary>
    public bool CloseToTray { get; set; }

    /// <summary>
    /// Hide the main tab of every platform that is not connected (owner request,
    /// 21 September 2026; default off, and off is exactly the app before the option existed).
    /// Stats and Recap always stay, and Stats keeps showing cached data.
    /// </summary>
    public bool HideUnconfiguredPlatforms { get; set; }

    /// <summary>
    /// The folder the app looks in for newer builds (owner request, 17 September 2026): where
    /// the user downloads release zips to, or unzips them. Null = not looking. Honoured by a
    /// published build; a Debug build keeps offering its staged build instead.
    /// </summary>
    public string? UpdateFolder { get; set; }

    /// <summary>Owner-chosen folder for data backups (settings + cache). Null = not configured.</summary>
    public string? BackupFolder { get; set; }

    /// <summary>When the last automatic weekly data backup completed.</summary>
    public DateTimeOffset? LastAutoBackupAt { get; set; }

    /// <summary>
    /// When the owner last clicked "Back up now" successfully (owner request,
    /// 31 July 2026 — the Settings label naming the newest backup). Display
    /// only: the weekly auto-backup clock is <see cref="LastAutoBackupAt"/>
    /// alone, which manual backups deliberately never advance.
    /// </summary>
    public DateTimeOffset? LastManualBackupAt { get; set; }

    /// <summary>
    /// When the one-off artwork backfill finished (0.54.32, owner decision 5 September 2026:
    /// "backfill the 38"). Null until the first library sync on that build has asked the
    /// store catalogue once for every Xbox row without an image; set afterwards so the pass
    /// never repeats, whatever the catalogue answered.
    /// </summary>
    public DateTimeOffset? XboxArtBackfillCompletedAt { get; set; }

    /// <summary>Unlock-calendar streaks opt-in (owner decision, 31 July 2026: off by default).</summary>
    public bool StatsShowStreaks { get; set; }

    /// <summary>
    /// A random six-character identifier for this installation, written the first time a bug
    /// report is created (owner request, 14 August 2026). It lets him see that several
    /// reports came from the SAME person without knowing who — he maps the code to a name
    /// himself. Random by design: never derived from hardware, account, or Windows user name,
    /// and it leaves the machine only inside a report the person chooses to send.
    /// </summary>
    public string? InstallationId { get; set; }

    /// <summary>
    /// The app version that last finished a launch, so an update can show what changed since
    /// (owner request, 14 August 2026, for the builds he shares with friends). Recorded on
    /// every launch — including the first, which shows nothing, because nothing is "new" to
    /// someone who has never run it. Absent on a cache written by an older build, which is
    /// exactly the first-install case and is treated as one.
    /// </summary>
    public string? LastSeenVersion { get; set; }

    /// <summary>
    /// The version that was running BEFORE the current one, so the what's-new dialog can be
    /// re-opened later and show exactly what it showed at the update (owner request, 23 August
    /// 2026: <i>"show them what they saw so it stay consistent incase they want to recheck
    /// anything"</i>).
    /// </summary>
    /// <remarks>
    /// Without this the replay would be impossible after the fact: <see cref="LastSeenVersion"/>
    /// is overwritten by the update itself, so by the time anyone presses the button the range
    /// it was shown for is gone. Absent on settings written by an older build, which reads as
    /// "no replay available yet" and falls back to the running build's own notes.
    /// </remarks>
    public string? PreviousSeenVersion { get; set; }

    /// <summary>
    /// Opens the session recap at full size by itself when one arrives (owner decision,
    /// 2 August 2026). OPT-IN and off by default: the Recap tab and its unseen dot are the
    /// quiet route, and a window that appears on its own can land while the owner is in
    /// another application. This is the deliberate, narrow reversal of the 31 July 2026
    /// "the recap card gets no toast" decision — the card still never toasts; it only opens
    /// when this is switched on.
    /// </summary>
    public bool RecapAutoOpen { get; set; }

    /// <summary>
    /// Announces a finished session with a quiet toast (owner request, 2 August 2026).
    /// Default ON.
    /// </summary>
    /// <remarks>
    /// <b>This reverses the 31 July 2026 "the recap card gets no toast" decision</b>, which
    /// was made when a session reported once, at its very end. It reports repeatedly now — a
    /// provisional card after ninety seconds of quiet, and a fresh one after every
    /// revival — so the card can be produced without the owner ever knowing it is there.
    /// <para>
    /// The toast fires only for the FIRST card of a session; revisions are silent
    /// (<see cref="Services.SessionRecap.IsRevision"/>). Without that rule a Destiny
    /// error-code restart would toast every ninety seconds all evening, and the
    /// three-minute silence rule cannot suppress those because it only ever bins sessions
    /// with nothing earned.
    /// </para>
    /// </remarks>
    public bool ShowRecapToast { get; set; } = true;

    /// <summary>
    /// Selects a game the moment it starts being tracked, so opening the app lands on it
    /// (owner request, 3 August 2026). Default ON.
    /// </summary>
    /// <remarks>
    /// <b>Deliberately not a window raise.</b> The owner was explicit: *"doesn't need to
    /// become to top window, as we have the toast pop up which i can still click to open the
    /// app"* — the clickable now-playing toast stays the only route to the foreground.
    /// <para>
    /// It is also SKIPPED while the app window is focused (his choice), so a game starting can
    /// never move the view out from under him while he is reading; it only acts when the
    /// window is minimised or in the background, which is the case it exists for.
    /// </para>
    /// </remarks>
    public bool AutoOpenTrackedGame { get; set; } = true;

    /// <summary>
    /// Where exported recap cards are written (owner request, 1 August 2026, built
    /// 2 August). Empty means ask each time with a save dialog — which is the behaviour
    /// before this existed, so leaving it unset changes nothing.
    /// </summary>
    public string? ScreenshotFolder { get; set; }

    public const int MinSessionResumeMinutes = 0;
    public const int MaxSessionResumeMinutes = 10;
    public const int DefaultSessionResumeMinutes = 5;

    /// <summary>
    /// How long a play session may stay dormant — the app closed with the game running, or
    /// the game closed and restarted — before it is finalised (owner design, 2 August 2026).
    /// </summary>
    /// <remarks>
    /// <b>0 means off</b>, and off is byte-for-byte the behaviour before this existed: a
    /// session ends the moment its signal disappears. Deliberately ONE window covering both
    /// interruptions — it is one concept, and two knobs would be clutter.
    /// The default is 5 minutes: enough to clear a Destiny error-code restart, including the
    /// console presence latency at each end, without merging genuinely separate evenings.
    /// </remarks>
    public int SessionResumeMinutes { get; set; } = DefaultSessionResumeMinutes;

    public static int ClampSessionResumeMinutes(int minutes) =>
        Math.Clamp(minutes, MinSessionResumeMinutes, MaxSessionResumeMinutes);

    /// <summary>
    /// The away-digest watermark (0.50.7): stamped at app close, so the next
    /// launch's "While you were away" window covers exactly the closed period.
    /// Null until the first close — the first-ever launch shows no digest
    /// rather than dumping all history.
    /// </summary>
    public DateTimeOffset? LastSeenUnlockAt { get; set; }

    /// <summary>Hide Steam games not confirmed to have achievements from the library list.</summary>
    public bool SteamShowOnlyAchievementGames { get; set; }

    /// <summary>Hide games a complete owned-games response no longer returns (M-11).</summary>
    public bool SteamHideInactiveGames { get; set; }

    /// <summary>Show hidden Steam achievements' real names; descriptions stay click-to-reveal.</summary>
    public bool SteamShowHiddenNames { get; set; }

    /// <summary>
    /// Steam local mode (owner request, 28 August 2026): read achievement state from the Steam
    /// client's own local files instead of the Web API's player endpoints, for profiles whose
    /// "Game details" privacy setting is not Public. The Web API enforces that wall for
    /// GetPlayerAchievements no matter whose key asks; the local librarycache JSON and binary
    /// stat store carry the same account's state with real unlock times and no privacy gate.
    /// Definitions still come from the public per-game schema endpoint. Off by default —
    /// the Web API is authoritative when the profile allows it.
    /// </summary>
    public bool SteamLocalMode { get; set; }

    /// <summary>Accent colour hex (e.g. "#F28C28"). Null = app default.</summary>
    public string? AccentColor { get; set; }

    /// <summary>Base background colour hex; panel/item shades derive from it. Null = app default.</summary>
    public string? BackgroundColor { get; set; }

    /// <summary>OpenXBL API key, DPAPI-encrypted (current user), base64. Null = Xbox not connected.</summary>
    public string? XboxApiKeyProtected { get; set; }

    public string? XboxXuid { get; set; }

    public string? XboxGamertag { get; set; }

    /// <summary>Last known Gamerscore, cached for the account-badge tooltip.</summary>
    public int? XboxGamerscore { get; set; }

    /// <summary>Xbox achievement poll interval while a title is active (min 60 — OpenXBL free-tier budget).</summary>
    public int XboxPollIntervalSeconds { get; set; } = 60;

    /// <summary>Persistently disables automatic Xbox API traffic. Manual Sync/Refresh remain available.</summary>
    public bool XboxAutoSyncPaused { get; set; }

    /// <summary>Hide Xbox titles with no achievements and no Gamerscore (apps, demos, betas).</summary>
    public bool XboxShowOnlyAchievementGames { get; set; }

    /// <summary>Hide titles a complete title-history response no longer returns (M-11).</summary>
    public bool XboxHideInactiveTitles { get; set; }

    /// <summary>Show secret Xbox achievements' real names; descriptions stay click-to-reveal.</summary>
    public bool XboxShowHiddenNames { get; set; }

    /// <summary>
    /// Hide sessions Xbox Live reports from a PlayStation device — cross-platform
    /// Microsoft-account games such as the PS5 version of Minecraft. Those sessions earn
    /// PlayStation trophies rather than Xbox achievements, and the PlayStation tab tracks them
    /// natively, so by default they neither show as Xbox now-playing nor spend the OpenXBL
    /// request budget on achievement polling (owner decision, 19 July 2026).
    /// </summary>
    public bool XboxHidePlayStationPresence { get; set; } = true;

    /// <summary>
    /// Xbox Live (MSA) refresh token for the real-time unlock connection, DPAPI-encrypted
    /// (current user), base64. Null = real-time not connected. The short-lived
    /// access/user/XSTS tokens it mints are never persisted (the NPSSO precedent).
    /// </summary>
    public string? XboxLiveRefreshTokenProtected { get; set; }

    /// <summary>
    /// Keep the RTA connection running while a refresh token exists. Default on —
    /// connecting expresses intent; the toggle exists for troubleshooting without
    /// discarding the sign-in.
    /// </summary>
    public bool XboxRtaEnabled { get; set; } = true;

    /// <summary>
    /// A real-time unlocks sign-in succeeded at some point (1 Aug 2026). Lets
    /// startup tell "connected before, token now missing" (the amber reconnect
    /// banner) apart from "never set up" (silent — <see cref="XboxRtaEnabled"/>
    /// defaults on for everyone). The explicit Disconnect button clears it; a
    /// token that merely vanishes does not.
    /// </summary>
    public bool XboxRtaWasConnected { get; set; }

    /// <summary>Sony NPSSO token, DPAPI-encrypted (current user), base64. Null = PlayStation not connected.</summary>
    public string? PsnNpssoProtected { get; set; }

    public string? PsnAccountId { get; set; }

    public string? PsnOnlineId { get; set; }

    /// <summary>Last known total earned trophies, cached for the account-badge tooltip.</summary>
    public int? PsnTrophyTotal { get; set; }

    public int? PsnBronzeTrophies { get; set; }
    public int? PsnSilverTrophies { get; set; }
    public int? PsnGoldTrophies { get; set; }
    public int? PsnPlatinumTrophies { get; set; }

    /// <summary>Account trophy level and % progress through it, from the trophy
    /// summary (owner request, 25 July 2026); refreshed on Sync and Test &amp; Save.</summary>
    public int? PsnTrophyLevel { get; set; }
    public int? PsnTrophyLevelProgress { get; set; }

    /// <summary>PSN activity poll interval (min 60 — Sony's unofficial API is rate-limited).</summary>
    public int PsnPollIntervalSeconds { get; set; } = 60;

    public bool PsnAutoSyncPaused { get; set; }

    /// <summary>Hide PlayStation titles reporting no trophies at all.</summary>
    public bool PsnShowOnlyTrophyGames { get; set; }

    /// <summary>Hide games a complete trophy-library response no longer returns (M-11).</summary>
    public bool PsnHideInactiveGames { get; set; }

    /// <summary>Show hidden PlayStation trophies' real names; details stay click-to-reveal.</summary>
    public bool PsnShowHiddenNames { get; set; }

    public bool IsPsnConfigured =>
        !string.IsNullOrEmpty(PsnAccountId) && !string.IsNullOrEmpty(PsnNpssoProtected);

    // RPCS3 (0.55.13; owner request 21 September 2026). No credential and no service: the
    // whole connection is a folder on this PC, and an empty folder means off.

    /// <summary>The folder holding <c>rpcs3.exe</c>. Null or empty = RPCS3 tracking is off.</summary>
    public string? Rpcs3Folder { get; set; }

    /// <summary>The RPCS3 profile whose trophies are tracked; the emulator's first is "00000001".</summary>
    public string Rpcs3Profile { get; set; } = Rpcs3.Rpcs3Install.DefaultProfile;

    /// <summary>Pop up when a trophy is earned in RPCS3.</summary>
    public bool Rpcs3UnlockPopups { get; set; } = true;

    /// <summary>Record RPCS3 play sessions (and so their recaps).</summary>
    public bool Rpcs3RecordSessions { get; set; } = true;

    /// <summary>
    /// List only games that have a trophy set (default on). Off also lists the games RPCS3
    /// knows about that have none, as the other tabs list games without achievements.
    /// </summary>
    public bool Rpcs3ShowOnlyTrophyGames { get; set; } = true;

    /// <summary>Show hidden RPCS3 trophies' real names; details stay click-to-reveal.</summary>
    public bool Rpcs3ShowHiddenNames { get; set; }

    /// <summary>Hide trophy sets whose folder is no longer in the RPCS3 profile.</summary>
    public bool Rpcs3HideInactiveGames { get; set; }

    /// <summary>
    /// A folder has been chosen. Deliberately not a disk check: settings must answer the same
    /// on every read, and a folder on an unplugged drive is still "set up", just unreadable now.
    /// </summary>
    public bool IsRpcs3Configured => !string.IsNullOrWhiteSpace(Rpcs3Folder);

    public bool IsXboxConfigured =>
        !string.IsNullOrEmpty(XboxXuid) && !string.IsNullOrEmpty(XboxApiKeyProtected);

    public bool IsConfigured =>
        !string.IsNullOrEmpty(SteamId64) && !string.IsNullOrEmpty(ApiKeyProtected);

    /// <summary>
    /// True when not one platform is connected, which is what a genuinely fresh install looks
    /// like. Derived from the four flags above rather than stored, so it can never disagree
    /// with them. RPCS3 counts (0.55.13): someone who only uses the emulator has set the app up.
    /// </summary>
    public bool HasNoPlatformConnected =>
        !IsConfigured && !IsXboxConfigured && !IsPsnConfigured && !IsRpcs3Configured;

    /// <summary>
    /// The user dismissed the first-run welcome with "Skip for now" (0.53.7).
    /// </summary>
    /// <remarks>
    /// Owner decision, 15 August 2026: skipping is REMEMBERED. Showing the welcome on every
    /// launch until something connects would nag anyone who just wants to look around an empty
    /// app. This suppresses the AUTOMATIC appearance only; the manual entry point must always
    /// work, or a skip becomes a trap.
    /// </remarks>
    public bool OnboardingSkipped { get; set; }

    public static int ClampUnlockBannerSeconds(int seconds) =>
        Math.Clamp(seconds, MinUnlockBannerSeconds, MaxUnlockBannerSeconds);

    public static int ClampUiScalePercent(int percent) =>
        Math.Clamp(percent, MinUiScalePercent, MaxUiScalePercent);

    /// <summary>Returns the canonical toast-position key, or the default for any unknown value
    /// (the D-L02 rule: settings bounds and fallbacks live here, not in WPF consumers).</summary>
    public static string NormalizeUnlockToastPosition(string? value)
    {
        foreach (var position in UnlockToastPositions)
        {
            if (string.Equals(position, value, StringComparison.OrdinalIgnoreCase))
                return position;
        }
        return DefaultUnlockToastPosition;
    }
}

/// <summary>
/// Persists settings to %APPDATA%\AchievementTracker\settings.json.
/// The API key is never stored in plain text — it is protected with Windows
/// DPAPI (current-user scope), so only this Windows account can decrypt it.
/// Saves are atomic (temp file + swap) and keep the previous good file as
/// settings.json.bak; loads recover from that backup instead of silently
/// resetting every account when the main file is corrupt (M-04).
/// </summary>
public static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly object SaveGate = new();

    public static AppSettings Load() => Load(AppPaths.SettingsPath, out _);

    public static AppSettings Load(out string? warning) => Load(AppPaths.SettingsPath, out warning);

    /// <summary>
    /// Loads from an explicit path (test seam). A missing file is a normal first
    /// run; an unreadable one is restored from the .bak sibling when possible,
    /// preserving the bad file as .corrupt and reporting what happened via
    /// <paramref name="warning"/> — never a silent reset.
    /// </summary>
    public static AppSettings Load(string path, out string? warning)
    {
        warning = null;
        if (TryRead(path) is { } settings) return settings;
        if (!File.Exists(path))
        {
            // Code review M12, owner decision D16 (A): a MISSING file beside a readable .bak is
            // not a first run (a first run has neither). It was a silent full reset, every key,
            // token and account gone, with everything still sitting in the backup. Restore it,
            // durably, and say so once. With no usable backup it is a first run, as before.
            if (TryRead(path + ".bak") is { } kept)
            {
                TryCopy(path + ".bak", path);
                warning = MissingRestoredMessage;
                Remember(warning);
                return kept;
            }
            return new AppSettings();
        }

        // The main file exists but is unreadable/corrupt. Keep the evidence,
        // then fall back to the last known-good copy from an atomic save.
        var backupPath = path + ".bak";
        TryCopy(path, path + ".corrupt");
        if (TryRead(backupPath) is { } backup)
        {
            // Make recovery durable now rather than hoping a later save happens.
            TryCopy(backupPath, path);
            warning =
                "The settings file was unreadable, so the previous saved settings were restored " +
                "from backup. The unreadable file was kept as settings.json.corrupt.";
            Remember(warning);
            return backup;
        }

        warning =
            "The settings file was unreadable and no usable backup existed, so the app started " +
            "with fresh settings. The unreadable file was kept as settings.json.corrupt. " +
            "Reconnect your platforms from Settings.";
        Remember(warning);
        return new AppSettings();
    }

    /// <summary>The one notice for a missing settings file restored from its backup (D16 wording).</summary>
    public const string MissingRestoredMessage =
        "Your settings file was missing, so it was restored from its backup.";

    private static string? _rememberedWarning;

    private static void Remember(string warning) => Volatile.Write(ref _rememberedWarning, warning);

    /// <summary>
    /// Returns the warning from an earlier <see cref="Load(string, out string?)"/> in this process
    /// whose caller discarded it, and clears it so it is surfaced at most once.
    /// </summary>
    /// <remarks>
    /// CR-19 (audit 2026-07 finding #5). <c>Load</c> is NOT a pure read: the corrupt-main-with-good-
    /// backup branch REPAIRS <c>settings.json</c> in place before setting the warning. The app
    /// loads settings twice per launch — <c>App.OnStartup</c> first (via the parameterless overload,
    /// which discards the warning through <c>out _</c>) to apply the theme before any window exists,
    /// then <c>MainViewModel.InitializeAsync</c>. By the second load the file is readable, so it
    /// returns at the first statement with no warning and <c>MainWindow</c>'s "settings recovered"
    /// MessageBox — commented *"Rare but must be unmissable"* — could never appear.
    ///
    /// Note the asymmetry that proves this was an accident rather than a decision: the
    /// no-usable-backup branch does NOT rewrite the file, so ITS warning re-derives on the second
    /// load and always did surface. Only the restore case was silenced — the case where the owner
    /// most needs to know something happened to his settings.
    ///
    /// Remembering it here rather than threading a parameter through <c>App</c> keeps the fix at
    /// the source: any caller that discards the warning still leaves the trace, including ones
    /// added later.
    /// </remarks>
    public static string? TakeRememberedWarning() => Interlocked.Exchange(ref _rememberedWarning, null);

    public static void Save(AppSettings settings) => Save(settings, AppPaths.SettingsPath);

    /// <summary>
    /// What a Settings screen says when <see cref="TrySave(AppSettings)"/> fails (owner-approved
    /// wording, code review M23 / decision D18, 26 September 2026).
    /// </summary>
    public const string SaveBlockedMessage =
        "Your settings couldn't be saved because another program is using the file. " +
        "Your changes are still here. Try Save again in a moment.";

    /// <summary>
    /// <see cref="Save(AppSettings)"/> for a screen that can tell the user and let them retry
    /// (M23): false when the file stayed locked or unwritable through the retries, instead of
    /// an exception that reached the fatal handler and closed the app. The failure is already
    /// logged by <see cref="Save(AppSettings, string)"/>; the edits stay in memory.
    /// </summary>
    public static bool TrySave(AppSettings settings) => TrySave(settings, AppPaths.SettingsPath);

    public static bool TrySave(AppSettings settings, string path)
    {
        try
        {
            Save(settings, path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Atomic save to an explicit path (test seam): serialize to path.tmp,
    /// flush to disk, then swap it in. The previous good file survives as
    /// path.bak, so a crash mid-save can never lose both copies.
    /// </summary>
    /// <summary>How many times a save is attempted before it is treated as a real failure.</summary>
    /// <remarks>
    /// <b>A lost save used to be completely silent</b> (owner-visible consequence, 3 August
    /// 2026: a resume-window change that never persisted, and hours spent theorising about
    /// launch mechanisms). <see cref="File.Replace(string, string, string)"/> throws
    /// <see cref="IOException"/> if ANY other process merely has <c>settings.json</c> open for
    /// reading — an antivirus scan, a backup, a diagnostic read — and the shutdown caller
    /// discarded that exception, so the settings silently reverted with no trace anywhere.
    /// Retrying costs a few hundred milliseconds in the worst case and turns almost every one
    /// of those into a non-event.
    /// </remarks>
    private const int SaveAttempts = 3;

    private static readonly TimeSpan SaveRetryDelay = TimeSpan.FromMilliseconds(100);

    public static void Save(AppSettings settings, string path)
    {
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        lock (SaveGate)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    WriteAtomically(json, path);
                    return;
                }
                catch (IOException ex) when (attempt < SaveAttempts)
                {
                    // Transient by assumption, which is why it is worth another go — but it
                    // is RECORDED either way, because a save that quietly does nothing is the
                    // thing that made this so expensive to find.
                    Services.DiagnosticLog.Current.WriteException(
                        "Application", "Settings.Save.Retry", ex, severity: "Warning");
                    Thread.Sleep(SaveRetryDelay);
                }
                catch (Exception ex)
                {
                    Services.DiagnosticLog.Current.WriteException(
                        "Application", "Settings.Save", ex,
                        message: "Settings could not be saved; the previous file is unchanged.");
                    throw;
                }
            }
        }
    }

    private static void WriteAtomically(string json, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(json);
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }

        if (File.Exists(path))
            File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true);
        else
            File.Move(tmp, path);
    }

    private static AppSettings? TryRead(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json)) return null; // truncated to nothing
            return JsonSerializer.Deserialize<AppSettings>(json);
        }
        catch (Exception)
        {
            return null; // unreadable or malformed — caller decides how to recover
        }
    }

    private static void TryCopy(string from, string to)
    {
        try { File.Copy(from, to, overwrite: true); }
        catch (Exception)
        {
            // Best effort: preserving evidence or pre-restoring the backup must
            // never turn a recoverable load into a crash.
        }
    }

    public static void SetApiKey(AppSettings settings, string apiKey) =>
        settings.ApiKeyProtected = ProtectIfChanged(settings.ApiKeyProtected, apiKey);

    public static string? TryGetApiKey(AppSettings settings) =>
        Unprotect(settings.ApiKeyProtected);

    public static void SetXboxApiKey(AppSettings settings, string apiKey) =>
        settings.XboxApiKeyProtected = ProtectIfChanged(settings.XboxApiKeyProtected, apiKey);

    public static string? TryGetXboxApiKey(AppSettings settings) =>
        Unprotect(settings.XboxApiKeyProtected);

    public static void SetXboxLiveRefreshToken(AppSettings settings, string refreshToken) =>
        settings.XboxLiveRefreshTokenProtected = ProtectIfChanged(settings.XboxLiveRefreshTokenProtected, refreshToken);

    public static string? TryGetXboxLiveRefreshToken(AppSettings settings) =>
        Unprotect(settings.XboxLiveRefreshTokenProtected);

    public static void SetPsnNpsso(AppSettings settings, string npsso) =>
        settings.PsnNpssoProtected = ProtectIfChanged(settings.PsnNpssoProtected, npsso);

    public static string? TryGetPsnNpsso(AppSettings settings) =>
        Unprotect(settings.PsnNpssoProtected);

    /// <summary>
    /// Re-encrypts only when the secret actually changed (0.54.56). DPAPI salts every call, so
    /// protecting the same secret twice yields two different ciphertexts; the Settings panel
    /// re-applies every credential box on every Save, and until this guard each Save rewrote
    /// all three protected fields for nothing. That churn defeated the 0.54.55 app-only fast
    /// path (the diff saw three changed platform fields every time) and, before it, made every
    /// saved settings.json differ from the last. An unchanged secret keeps its stored bytes.
    /// </summary>
    internal static string ProtectIfChanged(string? existingProtected, string secret) =>
        existingProtected is not null && string.Equals(Unprotect(existingProtected), secret, StringComparison.Ordinal)
            ? existingProtected
            : Protect(secret);

    private static string Protect(string secret) =>
        Convert.ToBase64String(ProtectedData.Protect(
            Encoding.UTF8.GetBytes(secret), optionalEntropy: null, DataProtectionScope.CurrentUser));

    private static string? Unprotect(string? protectedBase64)
    {
        if (string.IsNullOrEmpty(protectedBase64)) return null;
        try
        {
            var bytes = ProtectedData.Unprotect(
                Convert.FromBase64String(protectedBase64), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception)
        {
            return null; // Different Windows user or corrupted value — force reconfiguration.
        }
    }
}
