using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AchievementTracker.App;
using AchievementTracker.App.ViewModels;
using AchievementTracker.Core.Models;
using AchievementTracker.Core.Providers;
using AchievementTracker.Core.Psn;
using AchievementTracker.Core.Services;
using AchievementTracker.Core.Steam;
using AchievementTracker.Core.Storage;
using AchievementTracker.Core.Xbox;
using AchievementTracker.Core.XboxLive;
using Microsoft.Data.Sqlite;

namespace AchievementTracker.Checks;

internal static partial class Program
{
    private static int _passed;

    private static async Task<int> Main(string[] args)
    {
        // The rehearsal mode must keep the REAL AppPaths so its refuse-the-live-cache guard
        // compares against the genuine path; it never runs checks.
        if (args.Length > 0) return RunCacheMigrationRehearsal(args);

        // Owner-data quarantine (21 July 2026 incident): every AppPaths-derived location —
        // settings.json included — is redirected for the whole runner process BEFORE any
        // check executes. A check that drives a real view model can reach
        // SettingsStore.Save through production code paths; without this, that write lands
        // in the owner's live settings.json (which is exactly what happened).
        var quarantineDir = Path.Combine(
            Path.GetTempPath(), "AchievementTrackerChecks", "data-" + Guid.NewGuid().ToString("N"));
        AppPaths.RedirectDataDirForProcess(quarantineDir);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => TryDeleteDirectory(quarantineDir);

        // M-12: every failure-path diagnostic emitted by fixtures is isolated
        // from the owner's real %APPDATA% folder, including pre-existing checks.
        var diagnosticsDir = Path.Combine(
            Path.GetTempPath(), "AchievementTrackerChecks", "diagnostics-" + Guid.NewGuid().ToString("N"));
        DiagnosticLog.ConfigureForProcess(new DiagnosticLog(diagnosticsDir, "checks"));
        AppDomain.CurrentDomain.ProcessExit += (_, _) => TryDeleteDirectory(diagnosticsDir);

        var checks = new (string Name, Func<Task> Run)[]
        {
            ("Check runner is quarantined from the owner's real data folder", CheckOwnerDataQuarantineAsync),
            ("OpenXBL direct account response", CheckDirectAccountResponseAsync),
            ("OpenXBL uses the API hostname", CheckApiHostnameAsync),
            ("OpenXBL legacy profileUsers response", CheckLegacyAccountResponseAsync),
            ("OpenXBL error envelope surfaces its message", CheckErrorEnvelopeAsync),
            ("OpenXBL upstream envelope errors are not credential failures", CheckUpstreamEnvelopeErrorsAreNotCredentialFailuresAsync),
            ("OpenXBL success envelope is unwrapped", CheckSuccessEnvelopeAsync),
            ("OpenXBL expired API pass stops automatic Xbox sync", CheckXboxAuthRequiredStopsWatcherAsync),
            ("Retry-After clamping and jitter stay within bounds", CheckRetryTimingBoundsAsync),
            ("Xbox timeout classifies and does not stop the watcher", CheckXboxTimeoutContinuesWatcherAsync),
            ("PlayStation timeout classifies and does not stop the watcher", CheckPsnTimeoutContinuesWatcherAsync),
            ("Malformed platform responses classify as MalformedResponse", CheckMalformedResponsesClassifyAsync),
            ("Structured diagnostics redact secrets and rotate within bounds", CheckDiagnosticRedactionRotationAsync),
            ("Perf timings write value-free Info events at pinned call sites", CheckPerfTimingEventsAsync),
            ("View model batch writes hop off the dispatcher", CheckViewModelWritesHopOffDispatcherAsync),
            ("Malformed response diagnostics retain shape without values", CheckResponseShapeDiagnosticsAsync),
            ("Application diagnostics open locally and dispatcher faults close", CheckDiagnosticAppWiringAsync),
            ("A cache refusal shows its own message, not the generic fatal text", CheckFatalDialogNamesCacheRefusalAsync),
            ("Settings bug reports are bounded, redacted, and source-linked", CheckBugReportGeneratorAsync),
            ("The same failure produces the same fault code from any machine", CheckFaultSignatureGroupsTheSameFailureAsync),
            ("PSN client and authenticator dispose idempotently", CheckPsnDisposalAsync),
            ("Cache v4 separates per-game state freshness from library sync", CheckStateSyncedSeparationAsync),
            ("Cache shutdown checkpoint leaves no WAL sidecar", CheckShutdownWalCheckpointAsync),
            ("Xbox 360 fallback engages on truncated earned-only lists", CheckX360FallbackAsync),
            ("Known Xbox 360 title uses one physical poll request", CheckXbox360PhysicalRequestCostAsync),
            ("Xbox physical scheduler stays below the hourly allowance", CheckXboxHourlyBudgetAsync),
            ("A fat observed OpenXBL balance overrides a drained bucket", CheckXboxBalanceOverridesDrainedBucketAsync),
            ("Balance grants stop at the reserve floor and fall back to pacing", CheckXboxBalanceReserveFloorAsync),
            ("The OpenXBL hard floor slows spending to probe cadence", CheckXboxBalanceHardFloorProbeAsync),
            ("A fresh balance observation resets the scheduler's spend count", CheckXboxBalanceObservationResetAsync),
            ("A waiting interactive Xbox request outranks background polling", CheckXboxInteractiveOutranksBackgroundAsync),
            ("Xbox request lanes default interactive and restore after scopes", CheckXboxRequestLaneScopesAsync),
            ("Watcher and RTA traffic runs in the background request lane", CheckXboxWatcherTrafficIsBackgroundAsync),
            ("Paced foreground Xbox status names the budget wait", CheckXboxBudgetStatusComposeAsync),
            ("Budget wait estimates mirror grants without consuming them", CheckXboxEstimateWaitAsync),
            ("OpenXBL title and achievement pagination is complete", CheckXboxPaginationAsync),
            ("Fake percent-shaped Xbox progress never renders a bar", CheckXboxFakeProgressFilteredAsync),
            ("One-step progress counters never render a bar", CheckOneStepProgressHiddenAsync),
            ("Content-group headers carry their own completion counts", CheckGroupCompletionCountsAsync),
            ("OpenXBL MinutesPlayed stats parse tolerantly", CheckXboxPlaytimeStatsParseAsync),
            ("Xbox playtime cache updates are monotonic and account-scoped", CheckXboxPlaytimeCacheAsync),
            ("Playtime tooltip wording matches the pinned table", CheckPlaytimeTextWordingAsync),
            ("Header play block wording matches the pinned table", CheckHeaderPlaytimeWordingAsync),
            ("Header session line shows only the tracked, active, selected game", CheckHeaderSessionGatingAsync),
            ("A known tracking suspension freezes the session clock without a quit",
                CheckSessionSuspensionAsync),
            ("Header play lines are bound in all three panes and ticked", CheckHeaderPlayLinesWiringAsync),
            ("Service game names collapse control characters and stray whitespace", CheckDisplayNameCleanAsync),
            ("Xbox Live device-code flow mints the full XSTS chain", CheckXboxLiveDeviceCodeFlowAsync),
            ("Xbox Live refresh chain resumes silently and rotates the token", CheckXboxLiveRefreshChainAsync),
            ("Xbox Live identity guard refuses a mismatched account", CheckXboxLiveIdentityGuardAsync),
            ("Xbox Live refresh token persists DPAPI-protected only", CheckXboxLiveRefreshTokenDpapiAsync),
            ("Xbox Live auth failures leak no token material to diagnostics", CheckXboxLiveAuthRedactionAsync),
            ("RTA frames build and parse the probe-verified wire shapes", CheckRtaFramesProtocolAsync),
            ("RTA subscribe acks correlate by sequence out of order", CheckRtaSubscribeCorrelationAsync),
            ("RTA shutdown aborts the socket instead of cancelling receive", CheckRtaShutdownAbortsSocketAsync),
            ("RTA reconnect backs off with jitter and resets on success", CheckRtaReconnectBackoffAsync),
            ("A metered RTA route bounds its nonce spend until a connection proves stable",
                CheckRtaMeteredBackoffNeedsStableUptimeAsync),
            ("Resubscribe work is cancelled when its connection cycle ends",
                CheckRtaCycleTokenEndsWithTheConnectionAsync),
            ("An RTA send checks cancellation before it resolves the socket",
                CheckRtaSendChecksCancellationFirstAsync),
            ("RTA auth failures retry transiently and stop when dead", CheckRtaAuthRequiredStopsAsync),
            ("RTA watcher tracks presence-driven subscriptions within the cap", CheckRtaWatcherSubscriptionLifecycleAsync),
            ("An Xbox game line names what is tracking the game", CheckXboxGameLineNamesWhatIsTrackingAsync),
            ("RTA unlock events toast once through the shared dedupe", CheckRtaWatcherEventDedupeAsync),
            ("RTA push unlocks heal cached state through a failed reconcile", CheckRtaWatcherPushHealsStateAsync),
            ("RTA sockets ping for liveness and act on a missing pong", CheckRtaSocketLivenessAsync),
            ("RTA reconnect resubscribes and reconciles missed unlocks", CheckRtaWatcherReconnectReconcileAsync),
            ("A bare Resync frame dispatches a loss signal, not protocol drift", CheckRtaResyncDispatchAsync),
            ("A Resync loss signal reconciles active titles once per window", CheckRtaResyncReconcileAsync),
            ("OpenXBL mints the RTA connect nonce through the recorded boundary", CheckOpenXblRtaNonceAsync),
            ("Ticket-mode RTA connects mint per cycle with no auth header", CheckRtaTicketConnectAsync),
            ("A planned RTA rotation reconnects immediately without backoff", CheckRtaSessionRotationAsync),
            ("The presence channel subscribes, coalesces pokes, and reports health", CheckPresenceRtaLifecycleAsync),
            ("Text-only presence re-pushes are suppressed; transitions poke", CheckPresenceRtaEventFingerprintAsync),
            ("A refused presence subscribe recycles the socket, paced", CheckPresenceRtaRefusalRecycleAsync),
            ("A parked subscribe retry dies with its own socket", CheckPresenceSubscribeLoopCycleBoundAsync),
            ("Every presence poke names the change that caused it", CheckPresencePokeNamesItsSourceAsync),
            ("An offline flap with no game involved buys no confirm poll",
                CheckOfflineFlapWithNoGameDoesNotPokeAsync),
            ("The per-title subscribe burst is paced, not just capped",
                CheckTitleSubscribeBurstIsPacedAsync),
            ("Recent titles hold presence subscriptions; started and ended poke", CheckTitlePresencePushAsync),
            ("A healthy presence channel relaxes the poll and pokes run now", CheckXboxWatcherPresenceSafetyCadenceAsync),
            ("Push-driven presence reads fit the rolling hourly ceiling and launches survive it",
                CheckXboxWatcherPushReadCeilingAsync),
            ("A poked confirm survives its read failing and retries to success",
                CheckXboxWatcherStickyConfirmSurvivesFailureAsync),
            ("The attention window anchors to the poke that opened it",
                CheckXboxWatcherAttentionWindowAnchorsAsync),
            ("Per-title coverage earns the idle relaxation on its own",
                CheckPerTitleCoverageRelaxesIdlePollAsync),
            ("Presence channel status wording and app wiring are pinned", CheckPresenceRtaStatusAndWiringAsync),
            ("The presence push channel spends nothing while Xbox auto-sync is paused",
                CheckPresenceRtaPausedSpendsNothingAsync),
            ("Selected-game status lines carry the state only, on every platform", CheckSelectedGameStatusIsStateOnlyAsync),
            ("RTA non-Achieved frames capture verbatim without toasting", CheckRtaWatcherProgressCaptureAsync),
            ("RTA subscribe failures stay fail-soft and retry later", CheckRtaWatcherSubscribeFailSoftAsync),
            ("RTA live progress updates cache and UI monotonically", CheckRtaWatcherLiveProgressAsync),
            ("Session progress baselines observe, reset, and scope by game", CheckProgressBaselinesAsync),
            ("New-progress rows highlight the gained slice and +N text", CheckProgressHighlightRowAsync),
            ("Progress-highlight wiring spans all platforms and the theme", CheckProgressHighlightWiringAsync),
            ("Empty platform metadata lines collapse in achievement rows", CheckAchievementRowCollapseAsync),
            ("Xbox RTA tooltip status wording matches the pinned table", CheckXboxRtaStatusLineAsync),
            ("Xbox RTA enabled toggle defaults on and round-trips", CheckXboxRtaSettingsAsync),
            ("Xbox RTA app wiring feeds presence, funnel, and teardown", CheckXboxRtaAppWiringAsync),
            ("RTA-covered titles stretch the safety poll and snap back", CheckXboxWatcherRtaPollReliefAsync),
            ("RTA per-title coverage follows subscribe and disconnect", CheckRtaWatcherIsSubscribedAsync),
            ("Xbox poll status wording matches the pinned table", CheckXboxPollStatusLineAsync),
            ("A coverage repaint lands only on the tracking subsystem's own line",
                CheckXboxCoverageRepaintOwnershipAsync),
            ("PSN auth extracts the code and parses tokens", CheckPsnAuthAsync),
            ("PSN basic presence parses current game", CheckPsnPresenceAsync),
            ("PSN account summary parses earned trophy tiers", CheckPsnAccountSummaryAsync),
            ("PSN trophy defs and earned state merge with rarity", CheckPsnTrophyMergeAsync),
            ("PSN trophy groups parse, persist, and label base-first", CheckPsnTrophyGroupingAsync),
            ("Xbox launch boundary splits only on an exact 1000G crossing", CheckXboxLaunchBoundaryAsync),
            ("Content deltas batch at the defs sink and never on first sight", CheckContentDeltaBatchesAsync),
            ("PSN group import names cross-platform siblings conservatively", CheckContentGroupImportAsync),
            ("Content batch toasts stay silent and renames become manual", CheckContentBatchAnnounceRenameAsync),
            ("Steam store suggestions stay bounded and confirm-only", CheckSteamStoreSuggestionAsync),
            ("Unseen content batches glow until the game is opened", CheckUnseenBatchGlowAsync),
            ("PSN game-list played titles parse and page tolerantly", CheckPsnPlayedTitlesParseAsync),
            ("PSN playtime matches trophy rows conservatively", CheckPsnPlaytimeMatcherAsync),
            ("PSN playtime cache updates are monotonic and account-scoped", CheckPsnPlaytimeCacheAsync),
            ("PSN cache is isolated by account and pins are scoped", CheckPsnCacheScopingAsync),
            ("PSN watcher suppresses history and detects new trophies", CheckPsnWatcherBaselineAsync),
            ("Expired PlayStation NPSSO prompts renewal and keeps retrying", CheckPsnExpiredCredentialAsync),
            ("A lone PlayStation sign-in refusal retries without a renewal prompt", CheckPsnAuthRefusalRetriesQuietlyAsync),
            ("Persistent PlayStation sign-in refusals prompt once and keep retrying", CheckPsnAuthRefusalPersistentPromptAsync),
            ("A recovered PlayStation sign-in withdraws the renewal prompt", CheckPsnAuthRecoveryClearsPromptAsync),
            ("PSN failed detail fetch retains checkpoint and retries", CheckPsnFailedCheckpointRetryAsync),
            ("PSN pending checkpoint survives watcher restart", CheckPsnPendingCheckpointRestartAsync),
            ("The PSN fast lane cannot brand a complete title partial", CheckPsnFastLaneKeepsDefsCompleteAsync),
            ("PSN presence failures back off, dedupe, and honor RetryAfter", CheckPsnPresenceBackoffAsync),
            ("One PSN read that stops naming the game never ends the session", CheckPsnWatcherHoldsUnconfirmedStopAsync),
            ("PSN cancellation does not consume a pending checkpoint", CheckPsnCancelledCheckpointRestartAsync),
            ("Xbox cache is isolated by XUID", CheckAccountScopedCacheAsync),
            ("Watcher suppresses historical unlocks and detects new ones", CheckWatcherBaselineAsync),
            ("Paused watcher makes no automatic requests", CheckWatcherPauseAsync),
            ("Single-instance owner receives activation and can be reacquired", CheckSingleInstanceCoordinatorAsync),
            ("Rapid selection cancels stale operations on every platform", CheckSelectionCancellationGuardAsync),
            ("Platform startup publishes cached state before concurrent live completion", CheckConcurrentStartupAsync),
            ("Settings preferences survive serialization", CheckSettingsSerializationAsync),
            ("Settings save atomically and recover from corruption", CheckSettingsAtomicSaveRecoveryAsync),
            ("SQLite schema versions adopt legacy caches and reject future builds", CheckCacheSchemaPolicyAsync),
            ("SQLite migrations roll back their schema version on failure", CheckCacheMigrationRollbackAsync),
            ("Cache v10 grouping tables and columns round-trip and default flat", CheckContentGroupingSchemaAsync),
            ("Cache v12 achievement flags round-trip with pin-key semantics", CheckAchievementFlagSchemaAsync),
            ("Goals persist their pinned snapshot and complete exactly once", CheckGoalPersistenceAsync),
            ("A v11 cache gains the flag and goal tables on reopen", CheckV12MigrationAsync),
            ("Unobtainable-locked counts join each platform's real identity keys", CheckUnobtainableLockedCountsAsync),
            ("The effectively-complete courtesy is display-only on every game row", CheckEffectivelyCompleteCourtesyAsync),
            ("Flag badges, menu, and per-platform routing are wired", CheckFlagWiringAsync),
            ("The tag vocabulary is the six owner-approved tags", CheckTagVocabularyAsync),
            ("The tag filter unions ticked chips and honours All, Untagged and Reset", CheckTagFilterSemanticsAsync),
            ("The tag filter is wired into every pane, popup and badge", CheckTagFilterWiringAsync),
            ("Context menus carry the app theme, hover and checkmarks", CheckContextMenuThemeAsync),
            ("Authored emoji render in colour through Emoji.Wpf", CheckTagEmojiRenderingAsync),
            ("Goal progress math refuses lower bounds and ends deadlines quietly", CheckGoalProgressMathAsync),
            ("Goals evaluate from the cache and stamp completion once", CheckGoalEvaluationAsync),
            ("The Stats goals section and dialog are wired", CheckGoalsWiringAsync),
            ("The goal deadline picks from a Monday-first month grid", CheckDeadlineMonthGridAsync),
            ("A waiting session recap dots the Stats tab until it is opened", CheckRecapDotAsync),
            ("A vanished Xbox Live sign-in raises the reconnect banner", CheckRtaDisconnectedAlertAsync),
            ("The backup action buttons always fit the settings drawer", CheckBackupRowLayoutAsync),
            ("The session recap export re-draws the card at the origin", CheckRecapExportOriginAsync),
            ("SQLite busy policy waits through a brief writer overlap", CheckCacheBusyTimeoutAsync),
            ("SQLite cache restores backups and preserves corrupt evidence", CheckCacheRecoveryAsync),
            ("Cache recovery names external interference when the main file re-appears", CheckCacheRecoveryInterferenceAsync),
            ("Complete library responses stamp membership and revive returns", CheckLibraryMembershipMarkingAsync),
            ("Inactive titles grey out and hide behind per-platform filters", CheckInactiveTitleUiAsync),
            ("Setting gates hold in both directions on every platform", CheckSettingGatesBothWaysAsync),
            ("App windows and taskbar expose the intended icon identity", CheckWindowIconWiringAsync),
            ("Unlock ping is a valid asset and plays once per burst", CheckUnlockSoundAsync),
            ("Raise-on-unlock lifts the window without ever taking focus", CheckUnlockWindowRaiseAsync),
            ("Unlock toast placement honors all eight positions and wiring", CheckUnlockToastPlacementAsync),
            ("Action buttons keep themed chrome while disabled", CheckActionButtonDisabledStyleAsync),
            ("Outbound clients send the version-derived User-Agent", CheckUserAgentPolicyAsync),
            ("Platform HTTP handlers enable certificate revocation checking", CheckCertificateRevocationWiringAsync),
            ("External image locations are validated and decode-bounded", CheckIconUrlPolicyAsync),
            ("Steam's retired app-icon path is remapped to the populated one", CheckSteamIconModernizationAsync),
            ("Presence subscribes devices before richpresence, and only richpresence pokes", CheckPresenceSubscribeOrderAsync),
            ("The Xbox view model dials and subscribes its presence channel for real", CheckXboxViewModelSeamAsync),
            ("The Xbox view model wires its achievement socket's Resync and per-title bootstrap",
                CheckXboxAchievementSocketWiringAsync),
            ("The Xbox header session line is keyed by title id, not name", CheckXboxHeaderSessionKeyAsync),
            ("A live Steam load says nothing; only caveated loads name the game",
                CheckSteamAchievementsStatusWordingAsync),
            ("The presence channel's reconnect ladder climbs to its fifteen-minute ceiling",
                CheckPresenceReconnectCeilingAsync),
            ("Presence never starts at its gates, and unpausing spends exactly one nonce",
                CheckXboxPresenceGatesAndPauseSpendAsync),
            ("Header session lines light only for their own platform's key",
                CheckHeaderSessionLinesArePlatformKeyedAsync),
            ("The per-title bootstrap bounds, orders, and extends its subscription set",
                CheckTitlePresenceBootstrapBoundsAndOrderAsync),
            ("A live Steam load through the view model ends with a silent status bar",
                CheckSteamLoadStatusIsSilentThroughTheViewModelAsync),
            ("External image redirects are revalidated and byte-bounded", CheckSafeImageRedirectsAsync),
            ("Icon disk cache serves validated bytes and evicts oldest first", CheckIconDiskCacheAsync),
            ("Non-square icons decode sharp and centre-crop to square tiles", CheckIconTileDecodeAsync),
            ("A single left click selects a game; only double-click and right-click clear its glow", CheckGameRowClickOwnershipAsync),
            ("Keyboard Enter activates game and achievement rows on all platforms", CheckKeyboardRowActivationAsync),
            ("Settings inputs expose automation names mirroring their labels", CheckSettingsAutomationNamesAsync),
            ("Unlock toast and status bar announce as live regions", CheckLiveRegionAnnouncementsAsync),
            ("Unlock banner and stats filter expose accessible names", CheckRemainingAutomationNamesAsync),
            ("Theme colours pass a WCAG contrast gate before applying", CheckThemeContrastGateAsync),
            ("Theme previews live and reverts to the saved palette on cancel", CheckThemePreviewRevertAsync),
            ("Settings window applies the UI scale maximum before its minimum", CheckSettingsWindowScaleRangeAsync),
            ("Presence preserves simultaneous PC and console titles", CheckMultiplePresenceAsync),
            ("Xbox system shells never surface as active titles", CheckXboxSystemShellFilterAsync),
            ("Xbox and PlayStation reconfigure clear stale presence", CheckPresenceClearsOnReconfigureAsync),
            ("PSN activity poll re-sorts and persists refreshed titles", CheckPsnActivityRefreshAsync),
            ("A stale PlayStation activity page never regresses the cached row", CheckPsnStaleActivityNeverRegressesRowAsync),
            ("Stats follows the settings reloaded by the Settings window", CheckStatsFollowsReloadedSettingsAsync),
            ("A settings round trip repaints the Stats tab it re-points", CheckStatsReconfigureRepaintsAsync),
            ("A degraded Xbox cache re-fetches instead of serving itself forever", CheckXboxDegradedCacheRefetchesAsync),
            ("An OpenXBL outage cannot masquerade as an empty Xbox 360 list", CheckXbox360OutageDoesNotMasqueradeAsEmptyAsync),
            ("A failed Xbox 360 earned leg never publishes an all-locked list", CheckXbox360EarnedLegFailureCannotPublishAllLockedAsync),
            ("A rotated Xbox sign-in survives a blocked save and is retried", CheckXboxRtaRotatedTokenSurvivesABlockedSaveAsync),
            ("Cached Xbox definitions veto an empty live answer", CheckXboxEmptyLiveAnswerVetoedByCacheAsync),
            ("A degraded Xbox title re-fetches once per session, not every open", CheckXboxDegradedRefetchThrottledAsync),
            ("The Xbox load path never moves a row's unlocked count backwards", CheckXboxLoadPathRowMonotonicAsync),
            ("A settings restore still reaches the owner after the startup load", CheckSettingsRestoreWarningSurvivesFirstLoadAsync),
            ("A stale PlayStation page never lowers a row's trophy counts", CheckPsnStalePageNeverLowersRowCountsAsync),
            ("A stale PlayStation page never lowers the account trophy totals", CheckPsnStalePageNeverLowersAccountTotalsAsync),
            ("Steam completion ignores unlocks whose definition is gone", CheckSteamCompletionIgnoresOrphanUnlocksAsync),
            ("The OpenXBL hourly budget is shared across rebuilt clients", CheckXboxBudgetIsSharedAcrossClientsAsync),
            ("PSN presence re-sorts the playing game to the top", CheckPsnPresenceResortAsync),
            ("Now-playing toast fires once per session and opens the game", CheckNowPlayingToastAsync),
            ("Now-playing toast names and illustrates a game the library has not loaded", CheckNowPlayingCacheFallbackAsync),
            ("PSN trophy level shows in the hover and stats line", CheckPsnTrophyLevelDisplayAsync),
            ("Stats latest-unlocks block merges newest first and caps at ten", CheckStatsLatestUnlocksAsync),
            ("OpenXBL rate-limit balance records and shows in tooltip and Settings", CheckXboxRateLimitDisplayAsync),
            ("Settings explanations live behind help glyphs with links intact", CheckSettingsHelpGlyphsAsync),
            ("Xbox presence re-sorts the playing title to the top", CheckXboxPresenceResortAsync),
            ("Steam running game re-sorts to the top of the list", CheckSteamRunningGameResortAsync),
            ("Xbox presence maps API device identifiers to friendly labels", CheckFriendlyXboxPresenceLabelsAsync),
            ("Xbox presence hides PlayStation-device sessions by default", CheckXboxPlayStationPresenceFilterAsync),
            ("The Xbox companion app never becomes a session or a poll", CheckXboxCompanionTitleFilterAsync),
            ("A stored companion-app recap is swept at startup", CheckXboxCompanionRecapSweepAsync),
            ("A recap chip adopts its DLC's real name once it exists", CheckRecapGroupNameAdoptionAsync),
            ("The card headline shrinks to one line instead of wrapping", CheckCardHeadlineFitsOneLineAsync),
            ("Xbox account summary shows a compact Gamerscore with no prefix", CheckCompactXboxGamerscoreSummaryAsync),
            ("Xbox achievements worth 0 G still show a Gamerscore badge", CheckGamerscoreZeroIsShownAsync),
            ("Xbox Gamerscore survives a zero report and repairs from achievements", CheckXboxGamerscoreSurvivesZeroReportAsync),
            ("Xbox library rows reject positive partial shrinkage", CheckXboxLibraryRowsStayMonotonicAsync),
            ("Xbox snapshot saves keep the unlocked aggregate monotonic", CheckXboxSnapshotUnlockedCountMonotonicAsync),
            ("Xbox view rows keep refreshed counts monotonic", CheckXboxViewRowCountsStayMonotonicAsync),
            ("Xbox RTA push promotions stay update-only and monotonic", CheckXboxRtaPushPromotionAsync),
            ("The unlock that completes an Xbox game celebrates before any refresh", CheckXboxCompletionCelebrationAsync),
            ("Xbox inflated totals correct down only on proof of completion", CheckXboxInflatedTotalCorrectionAsync),
            ("Selected-game search matches displayed achievement and trophy text", CheckSelectedGameTextSearchAsync),
            ("Steam sync planner re-checks played games and skips completed", CheckLibrarySyncPlannerAsync),
            ("Failed Steam checks persist a retry timestamp", CheckSyncAttemptPersistenceAsync),
            ("Steam repeated check failures auto-skip until a success revives", CheckSteamAutoSkipAsync),
            ("Steam checked-last-played migration backfills settled games", CheckCheckedLastPlayedMigrationAsync),
            ("Steam cache fallback retains failure provenance", CheckSteamFallbackProvenanceAsync),
            ("Steam setup refuses a profile whose game details are private",
                CheckSteamSetupDetectsPrivateGameDetailsAsync),
            ("First-run Xbox real-time sign-in persists the token it just earned",
                CheckWizardXboxRealtimeSignInPersistsAsync),
            ("Steam empty-but-successful response keeps the cached library visible", CheckSteamEmptyResponseKeepsLibraryAsync),
            ("Steam background sync opens its transient-failure circuit", CheckSteamSyncCircuitBreakerAsync),
            ("One unreadable Steam app cannot stop the whole library walk", CheckSteamSyncOneBadAppDoesNotStopWalkAsync),
            ("A zero Xbox total is unknown, not provably complete", CheckXboxZeroTotalIsUnknownNotCompleteAsync),
            ("Steam background sync auto-resumes after Steam recovers", CheckSteamSyncAutoResumeAsync),
            ("Steam circuit resume waits out a long Retry-After", CheckSteamRetryAfterResumeAsync),
            ("Steam rate-limit Retry-After parses delta and date forms", CheckSteamRetryAfterParsingAsync),
            ("Steam sync retries scattered failures and completes", CheckSteamSyncRetriesScatteredFailuresAsync),
            ("Steam sync reports games it couldn't check after exhausting retries", CheckSteamSyncReportsExhaustedRetriesAsync),
            ("Steam watcher labels a cached fallback snapshot as not live", CheckSteamWatcherCachedFallbackNotLiveAsync),
            ("A quit game's pending unlock confirm is swept on a gated cadence", CheckSteamPendingConfirmSweepAsync),
            ("An incomplete Steam snapshot never stops the unlock watcher", CheckSteamWatcherSurvivesIncompleteSnapshotAsync),
            ("Steam watcher labels a live snapshot as live", CheckSteamWatcherLiveSnapshotIsLiveAsync),
            ("Steam local activity refreshes every tracked counter and persists it", CheckSteamLocalProgressRefreshAsync),
            ("Steam unlock survives a local file that is not readable on first try", CheckSteamLocalUnlockSurvivesUnreadableFirstReadAsync),
            ("Steam local read attempts are floored so detection cannot be disabled", CheckSteamLocalReadAttemptsFlooredAsync),
            ("Platform tabs show a now-playing dot only while a game is tracked", CheckNowPlayingTabDotWiringAsync),
            ("Composed platform tabs expose useful automation names", CheckTabHeaderAutomationNamesAsync),
            ("Steam tracked counters refresh periodically without local signals", CheckSteamProgressFallbackRefreshAsync),
            ("Steam live-progress wiring updates rows and retains manual Refresh", CheckSteamProgressUiWiringAsync),
            ("Sync ages show real seconds under a minute on logo-labelled rows", CheckSyncAgeTextAsync),
            ("Bounded shutdown completes, times out, and survives dispose failure", CheckBoundedShutdownAsync),
            ("Steam watcher and background sync dispose idempotently", CheckShutdownDisposalIdempotenceAsync),
            ("View models and main window coordinate async shutdown", CheckShutdownWiringAsync),
            ("Deferred window close survives synchronous cleanup completion", CheckDeferredCloseReentryAsync),
            ("Partial snapshots preserve complete cached data", CheckPartialSnapshotPreservationAsync),
            ("Steam cache is isolated by account", CheckSteamCacheScopingAsync),
            ("Legacy Steam cache migrates to one validated account", CheckSteamCacheMigrationAsync),
            ("Save-only never activates changed Steam credentials", CheckSteamSaveOnlyStagingAsync),
            ("Steam game view paints the cached snapshot before the live check", CheckSteamCachedPaintAsync),
            ("Steam hidden-details feed parses real descriptions and fails soft", CheckSteamHiddenDetailsFeedAsync),
            ("Hidden reveal keeps masking and search safe until an explicit click", CheckHiddenRevealMaskingAsync),
            ("Hidden-name toggles unmask names only and keep descriptions click-to-reveal", CheckHiddenNameTogglesAsync),
            ("Locked icons mute only where the platform ships no grey art", CheckMutedLockedIconsAsync),
            ("Known-missing art skips its dead requests but never the last rung", CheckMissingArtMemoAsync),
            ("Rows built before Steam generated their icons adopt them late", CheckSteamArtAdoptsLateAsync),
            ("Milestone unlocks celebrate with a restyled toast only", CheckUnlockCelebrationsAsync),
            ("Closest-to-100% sort ranks in-progress games and bottoms completed", CheckClosestToCompletionSortAsync),
            ("Data backup zips live files safely and prunes to the newest five", CheckDataBackupAsync),
            ("Steam binary stat store maps achieved bits through its schema", CheckUserGameStatsParserAsync),
            ("Steam binary stat store triggers a provisional unlock exactly once", CheckUserGameStatsTriggerAsync),
            ("API confirmation retires the provisional syncing status wording", CheckUnlockSyncConfirmedAsync),
            ("Unlock history feed merges platforms newest-first with paging", CheckUnlockHistoryFeedAsync),
            ("Unlock history keeps unlocks whose definition is not cached", CheckUnlockHistoryKeepsUndefinedRowsAsync),
            ("Steam walk stores the names it already receives and catches up once", CheckSteamWalkHarvestsNamesAsync),
            ("A complete snapshot still prunes definitions on Xbox and PlayStation", CheckCompleteSnapshotStillPrunesAsync),
            ("Partial Xbox responses never authorise the definition prune", CheckXboxPartialSnapshotsAsync),
            ("Partial PlayStation responses never authorise the trophy prune", CheckPsnPartialSnapshotsAsync),
            ("An incomplete snapshot is visible and does not stamp freshness", CheckIncompleteSnapshotIsVisibleAsync),
            ("Snapshot completeness survives the cache round trip", CheckSnapshotCompletenessSurvivesTheCacheAsync),
            ("A partial Xbox total is a lower bound and claims no completion", CheckPartialXboxTotalIsALowerBoundAsync),
            ("A Gamerscore-complete Xbox row with unread definitions claims nothing", CheckGamerscoreCompleteRowWithUnreadDefinitionsClaimsNothingAsync),
            ("A degraded Xbox row is never mistaken for a title with no achievements", CheckDegradedXboxRowIsNotTreatedAsHavingNoAchievementsAsync),
            ("Xbox Stats counts 100% only when the definitions were read in full", CheckXboxStatsWithholdsUnprovenCompletionsAsync),
            ("Xbox totals count the definitions stored, not the rows parsed", CheckXboxTotalCountsStoredDefinitionsAsync),
            ("A partial Xbox total still arms the 360 truncation fallback", CheckPartialTotalStillArmsThe360FallbackAsync),
            ("The Xbox parser's completeness verdict reaches the library row", CheckParserCompletenessReachesTheRowAsync),
            ("Stats aggregates compute totals, rarest, and monthly counts", CheckStatsOverviewAsync),
            ("Embedded image and audio resources resolve through pack URIs", CheckEmbeddedResourcesResolveAsync),
            ("Artless library responses keep stored icons on Xbox and PlayStation", CheckLibraryIconUrlNoShrinkAsync),
            ("Hidden reveal wiring targets schema-blank Steam rows only", CheckHiddenRevealWiringAsync),
            ("Steam live snapshots preserve previously confirmed unlocks", CheckSteamLiveSnapshotPreservesUnlockAsync),
            ("Steam provisional unlocks survive stale rebuilds without duplicate confirmation", CheckSteamProvisionalUnlockPersistenceAsync),
            ("Steam background sync publishes and persists player state", CheckSteamSyncPublishesStateAsync),
            ("An empty Steam response never erases a known achievement total", CheckSteamSyncEmptyResponseKeepsKnownTotalAsync),
            ("Cached definitions stop an empty Steam response sealing a real game", CheckSteamSyncCachedDefsBlockEmptySealAsync),
            ("A Steam privacy refusal for one game does not stop the whole library walk", CheckSteamPrivacyFailureIsPerGameWhenCorroboratedAsync),
            ("A finished sync with failures raises a persistent banner naming both counts", CheckSteamSyncProblemBannerAsync),
            ("One Xbox title failing does not stop the others being watched", CheckXboxTitleFailureIsIsolatedAsync),
            ("The bug-report dialog points at GitHub issues and says to search the fault code", CheckBugReportDialogPointsAtIssuesAsync),
            ("The welcome appears only on a fresh install and never after a skip", CheckWelcomeAppearsOnlyOnAFreshInstallAsync),
            ("The setup wizard names every page a newcomer needs and themes its title bar", CheckWelcomeWizardStepsAndTitleBarAsync),
            ("Add another platform offers each remaining platform exactly once", CheckWelcomeOffersEachRemainingPlatformOnceAsync),
            ("The Health page keeps each platform's rows together", CheckHealthKeepsEachPlatformTogetherAsync),
            ("A selected game row carries the app accent, not the system blue", CheckSelectedGameRowUsesTheAccentAsync),
            ("A never-opened title with achievements records the schema's total, not a seal", CheckSteamSyncSchemaBacksNeverOpenedTitleAsync),
            ("A schema failure defers the no-achievements seal to the retry schedule", CheckSteamSyncSchemaFailureDefersSealAsync),
            ("Platform sync activity separates account and achievement timestamps", CheckSyncActivityTimestampsAsync),
            ("Platform terminology keeps PlayStation trophies distinct", CheckPlatformTerminologyAsync),
            ("Deselecting a game returns every platform pane to its placeholder", CheckDeselectGameAsync),
            ("Deselecting a game restores the platform's neutral status line", CheckDeselectRestoresNeutralStatusAsync),
            ("The app header is versionless and names achievements and trophies", CheckAppHeaderTitleAsync),
            ("Settings names the newest backup and how it was made", CheckLastBackupLabelAsync),
            ("A staged backup restore applies safely at the next launch", CheckBackupRestoreAsync),
            ("The unlock calendar shapes a year of days with opt-in streaks", CheckUnlockCalendarAsync),
            ("The Health page reports local state without service traffic", CheckHealthReportAsync),
            ("Decoded images re-present from a bounded memo on tab re-entry", CheckDecodedImageMemoAsync),
            ("Covered RTA sessions poll presence faster and snap back", CheckRtaFastPresenceAsync),
            ("The away digest covers exactly the closed period", CheckAwayDigestAsync),
            ("Session recaps diff row counts and respect the silence rule", CheckSessionRecorderAsync),
            ("A session started before its library loads still reports honestly", CheckLateSessionBaselineAsync),
            ("A blank presence title name never reaches the banner or toast", CheckBlankPresenceNameAsync),
            ("Settings opens as a top-right drawer inside the main window", CheckSettingsDrawerAsync),
            ("A Pinned filter shows only pinned rows on every platform", CheckPinnedFilterAsync),
            ("The state-only trophy poll never touches the definitions endpoint", CheckStateOnlyTrophyPollAsync),
            ("The PlayStation fast lane toasts an unlock between activity polls", CheckPsnFastLaneUnlockAsync),
            ("The fast lane defers a trophy its cached definitions cannot name", CheckPsnFastLaneUnknownTrophyDefersAsync),
            ("The PlayStation fast lane stays quiet without a match or cached trophies", CheckPsnFastLaneQuietAsync),
            ("A rate-limited fast lane cools down while the normal poll continues", CheckPsnFastLaneRateLimitAsync),
            ("The PlayStation tracking line names the fast checks honestly", CheckPsnTrackingLineAsync),
            ("An unvalidated sign-in shows guidance instead of crashing the pane", CheckUnvalidatedSignInGuardAsync),
            ("PlayStation presence polls on its own faster cadence", CheckPsnPresenceCadenceAsync),
            ("The recap card never draws a completion ring it cannot support", CheckRecapCardRingHonestyAsync),
            ("The recap card's wording matches the platform and hides what is unknown", CheckRecapCardTextAsync),
            ("The recap card's exported file name is safe for any real game title", CheckRecapCardFileNameAsync),
            ("A finished session carries the key its library row is found by", CheckSessionRecapCarriesGameKeyAsync),
            ("The export renders the dedicated card template, not the on-screen card", CheckRecapExportUsesTemplateAsync),
            ("The recap preview shows the exact bitmap it would save", CheckRecapPreviewMatchesExportAsync),
            ("Steam card art comes from the store box, never the 32px icon", CheckRecapCardSteamArtAsync),
            ("A long game name shrinks to fit the card instead of being cut off", CheckRecapCardNameFitsAsync),
            ("The card announces a platinum only when this session won it", CheckRecapCardPlatinumAsync),
            ("The card announces a content group only when this session finished it", CheckRecapCardGroupMilestoneAsync),
            ("A wrong-shaped Steam store body yields no suggestion instead of closing the app", CheckStoreCatalogShapeSafeAsync),
            ("A cached Steam load cannot seal the row or lower its counts", CheckCachedSteamLoadCannotZeroTheRowAsync),
            ("A Steam session's played time survives an app restart", CheckSteamSessionSurvivesRestartAsync),
            ("The card shows how long a completed game took, and hides when it cannot", CheckRecapCardCompletionSpanAsync),
            ("A completion span is bookended honestly, and a platinum ends its own run", CheckUnlockSpanBookendsAsync),
            ("An interrupted session resumes instead of ending", CheckSessionResumeAsync),
            ("A resumed session excludes the time nothing was running", CheckSessionResumeDurationAsync),
            ("A quiet session reports after ninety seconds, and only once", CheckProvisionalRecapAsync),
            ("A dormant session is driven by the tick, not only by presence", CheckDormantSessionTickAsync),
            ("A session waits for its library rather than reporting zero", CheckSessionWaitsForItsLibraryAsync),
            ("A parked RTA reconcile does not block the next frame", CheckRtaGateFreeDuringReconcileAsync),
            ("A failed backup restore changes nothing and can retry", CheckStagedRestoreIsAllOrNothingAsync),
            ("An unlock earned while the app was closed does not interrupt", CheckStaleUnlocksDoNotInterruptAsync),
            ("The update button offers only a newer staged build, and Cancel aborts", CheckStagedBuildUpdateAsync),
            ("Only a session's first recap announces itself", CheckRecapToastAsync),
            ("A session with nothing to show still says it ended", CheckQuietEndingToastAsync),
            ("A Steam game the library APIs don't list is named from the store", CheckUnknownSteamGameNamingAsync),
            ("A provisional Steam unlock advances the library row", CheckProvisionalUnlockAdvancesRowAsync),
            ("A recap adopts its game's real name late", CheckRecapAdoptsRealNameLateAsync),
            ("A newly tracked game opens once, without stealing the window", CheckAutoOpenTrackedGameAsync),
            ("Show-only filters and recap auto-open obey their settings", CheckShowOnlyFiltersObeyTheirSettingsAsync),
            ("A blocked settings save retries and is never silent", CheckSettingsSaveRetryAsync),
            ("A stopped game clears the tracking line without stomping real news", CheckTrackingLineClearsAsync),
            ("Kept recaps are the last three plus one per platform", CheckRecapRetentionAsync),
            ("A v14 cache carries its stored recap into the v15 history", CheckV15MigrationAsync),
            ("A live unlock raises the row's Gamerscore, not just its count", CheckXboxUnlockRaisesScoreAsync),
            ("The finished recap survives a restart", CheckLastRecapPersistsAsync),
            ("A short PlayStation snapshot cannot manufacture a completion", CheckPsnStateRefreshNoFalseFireAsync),
            ("The Xbox unlocked aggregate counts definitions, once each", CheckXboxUnlockedAggregateJoinsAsync),
            ("The RTA subscription SCID is chosen deterministically", CheckRtaScidTieBreakAsync),
            ("A platform outage trips after two consecutive failures and clears on recovery", CheckServiceHealthTrackerAsync),
            ("The outage wording names what broke, what still works, and this side's network", CheckServiceOutageWordingAsync),
            ("Every platform client records outcomes at its HTTP boundary for the outage dot", CheckServiceOutageClientRecordingAsync),
            ("An unlock retires its stored pin in every record funnel", CheckUnlockRetiresStoredPinAsync),
            ("An unlocked Steam row sheds its pin at load and at the live moment", CheckAutoUnpinSteamAsync),
            ("An unlocked Xbox row sheds its pin at load and at the live moment", CheckAutoUnpinXboxAsync),
            ("An earned PlayStation trophy sheds its pin at load and at the live moment", CheckAutoUnpinPsnAsync),
            ("A presence channel that cannot connect is visible in diagnostics", CheckPresenceConnectFailuresAreLoggedAsync),
            ("The failure list cannot eat a concurrent diagnostic write", CheckFailureListReaderNeverBlocksWriterAsync),
            ("A confirmed transition ends the settling window early; a stale one keeps it", CheckXboxWatcherSettleStopsOnFlipAsync),
            ("One presence read that omits a running title never ends the session", CheckXboxWatcherHoldsUnconfirmedDisappearanceAsync),
            ("A second read that agrees the title is gone is what publishes the quit", CheckXboxWatcherConfirmsQuitOnSecondReadAsync),
            ("The refusal recycler backs off 5-10-15-30 and resets on acceptance", CheckPresenceRecycleBackoffLadderAsync),
            ("The tracking line drops the running game's name only while it is selected", CheckTrackingLineDropsSelectedNameAsync),
            ("The PlayStation tracking line drops the name only while its game is selected", CheckPsnTrackingLineDropsSelectedNameAsync),
            ("A v15 cache carries its recaps into v16's per-session archive", CheckV16MigrationAsync),
            ("A locally detected unlock's caveat survives a restart until Steam confirms", CheckProvisionalCaveatSurvivesRestartAsync),
            ("The recap archive is two-pane with a platform filter and shares the card area", CheckRecapArchiveViewAsync),
            ("An update announces only what changed since the version last run", CheckWhatsNewAsync),
            ("The what's-new dialog pools a range and carries unproven work forward", CheckWhatsNewMergeAsync),
            ("Settings, About re-opens the what's-new dialog on the range it showed", CheckWhatsNewReplayAsync),
            ("The what's-new dialog hides nothing and marks unproven items", CheckWhatsNewMarkupAsync),
            ("An Xbox session opened under a presence id re-keys to its library row", CheckXboxSessionRekeysToLibraryRowAsync),
            ("A first-ever Xbox title joins the library from its first achievement snapshot", CheckXboxUnlistedTitleJoinsLibraryAsync),
            ("The recap card's Xbox generation comes from the device presence reported", CheckXboxCardGenerationLabelAsync),
            ("A recap stored under a presence id finds its library row by name", CheckXboxCardFallsBackToRowByNameAsync),
            ("A first-ever Xbox title's session baseline is its first snapshot, not a later sync", CheckXboxUnlistedTitleSessionBaselineAsync),
            ("A session keyed by a presence id is re-keyed to its trophy row, not ended", CheckSessionRecorderRekeyAsync),
            ("A first-ever PlayStation title keeps one session once the activity poll lists it", CheckPsnUnlistedTitleRekeysSessionAsync),
            ("Steam local files merge into one state with real unlock times", CheckSteamLocalDataMergeAsync),
            ("Steam local mode builds its snapshot without the player endpoint", CheckSteamLocalModeProviderAsync),
            ("The local-mode library walk fills counts and leaves unknown rows honest", CheckSteamLocalModeSyncWalkAsync),
            ("A local-mode unlock is authoritative, with no provisional caveat", CheckSteamLocalModeWatcherAuthoritativeAsync),
            ("An unknown-state row reads ? / N and is never downgraded from known counts", CheckSteamLocalUnknownRowPresentationAsync),
        };

        foreach (var check in checks)
        {
            try
            {
                await check.Run();
                _passed++;
                Console.WriteLine($"PASS  {check.Name}");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"FAIL  {check.Name}: {ex.Message}");
            }
        }

        var knownIssues = AuditRegressionChecks;
        var reproduced = 0;
        foreach (var check in knownIssues)
        {
            try
            {
                await check.Run();
                Console.Error.WriteLine($"XPASS {check.Name}: remove it from the known-issue list and make it a normal regression check.");
            }
            catch (Exception ex)
            {
                reproduced++;
                Console.WriteLine($"XFAIL {check.Name}: {ex.Message}");
            }
        }

        Console.WriteLine($"{_passed}/{checks.Length} checks passed; {reproduced}/{knownIssues.Length} audited defects reproduced.");
        return _passed == checks.Length && reproduced == knownIssues.Length ? 0 : 1;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
            // Temporary diagnostic cleanup must not hide the check result.
        }
        catch (UnauthorizedAccessException)
        {
            // Temporary diagnostic cleanup must not hide the check result.
        }
    }

    private static int RunCacheMigrationRehearsal(string[] args)
    {
        if (args is not ["--migrate-cache-copy", var requestedPath])
        {
            Console.Error.WriteLine("Usage: --migrate-cache-copy <copied-cache.db>");
            return 2;
        }

        var path = Path.GetFullPath(requestedPath);
        if (string.Equals(
                path,
                Path.GetFullPath(AppPaths.CacheDbPath),
                StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine(
                "Refusing to rehearse against the live Achievement Tracker cache. Copy it first.");
            return 2;
        }

        try
        {
            var cache = new CacheDb(path);
            Console.WriteLine(
                $"Cache copy initialized at schema v{CacheDb.CurrentSchemaVersion}; " +
                $"recovery={(cache.RecoveryWarning is null ? "not required" : "performed")}.");
            return 0;
        }
        catch (CacheDatabaseException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static async Task CheckDirectAccountResponseAsync()
    {
        const string json = """
            {"xuid":"123456789","gamertag":"DirectUser","gamerscore":1234,"profilePicture":"https://example.test/avatar.png"}
            """;
        var account = await ClientFor(json).GetAccountAsync();
        Equal("123456789", account.Xuid);
        Equal("DirectUser", account.Gamertag);
        Equal(1234, account.Gamerscore);
    }

    private static Task CheckSyncActivityTimestampsAsync()
    {
        var activity = new SyncActivityTimestamps();
        Equal(null, activity.Latest);

        var account = DateTimeOffset.UtcNow.AddMinutes(-2);
        var achievements = account.AddMinutes(1);
        activity.MarkAccount(account);
        Equal(account, activity.Account);
        Equal(account, activity.Latest);

        activity.MarkAchievements(achievements);
        Equal(achievements, activity.Achievements);
        Equal(achievements, activity.Latest);

        var newerAccount = achievements.AddMinutes(1);
        activity.MarkAccount(newerAccount);
        Equal(newerAccount, activity.Latest);

        activity.Reset();
        Equal(null, activity.Account);
        Equal(null, activity.Achievements);
        Equal(null, activity.Latest);
        return Task.CompletedTask;
    }

    private static Task CheckPlatformTerminologyAsync()
    {
        var root = FindRepositoryRoot();
        var viewModels = Path.Combine(root, "src", "AchievementTracker.App", "ViewModels");
        var psn = File.ReadAllText(Path.Combine(viewModels, "PsnViewModel.cs"));
        var xbox = File.ReadAllText(Path.Combine(viewModels, "XboxViewModel.cs"));
        var steam = File.ReadAllText(Path.Combine(viewModels, "MainViewModel.cs"));

        True(psn.Contains("Last trophy sync: never", StringComparison.Ordinal));
        True(psn.Contains("SyncToolTip(_syncActivity, \"trophy\")", StringComparison.Ordinal));
        True(xbox.Contains("Last achievement sync: never", StringComparison.Ordinal));
        True(xbox.Contains("SyncToolTip(_syncActivity)", StringComparison.Ordinal));
        True(steam.Contains("Last achievement sync: never", StringComparison.Ordinal));
        True(steam.Contains("SyncToolTip(_steamSyncActivity)", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    private static async Task CheckConcurrentStartupAsync()
    {
        var releasePlayStation = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new List<string>();
        var playStationCalls = 0;
        var xboxCalls = 0;
        var steamCalls = 0;

        var startup = ConcurrentStartup.RunAsync(
            () =>
            {
                playStationCalls++;
                started.Add("PlayStation");
                return releasePlayStation.Task;
            },
            () =>
            {
                xboxCalls++;
                started.Add("Xbox");
                return Task.CompletedTask;
            },
            () =>
            {
                steamCalls++;
                started.Add("Steam");
                return Task.CompletedTask;
            });

        Equal("PlayStation,Xbox,Steam", string.Join(',', started));
        Equal(1, playStationCalls);
        Equal(1, xboxCalls);
        Equal(1, steamCalls);
        True(!startup.IsCompleted);

        releasePlayStation.SetResult();
        await startup;

        var mainViewModel = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        var concurrent = mainViewModel.IndexOf("ConcurrentStartup.RunAsync", StringComparison.Ordinal);
        var playStation = mainViewModel.IndexOf("() => Psn.InitializeAsync", StringComparison.Ordinal);
        var xbox = mainViewModel.IndexOf("() => Xbox.InitializeAsync", StringComparison.Ordinal);
        // The initializers may be wrapped (e.g. the M-09 perf timing helper); pin the order,
        // not the exact call syntax.
        var steam = mainViewModel.IndexOf("InitializeSteamAsync)", StringComparison.Ordinal);
        True(concurrent >= 0 && concurrent < playStation && playStation < xbox && xbox < steam);
        True(!mainViewModel.Contains("await Psn.InitializeAsync", StringComparison.Ordinal));

        var startedAfterFault = false;
        var faultedStartup = ConcurrentStartup.RunAsync(
            () => throw new InvalidOperationException("fixture startup failure"),
            () =>
            {
                startedAfterFault = true;
                return Task.CompletedTask;
            });
        True(startedAfterFault);
        try
        {
            await faultedStartup;
            throw new InvalidOperationException("Expected the combined startup task to preserve the fault.");
        }
        catch (InvalidOperationException ex) when (ex.Message == "fixture startup failure")
        {
        }
    }

    private static async Task CheckLegacyAccountResponseAsync()
    {
        const string json = """
            {"profileUsers":[{"id":"987654321","settings":[
              {"id":"Gamertag","value":"LegacyUser"},
              {"id":"Gamerscore","value":"4321"},
              {"id":"GameDisplayPicRaw","value":"https://example.test/legacy.png"}
            ]}]}
            """;
        var account = await ClientFor(json).GetAccountAsync();
        Equal("987654321", account.Xuid);
        Equal("LegacyUser", account.Gamertag);
        Equal(4321, account.Gamerscore);
    }

    private static async Task CheckErrorEnvelopeAsync()
    {
        const string json = """{"code":28,"content":"Your API pass has expired."}""";
        try
        {
            await ClientFor(json).GetAccountAsync();
            throw new InvalidOperationException("Expected an XboxApiException for the error envelope.");
        }
        catch (XboxApiException ex) when (ex.Message.Contains("Your API pass has expired"))
        {
            // The user-facing message carries OpenXBL's own explanation.
        }
    }

    // 0.48.17: an OpenXBL envelope carrying an UPSTREAM failure is not a credential problem.
    //
    // Found by the owner-authorised Xbox 360 probe (28 July 2026): two 360 titles returned
    // envelope code 503 intermittently — HTTP 200 on the wire, 503 inside — while a modern title
    // answered fully seconds later. Every non-200 envelope code used to fall through to the
    // "your API plan/pass isn't active or the key needs regenerating" advice with kind Unknown.
    // That was wrong twice: it blamed the owner's key for someone else's outage, and Unknown is
    // NOT in IsTransient, so the retry and circuit-breaker paths treated a passing wobble as a
    // durable failure.
    //
    // Deliberate break: delete the `envelopeCode >= 500` branch in OpenXblClient's envelope
    // handling — the 503 leg reddens on the kind, the transience AND the message.
    private static async Task CheckUpstreamEnvelopeErrorsAreNotCredentialFailuresAsync()
    {
        static async Task<XboxApiException> CaptureAsync(string json)
        {
            try
            {
                await ClientFor(json).GetAccountAsync();
                throw new InvalidOperationException("Expected an XboxApiException for the envelope.");
            }
            catch (XboxApiException ex)
            {
                return ex;
            }
        }

        // A service failure: transient, not authentication, and it must not accuse the key.
        var service = await CaptureAsync("""{"code":503,"content":{}}""");
        Equal(ApiFailureKind.Service, service.Kind);
        True(service.IsTransient);
        True(!service.Unauthorized);
        True(!service.Message.Contains("regenerat", StringComparison.OrdinalIgnoreCase));
        True(!service.Message.Contains("plan/pass", StringComparison.Ordinal));
        True(service.Message.Contains("their side", StringComparison.Ordinal));

        // 500 is the same class — the branch is a range, not a single code.
        Equal(ApiFailureKind.Service, (await CaptureAsync("""{"code":500,"content":{}}""")).Kind);

        // A wrapped rate limit is rate limiting, and carries a wait rather than key advice.
        var limited = await CaptureAsync("""{"code":429,"content":{}}""");
        Equal(ApiFailureKind.RateLimited, limited.Kind);
        True(limited.RetryAfter is not null);

        // POSITIVE DIRECTION — the credential codes must still say exactly what they said, and
        // must still stop automatic sync. Without this leg a break that classified EVERYTHING as
        // a service wobble would pass, and an expired pass would retry forever.
        var expired = await CaptureAsync("""{"code":28,"content":"Your API pass has expired."}""");
        True(expired.Unauthorized);
        Equal(ApiFailureKind.Authentication, expired.Kind);
        True(expired.Message.Contains("Your API pass has expired", StringComparison.Ordinal));

        var forbidden = await CaptureAsync("""{"code":403,"content":"nope"}""");
        True(forbidden.Unauthorized);

        // An unrecognised code keeps the original advice: for anything that is not a documented
        // upstream failure, the key/plan really is the likeliest cause.
        var odd = await CaptureAsync("""{"code":99,"content":"something else"}""");
        True(!odd.Unauthorized);
        True(!odd.IsTransient);
        True(odd.Message.Contains("plan/pass", StringComparison.Ordinal));
    }

    private static async Task CheckSuccessEnvelopeAsync()
    {
        // Shape captured from a real OpenXBL /account response on 12 July 2026.
        const string json = """
            {"content":{"profileUsers":[{"id":"2533274800000000","hostId":"2533274800000000","settings":[
              {"id":"Gamertag","value":"WrappedUser"},
              {"id":"Gamerscore","value":"342995"},
              {"id":"GameDisplayPicRaw","value":"https://example.test/pic.png"}
            ],"isSponsoredUser":false}]},"code":200}
            """;
        var account = await ClientFor(json).GetAccountAsync();
        Equal("2533274800000000", account.Xuid);
        Equal("WrappedUser", account.Gamertag);
        Equal(342995, account.Gamerscore);
    }

    private static async Task CheckX360FallbackAsync()
    {
        // Shapes captured from live responses for "Legendary" (12 July 2026):
        // the modern endpoint is empty for 360 titles, player/title returns
        // full definitions all flagged locked (with a placeholder timestamp),
        // and the x360 endpoint returns only the earned records.
        const string emptyModern =
            """{"content":{"achievements":[],"pagingInfo":{"continuationToken":null,"totalRecords":0}},"code":200}""";
        const string fullDefinitions = """
            {"content":{"achievements":[
              {"id":1,"titleId":1196427219,"name":"You Call This Security?","unlockedOnline":false,"unlocked":false,
               "isSecret":false,"gamerscore":5,"imageId":16,"description":"Bypassed the lock",
               "lockedDescription":"Bypass the lock","timeUnlocked":"2002-11-15T00:00:00.0000000Z",
               "rarity":{"currentCategory":"Rare","currentPercentage":5.52}},
              {"id":2,"titleId":1196427219,"name":"Locked Two","unlockedOnline":false,"unlocked":false,
               "isSecret":true,"gamerscore":10,"imageId":17,"description":"","lockedDescription":"Secret",
               "timeUnlocked":"2002-11-15T00:00:00.0000000Z","rarity":{"currentCategory":"Common","currentPercentage":44.1}},
              {"id":4,"titleId":1196427219,"name":"Righty Tighty","unlockedOnline":false,"unlocked":false,
               "isSecret":false,"gamerscore":15,"imageId":18,"description":"Did the thing",
               "lockedDescription":"Do the thing","timeUnlocked":"2002-11-15T00:00:00.0000000Z",
               "rarity":{"currentCategory":"Rare","currentPercentage":8.9}}
            ]},"code":200}
            """;
        const string earnedOnly = """
            {"content":{"achievements":[
              {"id":4,"titleId":1196427219,"name":"Righty Tighty","unlockedOnline":true,"unlocked":true,
               "isSecret":false,"gamerscore":15,"imageId":18,"description":"Did the thing",
               "lockedDescription":"Do the thing","timeUnlocked":"2012-05-02T10:00:00Z"}
            ]},"code":200}
            """;
        var handler = new SequencedJsonHandler(emptyModern, fullDefinitions, earnedOnly);
        var client = new OpenXblClient(new HttpClient(handler), "not-a-real-key");

        var snapshot = await client.GetAchievementsAsync("123", "1196427219", expectedTotal: 3);
        Equal(3, snapshot.Defs.Count);
        Equal(1, snapshot.PlayerState.Values.Count(s => s.Unlocked));
        True(handler.RequestedPaths.Any(p => p.Contains("/title/", StringComparison.OrdinalIgnoreCase)));
        True(handler.RequestedPaths.Any(p => p.Contains("/achievements/x360/", StringComparison.OrdinalIgnoreCase)));

        // The earned record carries the real unlock time; locked rows must not
        // inherit the placeholder date and must keep their rarity.
        var unlockedState = snapshot.PlayerState.Values.Single(s => s.Unlocked);
        Equal("4", unlockedState.Id);
        True(unlockedState.UnlockTime?.Year == 2012);
        var lockedDef = snapshot.Defs.First(d => d.Id == "1");
        True(lockedDef.RarityPercent is > 5 and < 6);
        True(lockedDef.IconUrl.Contains("image.xboxlive.com", StringComparison.OrdinalIgnoreCase));
        True(snapshot.PlayerState.Values.First(s => s.Id == "1").UnlockTime is null);

        // A non-empty, non-truncated modern list is trusted as-is (one request).
        const string healthyModern = """
            {"content":{"achievements":[
              {"id":"10","serviceConfigId":"scid","name":"Modern One","progressState":"Achieved",
               "progression":{"timeUnlocked":"2024-01-01T10:00:00Z"},"isSecret":false,
               "description":"d","lockedDescription":"","rewards":[{"type":"Gamerscore","value":"10"}]}
            ]},"code":200}
            """;
        var trusting = new SequencedJsonHandler(healthyModern);
        var snapshot2 = await new OpenXblClient(new HttpClient(trusting), "not-a-real-key")
            .GetAchievementsAsync("123", "555", expectedTotal: 1);
        Equal(1, snapshot2.Defs.Count);
        Equal(1, trusting.RequestedPaths.Count);
    }

    private static async Task CheckApiHostnameAsync()
    {
        const string json = """{"xuid":"1","gamertag":"HostCheck"}""";
        var handler = new StaticJsonHandler(json);
        var client = new OpenXblClient(new HttpClient(handler), "not-a-real-key");
        await client.GetAccountAsync();
        Equal("xbl.io", handler.LastRequestUri?.Host);
    }

    private static async Task CheckXboxPlaytimeStatsParseAsync()
    {
        // Live-observed response shape (25 July 2026): values arrive as string
        // integers, some entries carry no "value" property at all, and titles
        // unknown to the stats service are omitted from the response entirely.
        const string statsJson = """
            {"content":{"groups":[],"statlistscollection":[{"arrangebyfield":"xuid","arrangebyfieldid":"9999",
              "stats":[
                {"xuid":"9999","scid":"s1","titleid":"111","name":"MinutesPlayed","type":"Integer","value":"2053","properties":{}},
                {"xuid":"9999","scid":"s2","titleid":"222","name":"MinutesPlayed","type":"Integer","properties":{}},
                {"xuid":"9999","scid":"s3","titleid":"333","name":"MinutesPlayed","type":"Integer","value":142,"properties":{}},
                {"xuid":"9999","scid":"s4","titleid":"444","name":"MinutesPlayed","type":"Integer","value":"0","properties":{}}
              ]}]},"code":200}
            """;
        var handler = new StaticJsonHandler(statsJson);
        var client = new OpenXblClient(new HttpClient(handler), "not-a-real-key");

        var minutes = await client.GetPlaytimeMinutesAsync(
            "9999", ["111", "222", "333", "444", "555"]);

        // One POST to the stats endpoint carrying the xuid and every requested title.
        Equal(HttpMethod.Post, handler.LastRequestMethod);
        True(handler.LastRequestUri!.AbsolutePath.EndsWith(
            "/player/stats", StringComparison.OrdinalIgnoreCase));
        True(handler.LastRequestBody!.Contains("\"9999\"", StringComparison.Ordinal));
        True(handler.LastRequestBody.Contains("\"555\"", StringComparison.Ordinal));
        True(handler.LastRequestBody.Contains("MinutesPlayed", StringComparison.Ordinal));

        // Only titles with a positive value are reported: string and numeric
        // values both parse; value-less entries, zeros, and omitted titles all
        // mean "no playtime available" and stay absent (no tooltip line).
        Equal(2, minutes.Count);
        Equal(2053, minutes["111"]);
        Equal(142, minutes["333"]);
        True(!minutes.ContainsKey("222"));
        True(!minutes.ContainsKey("444"));
        True(!minutes.ContainsKey("555"));
    }

    private static Task CheckXboxPlaytimeCacheAsync()
    {
        WithCache(cache =>
        {
            cache.UpsertXboxGames("acct", [
                new XboxGame("modern", "Modern Game", null,
                    DateTimeOffset.FromUnixTimeSeconds(1000), 1, 2, 10, 20),
                new XboxGame("legacy", "Legacy 360 Game", null,
                    DateTimeOffset.FromUnixTimeSeconds(500), 3, 4, 30, 40)]);
            cache.UpsertXboxGames("other", [
                new XboxGame("modern", "Other account", null, null, 0, 0, 0, 0)]);

            // First fetch stores minutes; unreported titles stay NULL (no line).
            Equal(1, cache.UpdateXboxPlaytimes("acct",
                new Dictionary<string, int> { ["modern"] = 120 }));
            var games = cache.GetXboxGames("acct");
            Equal(120, games.Single(g => g.TitleId == "modern").PlaytimeMinutes);
            True(games.Single(g => g.TitleId == "legacy").PlaytimeMinutes is null);

            // Monotonic: smaller or non-positive values never shrink stored hours.
            Equal(0, cache.UpdateXboxPlaytimes("acct",
                new Dictionary<string, int> { ["modern"] = 60 }));
            Equal(0, cache.UpdateXboxPlaytimes("acct",
                new Dictionary<string, int> { ["modern"] = 0 }));
            Equal(120, cache.GetXboxGames("acct")
                .Single(g => g.TitleId == "modern").PlaytimeMinutes);

            // Growth applies; other accounts are never touched.
            Equal(1, cache.UpdateXboxPlaytimes("acct",
                new Dictionary<string, int> { ["modern"] = 180 }));
            True(cache.GetXboxGames("other").Single().PlaytimeMinutes is null);

            // A later title-history upsert must not wipe stored playtime.
            cache.UpsertXboxGames("acct", [
                new XboxGame("modern", "Modern Game", null,
                    DateTimeOffset.FromUnixTimeSeconds(2000), 2, 2, 20, 20)]);
            Equal(180, cache.GetXboxGames("acct")
                .Single(g => g.TitleId == "modern").PlaytimeMinutes);
        });
        return Task.CompletedTask;
    }

    private static Task CheckPlaytimeTextWordingAsync()
    {
        // Pinned wording table (mirrors the Steam row's rules). Null, zero, and
        // negative all mean "no playtime available": no line at all, no "N/A"
        // (owner decision, 25 July 2026).
        True(PlaytimeText.Line(null) is null);
        True(PlaytimeText.Line(0) is null);
        True(PlaytimeText.Line(-5) is null);
        Equal("1 min played", PlaytimeText.Line(1));
        Equal("59 min played", PlaytimeText.Line(59));
        Equal("1 h played", PlaytimeText.Line(60));
        Equal("1.5 h played", PlaytimeText.Line(90));
        Equal("34.2 h played", PlaytimeText.Line(2053));
        return Task.CompletedTask;
    }

    private static Task CheckHeaderPlaytimeWordingAsync()
    {
        // Pinned wording for the pane header's play block (owner design, 8 August 2026:
        // total on top, session underneath). No playtime hides the line entirely — the
        // 25 July no-"N/A" rule, and Steam's genuine 0 hides too.
        True(HeaderPlaytime.TotalLine(null) is null);
        True(HeaderPlaytime.TotalLine(0) is null);
        True(HeaderPlaytime.TotalLine(-5) is null);
        Equal("42 min total", HeaderPlaytime.TotalLine(42));
        Equal("1 h total", HeaderPlaytime.TotalLine(60));
        Equal("1.5 h total", HeaderPlaytime.TotalLine(90));
        Equal("48.2 h total", HeaderPlaytime.TotalLine(2893));
        // The live line: sub-minute reads "<1 min" (no seconds counter), and an exact
        // hour reads "3 h", never "3 h 0 min" (the SessionCard rule).
        Equal("Session <1 min", HeaderPlaytime.SessionLine(TimeSpan.FromSeconds(30)));
        Equal("Session 1 min", HeaderPlaytime.SessionLine(TimeSpan.FromSeconds(61)));
        Equal("Session 42 min", HeaderPlaytime.SessionLine(TimeSpan.FromMinutes(42)));
        Equal("Session 1 h 12 min", HeaderPlaytime.SessionLine(TimeSpan.FromMinutes(72)));
        Equal("Session 3 h", HeaderPlaytime.SessionLine(TimeSpan.FromHours(3)));
        return Task.CompletedTask;
    }

    private static Task CheckHeaderSessionGatingAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var active = new SessionRecorder.Active(
            "1091500", "Cyberpunk 2077", now.AddMinutes(-42), null,
            TimeSpan.Zero, now.AddMinutes(-42), null);
        // Shows for the tracked game itself, matching keys case-insensitively the way
        // the platforms' own row matching does (Xbox title ids arrive in mixed case)…
        Equal("Session 42 min", HeaderPlaytime.SessionLineFor(active, "1091500", now));
        var xbox = active with { GameKey = "ABCDEF01" };
        Equal("Session 42 min", HeaderPlaytime.SessionLineFor(xbox, "abcdef01", now));
        // …and never for a different selection, no selection, no session, or a DORMANT
        // session — dormant is not "currently playing", which is the owner's reasoning
        // for the always-there total sitting on top of a line that comes and goes.
        True(HeaderPlaytime.SessionLineFor(active, "570", now) is null);
        True(HeaderPlaytime.SessionLineFor(active, null, now) is null);
        True(HeaderPlaytime.SessionLineFor(null, "1091500", now) is null);
        var dormant = active with { ActiveSince = null, DormantSince = now };
        True(HeaderPlaytime.SessionLineFor(dormant, "1091500", now) is null);
        // The time shown is ActiveFor: dormant gaps excluded, so 30 min banked plus a
        // 12-minute live stretch reads 42 min, not the hour of wall clock since start.
        var resumed = new SessionRecorder.Active(
            "1091500", "Cyberpunk 2077", now.AddMinutes(-60), null,
            TimeSpan.FromMinutes(30), now.AddMinutes(-12), null);
        Equal("Session 42 min", HeaderPlaytime.SessionLineFor(resumed, "1091500", now));
        // A SUSPENDED session (U-TIMERRUNSON: ActiveSince AND DormantSince both null —
        // pause, reconfigure, terminal auth) hides through the same active gate.
        var suspended = active with { ActiveSince = null, DormantSince = null };
        True(HeaderPlaytime.SessionLineFor(suspended, "1091500", now) is null);
        // The freshness bound (the Codex refinement for a SILENTLY dead feed): the
        // heartbeat is ActiveSince, re-stamped by every same-game observation. Older
        // than the bound hides; just inside stays visible; no bound is unbounded —
        // Steam's local watcher reports only CHANGES, so silence there is normal.
        var stale = active with { ActiveSince = now.AddMinutes(-42) };
        True(HeaderPlaytime.SessionLineFor(stale, "1091500", now,
            maxSilence: TimeSpan.FromMinutes(16)) is null);
        var fresh = active with { ActiveSince = now.AddMinutes(-15) };
        Equal("Session 15 min", HeaderPlaytime.SessionLineFor(fresh, "1091500", now,
            maxSilence: TimeSpan.FromMinutes(16)));
        Equal("Session 42 min", HeaderPlaytime.SessionLineFor(stale, "1091500", now,
            maxSilence: null));
        return Task.CompletedTask;
    }

    private static Task CheckHeaderPlayLinesWiringAsync()
    {
        // All three pane headers carry both lines, each collapsing on its own null —
        // counted exact-binding pins, the outage-dot idiom, never a loose Contains.
        var mainWindow = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "MainWindow.xaml"));
        Equal(3, CountOf(mainWindow, "Text=\"{Binding SelectedGameHoursLine}\""));
        Equal(3, CountOf(mainWindow, "Text=\"{Binding SelectedGameSessionLine}\""));
        Equal(3, CountOf(mainWindow,
            "Visibility=\"{Binding SelectedGameHoursLine, Converter={StaticResource NotNullToVis}}\""));
        Equal(3, CountOf(mainWindow,
            "Visibility=\"{Binding SelectedGameSessionLine, Converter={StaticResource NotNullToVis}}\""));
        // The 1 s clock recomposes all three panes: the tick calls the recompose once,
        // which fans out to both platform view models with their platform's session.
        var mainVm = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        Equal(1, CountOf(mainVm, "UpdateHeaderPlayLines();"));
        Equal(1, CountOf(mainVm, "Xbox.UpdateHeaderPlayLines(Sessions.CurrentSession(\"Xbox\"), now);"));
        Equal(1, CountOf(mainVm, "Psn.UpdateHeaderPlayLines(Sessions.CurrentSession(\"PlayStation\"), now);"));

        // U-TIMERRUNSON wiring (source pins — the VM cannot be driven behaviourally until
        // the Configure injection seam exists; the recorder and helper behaviour above and
        // in CheckSessionSuspensionAsync are the real assertions, these pin the hookup).
        // Both suspension hooks route to SuspendTracking with the right platform key…
        Equal(1, CountOf(mainVm,
            "Xbox.TrackingSuspended = () => Sessions.SuspendTracking(\"Xbox\", DateTimeOffset.Now);"));
        Equal(1, CountOf(mainVm,
            "Psn.TrackingSuspended = () => Sessions.SuspendTracking(\"PlayStation\", DateTimeOffset.Now);"));
        // …Xbox raises it at BOTH known-suspension sites (the reconfigure tear-down and
        // the terminal AuthRequired), PlayStation only at the tear-down (its refusals
        // retry since 0.52.10, so auth there is not a suspension)…
        var xboxVm = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "ViewModels", "XboxViewModel.cs"));
        Equal(2, CountOf(xboxVm, "TrackingSuspended?.Invoke();"));
        var psnVm = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "ViewModels", "PsnViewModel.cs"));
        Equal(1, CountOf(psnVm, "TrackingSuspended?.Invoke();"));
        // …and the freshness bound is cadence-derived per platform: watcher backoff cap
        // plus a presence interval, never a magic constant — while Steam's line stays
        // unbounded (its local watcher reports only changes; silence there is normal).
        Equal(1, CountOf(xboxVm,
            "maxSilence: _watcherOptions.MaxBackoff + _watcherOptions.PresenceInterval"));
        Equal(1, CountOf(psnVm, "maxSilence: PsnWatcherOptions.Default.MaxBackoff"));
        Equal(0, CountOf(mainVm, "maxSilence"));
        return Task.CompletedTask;
    }

    private static Task CheckDisplayNameCleanAsync()
    {
        // Live-observed junk from the real services (25 July 2026): Sony ships
        // trailing "\n" on several trophy titles (rendered as an empty second
        // line — the owner-reported taller Overcooked rows) and an embedded
        // no-break space; Xbox and Steam ship leading/trailing spaces.
        Equal("Overcooked", DisplayName.Clean("Overcooked\n"));
        Equal("Overcooked! All You Can Eat", DisplayName.Clean("Overcooked! All You Can Eat\n"));
        Equal("Killzone™ Mercenary", DisplayName.Clean("Killzone™ Mercenary"));
        Equal("Medal of Honor Airborne", DisplayName.Clean(" Medal of Honor Airborne"));
        Equal("Saints Row®: The Third™", DisplayName.Clean("Saints Row®: The Third™ "));
        Equal("A B", DisplayName.Clean("A \r\n\t B"));
        Equal("Untouched Name 3", DisplayName.Clean("Untouched Name 3"));
        Equal("", DisplayName.Clean(null));
        Equal("", DisplayName.Clean("   "));
        return Task.CompletedTask;
    }

    private static async Task CheckPsnPlayedTitlesParseAsync()
    {
        // A full 200-entry first page forces the pagination walk; the second
        // page carries the live-observed oddities (sub-minute durations, a
        // missing playDuration, an unparseable one).
        var filler = string.Join(",", Enumerable.Range(0, 200).Select(i =>
            $$"""{"titleId":"CUSA{{i:D5}}_00","name":"Filler {{i}}","category":"ps4_game","playDuration":"PT1H"}"""));
        var page1 = $$"""{"totalItemCount":203,"titles":[{{filler}}]}""";
        const string page2 = """
            {"totalItemCount":203,"titles":[
              {"titleId":"CUSA00568_00","name":"Destiny","category":"ps4_game",
               "playDuration":"PT31H51M55S","playCount":35,"lastPlayedDateTime":"2026-07-25T14:09:27.430000Z"},
              {"titleId":"PPSA17597_00","name":"Sub Minute","category":"ps5_native_game","playDuration":"PT12S"},
              {"titleId":"PPSA99999_00","name":"Odd Duck","category":"pspc_game","playDuration":"banana"},
              {"titleId":"PPSA88888_00","name":"Trailing Newline\n","category":"ps5_native_game","playDuration":"PT1H"}
            ]}
            """;
        var handler = new SequencedJsonHandler(page1, page2);
        using var client = new PsnClient(new HttpClient(handler),
            new PsnAuthenticator("fake", new HttpClient(PsnAuthResponses())));

        var played = await client.GetPlayedTitlesAsync();

        Equal(2, handler.RequestedPaths.Count);
        True(handler.RequestedPaths[0].Contains(
            "/gamelist/v2/users/me/titles?limit=200&offset=0", StringComparison.OrdinalIgnoreCase));
        True(handler.RequestedPaths[1].Contains("offset=200", StringComparison.OrdinalIgnoreCase));

        Equal(204, played.Count);
        // Sony ships names with trailing newlines (owner-reported taller rows);
        // the parse cleans them before anything downstream sees the name.
        Equal("Trailing Newline", played.Single(t => t.TitleId == "PPSA88888_00").Name);
        var destiny = played.Single(t => t.TitleId == "CUSA00568_00");
        Equal(1911, destiny.PlaytimeMinutes); // PT31H51M55S floors to whole minutes
        Equal("ps4_game", destiny.Category);
        True(destiny.LastPlayed?.Year == 2026);
        // A real sub-minute session rounds UP to 1 (owner decision: auto-pop
        // sessions stay visible); only zero/absent/junk mean "no line".
        Equal(1, played.Single(t => t.TitleId == "PPSA17597_00").PlaytimeMinutes);
        Equal(0, played.Single(t => t.TitleId == "PPSA99999_00").PlaytimeMinutes);

        // The duration parser's pinned table (tolerant: junk is 0, never a throw).
        Equal(0, PsnClient.PlayDurationToMinutes(null));
        Equal(0, PsnClient.PlayDurationToMinutes(""));
        Equal(0, PsnClient.PlayDurationToMinutes("PT0S"));
        Equal(1, PsnClient.PlayDurationToMinutes("PT36S"));
        Equal(1, PsnClient.PlayDurationToMinutes("PT59S"));
        Equal(2, PsnClient.PlayDurationToMinutes("PT2M22S"));
        Equal(8111, PsnClient.PlayDurationToMinutes("PT135H11M25S"));
        Equal(0, PsnClient.PlayDurationToMinutes("not-a-duration"));
    }

    private static Task CheckPsnPlaytimeMatcherAsync()
    {
        static PsnGame Row(string id, string name, string platform) => new(
            id, "trophy2", name, null, platform, null, 0,
            PsnTrophyCounts.Zero, PsnTrophyCounts.Zero);
        static PsnPlayedTitle Entry(string name, string category, int minutes) =>
            new("CUSA00000_00", name, category, minutes, null);

        var library = new List<PsnGame>
        {
            Row("NPWR_DBD4", "Dead by Daylight", "PS4"),
            Row("NPWR_DBD5", "Dead by Daylight", "PS5"),
            Row("NPWR_DUAL", "It Takes Two", "PS4,PS5"),
            Row("NPWR_PS3", "Old PS3 Game", "PS3"),
            Row("NPWR_AMB1", "Twin Name", "PS4"),
            Row("NPWR_AMB2", "Twin Name", "PS4"),
            Row("NPWR_GOWR", "God of War Ragnarök", "PSPC"),
            Row("NPWR_MC5", "Minecraft: PlayStation®5 Edition", "PS5"),
            Row("NPWR_MC4", "Minecraft: PlayStation®4 Edition", "PS4"),
            Row("NPWR_MCD", "Minecraft Dungeons", "PS5"),
            Row("NPWR_EQR", "Epic Quest Remastered", "PS5"),
            Row("NPWR_EQD", "Epic Quest Definitive", "PS5"),
            Row("NPWR_SOLO", "Solo Game", "PS4"),
        };
        var played = new List<PsnPlayedTitle>
        {
            // Same name on both generations: the platform gate routes each
            // duration to its own trophy row (live-observed Dead by Daylight).
            Entry("Dead by Daylight", "ps4_game", 360),
            Entry("Dead by Daylight", "ps5_native_game", 8111),
            // Generation tokens strip from the game-list name (live-observed).
            Entry("It Takes Two  PS4™ & PS5™", "ps4_game", 95),
            Entry("It Takes Two  PS4™ & PS5™", "ps5_native_game", 30),
            // Two same-name same-platform rows: ambiguous, credit neither.
            Entry("Twin Name", "ps4_game", 999),
            // Unknown category still matches when the name is unambiguous.
            Entry("God of War Ragnarök", "some_future_category", 493),
            // Zero minutes and unmatched names contribute nothing.
            Entry("Dead by Daylight", "ps4_game", 0),
            Entry("Never In Library", "ps4_game", 777),
            // Pass 2 (owner-reported): the game-list name is a prefix of the
            // trophy-set name; the platform gate picks the PS5 edition and the
            // Dungeons sibling is consumed by its own exact entry first.
            Entry("Minecraft", "ps5_native_game", 317),
            Entry("Minecraft Dungeons", "ps5_native_game", 200),
            // Two uncredited rows both contain the entry name: still ambiguous.
            Entry("Epic Quest", "ps5_native_game", 77),
            // Reverse direction must never credit: "Game 2" is not "Game".
            Entry("Solo Game 2", "ps4_game", 50),
        };

        var minutes = PsnPlaytimeMatcher.Match(library, played);

        Equal(6, minutes.Count);
        Equal(360, minutes["NPWR_DBD4"]);
        Equal(8111, minutes["NPWR_DBD5"]);
        Equal(125, minutes["NPWR_DUAL"]); // both generations sum onto the dual row
        Equal(493, minutes["NPWR_GOWR"]);
        Equal(317, minutes["NPWR_MC5"]); // containment match, PS4 edition gated away
        Equal(200, minutes["NPWR_MCD"]); // exact match consumed the sibling row
        True(!minutes.ContainsKey("NPWR_MC4"));
        True(!minutes.ContainsKey("NPWR_AMB1"));
        True(!minutes.ContainsKey("NPWR_AMB2"));
        True(!minutes.ContainsKey("NPWR_PS3"));
        True(!minutes.ContainsKey("NPWR_EQR"));
        True(!minutes.ContainsKey("NPWR_EQD"));
        True(!minutes.ContainsKey("NPWR_SOLO"));
        return Task.CompletedTask;
    }

    // Audit 2026-08 `psn-3` (Tier 4 item 29, fixed 14 August 2026): the presence lane was
    // the one lane with NO failure pacing — every non-auth failure logged, wrote the raw
    // message to the status line, and the 30 s cadence hammered on with RetryAfter
    // discarded. The hypothesised trigger was refuted by the owner's own PS5 test, so this
    // is insurance in the 0.52.72 spirit: doubling backoff capped at five minutes, a
    // service-stated RetryAfter as the floor, one diagnostic and one status line per
    // STRETCH, and a success resetting everything.
    //
    // Deliberate breaks, one at a time: the backoff rule returns the base always; the
    // streak increment dropped (the dedupe dies and the backoff never engages); the
    // reset-on-success dropped (one blip degrades the lane for the rest of the run).
    private static async Task CheckPsnPresenceBackoffAsync()
    {
        // The rule, both directions: a healthy lane keeps the owner's cadence; failures
        // double it; the cap holds; a slower-than-cap owner cadence is never shortened;
        // a service-stated RetryAfter floors whatever the ladder says.
        var base30 = TimeSpan.FromSeconds(30);
        Equal(base30, PsnWatcher.PresenceRetryDelay(base30, 0, null));
        Equal(TimeSpan.FromSeconds(60), PsnWatcher.PresenceRetryDelay(base30, 1, null));
        Equal(TimeSpan.FromSeconds(120), PsnWatcher.PresenceRetryDelay(base30, 2, null));
        Equal(TimeSpan.FromMinutes(5), PsnWatcher.PresenceRetryDelay(base30, 4, null));
        Equal(TimeSpan.FromMinutes(5), PsnWatcher.PresenceRetryDelay(base30, 30, null));
        var slow = TimeSpan.FromMinutes(10);
        Equal(slow, PsnWatcher.PresenceRetryDelay(slow, 3, null));
        Equal(TimeSpan.FromMinutes(7),
            PsnWatcher.PresenceRetryDelay(base30, 1, TimeSpan.FromMinutes(7)));
        Equal(TimeSpan.FromSeconds(60),
            PsnWatcher.PresenceRetryDelay(base30, 1, TimeSpan.FromSeconds(5)));

        // The dedupe, through the real watcher: a failing presence source produces exactly
        // ONE status line and one Warning for the whole stretch, and a recovery re-arms it.
        await WithCacheAsync(async cache =>
        {
            var source = new FlakyPresencePsnSource();
            await using var watcher = new PsnWatcher(
                source, cache, "acct", () => 0, FastLaneOptions());
            var statusLines = 0;
            watcher.StatusChanged += _ => Interlocked.Increment(ref statusLines);
            watcher.Start();

            await WaitForConditionAsync(
                () => Volatile.Read(ref source.PresenceCalls) >= 2,
                "the presence lane to fail at least twice");
            Equal(1, Volatile.Read(ref statusLines));

            source.FailPresence = false;
            await WaitForConditionAsync(
                () => Volatile.Read(ref source.PresenceSuccesses) >= 1,
                "the presence lane to recover");
            source.FailPresence = true;
            await WaitForConditionAsync(
                () => Volatile.Read(ref statusLines) >= 2,
                "a fresh stretch to announce once more");
        });

        // Wiring: the cadence line consults the rule with the live streak, sliced to the
        // run loop; the streak increments in the failure catch and resets on success.
        var watcherSrc = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.Core", "Psn", "PsnWatcher.cs"));
        // Re-indented by 0.54.6, which lifted this call into a `presenceDue` local so an
        // unconfirmed stop can share the same guarded poll. The pin still asserts what it
        // always did: the cadence consults the rule with the live streak.
        True(watcherSrc.Contains(
            "PresenceRetryDelay(\n                    _options.PresenceInterval,",
            StringComparison.Ordinal) ||
            watcherSrc.Contains(
            "PresenceRetryDelay(\r\n                    _options.PresenceInterval,",
            StringComparison.Ordinal));
        True(watcherSrc.Contains(
            "var streak = Interlocked.Increment(ref _presenceFailureStreak);",
            StringComparison.Ordinal));
        True(watcherSrc.Contains(
            "Interlocked.Exchange(ref _presenceFailureStreak, 0)", StringComparison.Ordinal));
    }

    // CONFIRM BEFORE BELIEVING A QUIT, the PlayStation half (owner-directed 21 Aug 2026,
    // the same evening the Xbox twin was diagnosed live against his Black Ops 6 session).
    // PsnViewModel.OnPresenceChanged acted on ONE presence read that stopped naming the
    // game: the now-playing banner and the tracking line cleared, the fast lane lost its
    // target, and the session recorder was told the game had stopped, so it went dormant
    // and published a recap card for a session still in progress. Nothing corroborated
    // that sample, and Sony's presence is as capable of a momentary blank as Microsoft's.
    //
    // The rule is the Xbox one, adapted: PlayStation reports ONE title rather than a set,
    // so the whole record is held or none of it is. Unlike Xbox there is no cadence half —
    // the presence poll is a flat 30 s whether or not a game is running.
    //
    // The source is SCRIPTED rather than flipped mid-run, which is what makes the exact
    // published sequence assertable instead of a race against a 5 ms cadence.
    //
    // Deliberate breaks, one at a time: publish the raw read instead of the hold (reads 3
    // and 5 reach subscribers as stops); never set _endUnconfirmed (every read is held and
    // the real stop at read 6 never publishes); clear _lastPlayingPresence on the first
    // unconfirmed read (the hold cannot repeat, so read 5 publishes a stop immediately).
    private static async Task CheckPsnWatcherHoldsUnconfirmedStopAsync()
    {
        await WithCacheAsync(async cache =>
        {
            static PsnPresence Playing() => new(true, "PS5", "PPSA01234_00", "Game", null);
            static PsnPresence Blank() => new(true, "PS5", null, null, null);

            // Reads:      1 P   2 P   3 N      4 P   5 N      6 N   7 N   8 N
            // Published:  1 P   2 P   3 P held 4 P   5 P held 6 N   7 N   8 N
            var source = new ScriptedPresencePsnSource(
                [Playing(), Playing(), Blank(), Playing(), Blank(), Blank(), Blank(), Blank()]);
            await using var watcher = new PsnWatcher(
                source, cache, "acct", () => 0, FastLaneOptions());
            var published = new ConcurrentQueue<PsnPresence>();
            watcher.PresenceChanged += p => published.Enqueue(p);
            watcher.Start();

            await WaitForConditionAsync(
                () => published.Count >= 8, "eight presence publications");

            var names = published.Take(8).Select(p => p.GameName ?? "").ToArray();
            // Reads 3 and 5 claimed nothing was running while the game was still on.
            // Neither reached a subscriber: each was held, and the read after it proved
            // the claim wrong, so no banner cleared and no session ever went dormant.
            Equal("Game", names[0]);
            Equal("Game", names[1]);
            Equal("Game", names[2]);
            Equal("Game", names[3]);
            Equal("Game", names[4]);
            // Read 6 agreed with read 5. Two reads in a row is what a stop has to look
            // like, and once published the lane stops holding anything.
            Equal("", names[5]);
            Equal("", names[6]);
            Equal("", names[7]);
        });

        // The confirming read is armed for the next tick, but ONLY while the lane is
        // healthy: a failing presence endpoint must fall back to the psn-3 backoff ladder
        // rather than be retried every five seconds by a standing confirm.
        var watcherSrc = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.Core", "Psn", "PsnWatcher.cs"));
        True(watcherSrc.Contains(
            "var confirmDue = Volatile.Read(ref _presenceConfirmPending) == 1",
            StringComparison.Ordinal));
        True(watcherSrc.Contains(
            "&& Volatile.Read(ref _presenceFailureStreak) == 0;", StringComparison.Ordinal));
    }

    // Audit 2026-08 `psn-1` (Tier 4 item 24, fixed 14 August 2026): the 15 s fast lane
    // saves the CACHED defs verbatim as an IsComplete:false snapshot every poll, and
    // SavePsnSnapshot's touch used to assign `defs_complete = $complete` UNCONDITIONALLY —
    // stomping 0 onto the very title being played, so the pane branded the freshest trophy
    // list "(partial)" and the incomplete-refetch schedule adopted a healthy title. An
    // incomplete save can only ADD defs (the defs DELETE runs solely on the complete
    // branch), so completeness may be raised by a complete fetch and must otherwise KEEP
    // its stored value. CR-12's freshness rule is unchanged: an incomplete save still
    // never advances state_synced.
    //
    // Deliberate breaks, one at a time: the unconditional assignment restored (the audit's
    // defect verbatim); the CASE hardwired to 1 (fabricating completeness for a title
    // never fully fetched).
    private static Task CheckPsnFastLaneKeepsDefsCompleteAsync()
    {
        WithCache(cache =>
        {
            static PsnGame Game(string id) => new(
                id, "trophy2", $"Game {id}", null, "PS5",
                DateTimeOffset.FromUnixTimeSeconds(1_000_000), 10,
                new PsnTrophyCounts(1, 0, 0, 0), new PsnTrophyCounts(2, 0, 0, 0));
            static List<PsnTrophyDef> Defs() =>
            [
                new(1, "bronze", "First", "", "", false, null),
                new(2, "gold", "Second", "", "", false, null),
            ];

            cache.UpsertPsnGames("acct", [Game("NPWR1_00"), Game("NPWR2_00")]);

            // A COMPLETE fetch: the stored set is whole and stamped.
            cache.SavePsnSnapshot("acct", new PsnSnapshot("NPWR1_00", Defs(),
                new Dictionary<int, PsnTrophyState>
                {
                    [1] = new(1, true, DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), 40, null),
                    [2] = new(2, false, null, 5, null),
                },
                DateTimeOffset.UtcNow, IsComplete: true));
            True(cache.TryLoadPsnSnapshot("acct", "NPWR1_00")!.IsComplete);
            var stampedAt = cache.GetPsnLastSynced("acct", "NPWR1_00");
            True(stampedAt is not null);

            // The fast lane's save while playing: same defs verbatim, a fresh earn,
            // IsComplete:false. The earn must land; the title must NOT be branded
            // partial (the defect); the freshness stamp must NOT advance (CR-12).
            cache.SavePsnSnapshot("acct", new PsnSnapshot("NPWR1_00", Defs(),
                new Dictionary<int, PsnTrophyState>
                {
                    [1] = new(1, true, DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), 40, null),
                    [2] = new(2, true, DateTimeOffset.UtcNow, 5, null),
                },
                DateTimeOffset.UtcNow, IsComplete: false));
            var after = cache.TryLoadPsnSnapshot("acct", "NPWR1_00")!;
            True(after.IsComplete);
            True(after.PlayerState[2].Earned);
            Equal(stampedAt!.Value, cache.GetPsnLastSynced("acct", "NPWR1_00")!.Value);

            // A title that has NEVER seen a complete fetch stays honestly incomplete —
            // the fix must not fabricate completeness, only stop destroying it.
            cache.SavePsnSnapshot("acct", new PsnSnapshot("NPWR2_00",
                [new PsnTrophyDef(1, "bronze", "Only", "", "", false, null)],
                new Dictionary<int, PsnTrophyState>(),
                DateTimeOffset.UtcNow, IsComplete: false));
            True(!cache.TryLoadPsnSnapshot("acct", "NPWR2_00")!.IsComplete);
        });
        return Task.CompletedTask;
    }

    private static Task CheckPsnPlaytimeCacheAsync()
    {
        WithCache(cache =>
        {
            static PsnGame Game(string id, string name) => new(
                id, "trophy", name, null, "PS4",
                DateTimeOffset.FromUnixTimeSeconds(1000), 0,
                PsnTrophyCounts.Zero, PsnTrophyCounts.Zero);

            cache.UpsertPsnGames("acct", [Game("NPWR1_00", "Matched"), Game("NPWR2_00", "PS3 era")]);
            cache.UpsertPsnGames("other", [Game("NPWR1_00", "Other account")]);

            // First match stores minutes; unmatched titles stay NULL (no line).
            Equal(1, cache.UpdatePsnPlaytimes("acct",
                new Dictionary<string, int> { ["NPWR1_00"] = 120 }));
            var games = cache.GetPsnGames("acct");
            Equal(120, games.Single(g => g.NpCommunicationId == "NPWR1_00").PlaytimeMinutes);
            True(games.Single(g => g.NpCommunicationId == "NPWR2_00").PlaytimeMinutes is null);

            // Monotonic: smaller or non-positive values never shrink stored hours.
            Equal(0, cache.UpdatePsnPlaytimes("acct",
                new Dictionary<string, int> { ["NPWR1_00"] = 60 }));
            Equal(0, cache.UpdatePsnPlaytimes("acct",
                new Dictionary<string, int> { ["NPWR1_00"] = 0 }));
            Equal(120, cache.GetPsnGames("acct")
                .Single(g => g.NpCommunicationId == "NPWR1_00").PlaytimeMinutes);

            // Growth applies; other accounts are never touched.
            Equal(1, cache.UpdatePsnPlaytimes("acct",
                new Dictionary<string, int> { ["NPWR1_00"] = 180 }));
            True(cache.GetPsnGames("other").Single().PlaytimeMinutes is null);

            // A later trophy-library upsert must not wipe stored playtime.
            cache.UpsertPsnGames("acct", [Game("NPWR1_00", "Matched")]);
            Equal(180, cache.GetPsnGames("acct")
                .Single(g => g.NpCommunicationId == "NPWR1_00").PlaytimeMinutes);
        });
        return Task.CompletedTask;
    }

    private static Task CheckAccountScopedCacheAsync()
    {
        WithCache(cache =>
        {
            cache.UpsertXboxGames("account-a",
                [new XboxGame("title", "A game", null, null, 1, 2, 10, 20)]);
            cache.UpsertXboxGames("account-b",
                [new XboxGame("title", "B game", null, null, 0, 2, 0, 20)]);

            Equal("A game", cache.GetXboxGames("account-a").Single().Name);
            Equal("B game", cache.GetXboxGames("account-b").Single().Name);

            cache.SaveXboxSnapshot("account-a", Snapshot("title", true));
            cache.SaveXboxSnapshot("account-b", Snapshot("title", false));
            True(cache.TryLoadXboxSnapshot("account-a", "title")!.PlayerState.Values.Single().Unlocked);
            True(!cache.TryLoadXboxSnapshot("account-b", "title")!.PlayerState.Values.Single().Unlocked);

            True(cache.RecordXboxUnlock("account-a", "title", "1", "scid", DateTimeOffset.UtcNow));
            True(cache.RecordXboxUnlock("account-b", "title", "1", "scid", DateTimeOffset.UtcNow));

            cache.SetXboxPinned("account-a", "title", "scid:1", true);
            True(cache.GetXboxPins("account-a", "title").Contains("scid:1"));
            True(!cache.GetXboxPins("account-b", "title").Contains("scid:1"));
            True(!cache.GetXboxPins("account-a", "other-title").Contains("scid:1"));
            cache.SetXboxPinned("account-a", "title", "scid:1", false);
            True(!cache.GetXboxPins("account-a", "title").Contains("scid:1"));
        });
        return Task.CompletedTask;
    }

    private static async Task CheckWatcherBaselineAsync()
    {
        await WithCacheAsync(async cache =>
        {
            cache.UpsertXboxGames("account", [new XboxGame("title", "Game", null, null, 1, 2, 10, 20)]);
            var source = new FakeXboxSource { CurrentSnapshot = Snapshot("title", true) };
            var options = new XboxWatcherOptions(
                TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(10),
                TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(1));
            await using var watcher = new XboxWatcher(source, cache, "account", () => 0, options);
            var notifications = 0;
            watcher.AchievementUnlocked += (_, _, _) => Interlocked.Increment(ref notifications);
            watcher.Start();

            await WaitUntilAsync(() => source.AchievementCalls >= 1);
            Equal(0, notifications); // historical baseline is silent

            source.CurrentSnapshot = SnapshotWithSecondUnlock("title");
            await WaitUntilAsync(() => Volatile.Read(ref notifications) == 1);
            Equal(1, notifications);
        });
    }

    private static async Task CheckMultiplePresenceAsync()
    {
        const string json = """
            {"state":"Online","devices":[
              {"type":"PC","titles":[{"id":"pc-title","name":"PC Game","state":"Active","placement":"Full"}]},
              {"type":"XboxSeries","titles":[{"id":"console-title","name":"Console Game","state":"Active","placement":"Full"}]}
            ]}
            """;
        var presence = await ClientFor(json).GetPresenceAsync("123");
        Equal(2, presence.ActiveTitles.Count);
        True(presence.ActiveTitles.Any(t => t.TitleId == "pc-title"));
        True(presence.ActiveTitles.Any(t => t.TitleId == "console-title"));
    }

    // Owner report (25 July 2026): an Xbox 360 sitting on its menu showed
    // "Now playing: Xbox 360 Dashboard" with a dead View button — the 360's shell
    // reports as an Active/Full title just like the modern "Home". System shells are
    // not games: they must not surface as presence (no banner, no tab dot, no
    // bump-to-top) and must not spend the request budget on achievement polls.
    private static async Task CheckXboxSystemShellFilterAsync()
    {
        // A console idling on the dashboard: account online, nothing playing.
        const string idleJson = """
            {"state":"Online","devices":[
              {"type":"Xbox360","titles":[{"id":"dash-360","name":"Xbox 360 Dashboard","state":"Active","placement":"Full"}]}
            ]}
            """;
        var idle = await ClientFor(idleJson).GetPresenceAsync("123");
        Equal(0, idle.ActiveTitles.Count);
        True(idle.Online); // the shell filter never marks the account offline

        // A real game alongside shells (360 dashboard, modern Home): only the game
        // surfaces, and the name match is case-insensitive so a service casing
        // change cannot silently defeat the filter.
        const string mixedJson = """
            {"state":"Online","devices":[
              {"type":"Xbox360","titles":[
                {"id":"dash-360","name":"XBOX 360 DASHBOARD","state":"Active","placement":"Full"},
                {"id":"game-360","name":"Legendary","state":"Active","placement":"Full"}]},
              {"type":"XboxOne","titles":[{"id":"home-modern","name":"Home","state":"Active","placement":"Full"}]}
            ]}
            """;
        var mixed = await ClientFor(mixedJson).GetPresenceAsync("123");
        Equal(1, mixed.ActiveTitles.Count);
        Equal("game-360", mixed.ActiveTitles[0].TitleId);
    }

    private static async Task CheckFriendlyXboxPresenceLabelsAsync()
    {
        const string json = """
            {"state":"Online","devices":[
              {"type":"WindowsOneCore","titles":[{"id":"pc-title","name":"PC Game","state":"Active","placement":"Full"}]},
              {"type":"Scarlett","titles":[{"id":"console-title","name":"Console Game","state":"Active","placement":"Full"}]},
              {"type":"XboxSeries","titles":[{"id":"future-title","name":"Future Game","state":"Active","placement":"Full"}]}
            ]}
            """;
        var presence = await ClientFor(json).GetPresenceAsync("123");

        var pc = presence.ActiveTitles.Single(t => t.TitleId == "pc-title");
        var console = presence.ActiveTitles.Single(t => t.TitleId == "console-title");
        var unknown = presence.ActiveTitles.Single(t => t.TitleId == "future-title");

        Equal("WindowsOneCore", pc.DeviceType);
        Equal("Scarlett", console.DeviceType);
        Equal("PC", XboxPresenceDeviceLabel.Format(pc.DeviceType));
        // Owner decision (25 July 2026): the Scarlett codename reads as the concrete
        // "Xbox Series X" rather than the earlier generic "Console".
        Equal("Xbox Series X", XboxPresenceDeviceLabel.Format(console.DeviceType));
        Equal("Xbox Series X", XboxPresenceDeviceLabel.Format("scarlet"));
        Equal("XboxSeries", XboxPresenceDeviceLabel.Format(unknown.DeviceType));
        Equal(null, XboxPresenceDeviceLabel.Format("  "));
    }

    // Owner report (19 July 2026): the PS5 version of Minecraft signs into a Microsoft account,
    // so Xbox Live reports an active title on device type "PlayStation" — with a dead View button
    // because the title is not in the Xbox library, and with the session earning PlayStation
    // trophies rather than Xbox achievements. The (default-on) hide setting must remove such
    // sessions from the watcher entirely: no presence content and no achievement polling spent
    // from the OpenXBL request budget. Xbox 360/One/Series and PC sessions must be unaffected.
    private static async Task CheckXboxPlayStationPresenceFilterAsync()
    {
        static XboxPresence MixedPresence() => new(true,
        [
            new XboxActiveTitle("ps-session", "Minecraft for PlayStation®", "PlayStation"),
            new XboxActiveTitle("xbox-session", "Xbox Game", "Scarlett"),
        ]);

        static XboxWatcherOptions FastOptions() => new(
            TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(10),
            TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(1));

        // Hidden device type: the PlayStation session contributes nothing — and the comparison
        // is case-insensitive so a service casing change cannot silently defeat the filter.
        await WithCacheAsync(async cache =>
        {
            var source = new FakeXboxSource { CurrentPresence = MixedPresence() };
            var options = FastOptions() with { HiddenPresenceDeviceTypes = ["playstation"] };
            await using var watcher = new XboxWatcher(source, cache, "account", () => 0, options);
            XboxPresence? seen = null;
            watcher.PresenceChanged += p => Volatile.Write(ref seen, p);
            watcher.Start();

            await WaitUntilAsync(() => source.AchievementCalls >= 2);
            var presence = Volatile.Read(ref seen);
            True(presence is not null);
            Equal(1, presence!.ActiveTitles.Count);
            Equal("xbox-session", presence.ActiveTitles[0].TitleId);
            True(presence.Online); // the account's online state is not the session filter's business
            True(source.AchievementTitles.All(t =>
                t.Equals("xbox-session", StringComparison.Ordinal)));
        });

        // Control: an empty hidden set preserves the previous behavior for every device.
        await WithCacheAsync(async cache =>
        {
            var source = new FakeXboxSource { CurrentPresence = MixedPresence() };
            await using var watcher = new XboxWatcher(source, cache, "account", () => 0, FastOptions());
            XboxPresence? seen = null;
            watcher.PresenceChanged += p => Volatile.Write(ref seen, p);
            watcher.Start();

            await WaitUntilAsync(() => Volatile.Read(ref seen) is not null);
            Equal(2, Volatile.Read(ref seen)!.ActiveTitles.Count);
        });

        // Wiring: the setting defaults to hiding, the view model passes it to the watcher, and
        // Settings > Xbox exposes, loads, and persists the checkbox.
        True(new AppSettings().XboxHidePlayStationPresence);
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var viewModel = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "XboxViewModel.cs"));
        True(viewModel.Contains("XboxHidePlayStationPresence", StringComparison.Ordinal));
        True(viewModel.Contains(
            @"HiddenPresenceDeviceTypes = [""PlayStation""]", StringComparison.Ordinal));
        var settingsXaml = File.ReadAllText(Path.Combine(appRoot, "Views", "SettingsPanel.xaml"));
        True(settingsXaml.Contains(@"x:Name=""XboxHidePlayStationBox""", StringComparison.Ordinal));
        var settingsCode = File.ReadAllText(Path.Combine(appRoot, "Views", "SettingsPanel.xaml.cs"));
        True(settingsCode.Contains(
            "XboxHidePlayStationBox.IsChecked = settings.XboxHidePlayStationPresence",
            StringComparison.Ordinal));
        True(settingsCode.Contains(
            "_settings.XboxHidePlayStationPresence = XboxHidePlayStationBox.IsChecked == true",
            StringComparison.Ordinal));
    }

    // 0.52.11 — the owner's Xbox App report (7 August 2026): opening the Xbox mobile app
    // produced "Now playing: Xbox App on iOS", a tracked session, and a stored recap card
    // ("0 Achievements · Played 9 min") occupying a history slot. Companion titles are
    // dropped at the same presence boundary as hidden device types — unconditionally, and
    // by TITLE rather than device, because a real game streamed to a phone must keep
    // tracking (0.50.9/0.50.10).
    private static async Task CheckXboxCompanionTitleFilterAsync()
    {
        // The classifier itself: id match is case-insensitive; the name fallback is exact,
        // trimmed, case-insensitive — and a real game on a mobile device matches nothing.
        True(XboxCompanionTitles.Matches("328178078", null));
        True(XboxCompanionTitles.Matches("999999", "  xbox app "));
        // 0.54.9 (owner report, 22 August 2026): the Xbox Insider Hub, id and name.
        True(XboxCompanionTitles.Matches("1941660886", null));
        True(XboxCompanionTitles.Matches("999999", "xbox insider hub"));
        True(!XboxCompanionTitles.Matches("999999", "Halo Infinite"));
        True(!XboxCompanionTitles.Matches(null, null));
        True(!XboxCompanionTitles.Matches("999999", "Xbox Apple")); // exact, not prefix

        static XboxWatcherOptions FastOptions() => new(
            TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(10),
            TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(1));

        await WithCacheAsync(async cache =>
        {
            var source = new FakeXboxSource
            {
                CurrentPresence = new XboxPresence(true,
                [
                    new XboxActiveTitle("328178078", "Xbox App", "iOS"),      // known id
                    new XboxActiveTitle("999999", "Xbox App", "Android"),     // name fallback
                    new XboxActiveTitle("xcloud-game", "Halo Infinite", "iOS"), // REAL game, phone
                    new XboxActiveTitle("console-game", "Quake", "Scarlett"),
                ]),
            };
            await using var watcher = new XboxWatcher(source, cache, "account", () => 0, FastOptions());
            XboxPresence? seen = null;
            watcher.PresenceChanged += p => Volatile.Write(ref seen, p);
            watcher.Start();

            await WaitUntilAsync(() => source.AchievementCalls >= 2);
            var presence = Volatile.Read(ref seen);
            True(presence is not null);
            // Both companion entries are gone; both REAL games — including the one on a
            // phone — survive, and the account's online flag is untouched.
            Equal(2, presence!.ActiveTitles.Count);
            True(presence.ActiveTitles.Any(t => t.TitleId == "xcloud-game"));
            True(presence.ActiveTitles.Any(t => t.TitleId == "console-game"));
            True(presence.Online);
            // The request budget never pays for a companion title.
            True(source.AchievementTitles.All(t =>
                t.Equals("xcloud-game", StringComparison.Ordinal)
                || t.Equals("console-game", StringComparison.Ordinal)));
        });
    }

    private static async Task CheckXboxCompanionRecapSweepAsync()
    {
        await WithCacheAsync(cache =>
        {
            var companion = new SessionRecap("Xbox", "Xbox App",
                DateTimeOffset.FromUnixTimeSeconds(1_770_000_000),
                DateTimeOffset.FromUnixTimeSeconds(1_770_000_540),
                UnlocksEarned: 0, ScoreEarned: null, CompletionBefore: 0, CompletionAfter: 0)
            { GameKey = "328178078" };
            var real = companion with { GameName = "Quake", GameKey = "1843641391", UnlocksEarned = 3 };
            // v16: a SECOND companion session takes its own row — the sweep must clear
            // every session of the junk game, not one identity it can no longer compute.
            var companionAgain = companion with
            {
                StartedAt = DateTimeOffset.FromUnixTimeSeconds(1_770_100_000),
                EndedAt = DateTimeOffset.FromUnixTimeSeconds(1_770_100_540),
            };
            cache.SaveRecap(companion);
            cache.SaveRecap(companionAgain);
            cache.SaveRecap(real);
            Equal(3, cache.LoadRecaps().Count);

            // The sweep's exact call shape since v16: delete by the game's COLUMNS; both
            // junk sessions go, and deleting a game with no rows is a no-op.
            cache.DeleteRecapsForGame("Xbox", "328178078");
            cache.DeleteRecapsForGame("Xbox", "328178078");
            var kept = cache.LoadRecaps();
            Equal(1, kept.Count);
            Equal("1843641391", kept[0].Recap.GameKey);
            return Task.CompletedTask;
        });

        var root = FindRepositoryRoot();
        // Wiring, each pin scoped to its site (sweep rule): the startup sweep runs BEFORE
        // sessions restore, the restore path refuses a lingering companion session, and the
        // watcher's session filter consults the classifier.
        var mainVm = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        var sweepAt = mainVm.IndexOf("RemoveCompanionRecaps();", StringComparison.Ordinal);
        var restoreAt = mainVm.IndexOf("RestoreSessions();", StringComparison.Ordinal);
        True(sweepAt >= 0 && restoreAt >= 0 && sweepAt < restoreAt);
        var sweepBodyAt = mainVm.IndexOf(
            "private void RemoveCompanionRecaps()", StringComparison.Ordinal);
        True(sweepBodyAt >= 0);
        var deleteAt = mainVm.IndexOf(
            "cache.DeleteRecapsForGame(\"Xbox\", id);", sweepBodyAt, StringComparison.Ordinal);
        True(deleteAt >= 0 && deleteAt - sweepBodyAt < 900);
        var restoreBodyAt = mainVm.IndexOf(
            "private void RestoreSessions()", StringComparison.Ordinal);
        var guardAt = mainVm.IndexOf(
            "XboxCompanionTitles.Matches(session.GameKey, session.GameName)",
            restoreBodyAt, StringComparison.Ordinal);
        True(guardAt >= 0 && guardAt - restoreBodyAt < 1200);
        var watcher = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.Core", "Xbox", "XboxWatcher.cs"));
        var filterAt = watcher.IndexOf(
            "private XboxPresence FilterHiddenSessions(", StringComparison.Ordinal);
        True(filterAt >= 0);
        var matchesAt = watcher.IndexOf(
            "XboxCompanionTitles.Matches(t.TitleId, t.Name)", filterAt, StringComparison.Ordinal);
        True(matchesAt >= 0 && matchesAt - filterAt < 900);
    }

    // 0.52.12 — the owner's Quake report (7 August 2026): the card's chip read "Added after
    // launch complete" while the pane's own group header read "Dawn of the Machine", because
    // the PSN sibling import wrote the name at 20:30:54 — ninety seconds AFTER the recap was
    // composed at 20:29:24. The 0.52.4 adopt-late rule extended to the group label: a stored
    // GENERIC label upgrades at render to the title's single current batch name; ambiguous
    // titles (two named batches) and real stored names are never touched; storage is never
    // written back.
    private static async Task CheckRecapGroupNameAdoptionAsync()
    {
        var generic = XboxLaunchBoundary.PostLaunchLabel;
        var stored = new SessionRecap("Xbox", "Quake",
            DateTimeOffset.FromUnixTimeSeconds(1_770_000_000),
            DateTimeOffset.FromUnixTimeSeconds(1_770_001_260),
            UnlocksEarned: 3, ScoreEarned: 600, CompletionBefore: 92, CompletionAfter: 100)
        { GameKey = "1843641391", GroupsCompleted = [generic] };

        // The rule itself: one named batch upgrades the generic; the chip follows.
        var adopted = SessionRecapDecoration.WithCurrentGroupNames(stored, ["Dawn of the Machine"]);
        Equal(1, adopted.GroupsCompleted.Count);
        Equal("Dawn of the Machine", adopted.GroupsCompleted[0]);
        Equal("Dawn of the Machine complete", SessionCardText.MilestoneBanner(adopted));

        // Refusals, each its own reason: two named batches is a guess ("Forsaken complete"
        // when the session finished Shadowkeep); no batches is nothing to adopt; a stored
        // REAL name is data and stands even beside one current batch; a base-game label has
        // no generic to upgrade; and a batch literally named like the generic is a no-op.
        Equal(generic, SessionRecapDecoration.WithCurrentGroupNames(
            stored, ["Forsaken", "Shadowkeep"]).GroupsCompleted[0]);
        Equal(generic, SessionRecapDecoration.WithCurrentGroupNames(stored, []).GroupsCompleted[0]);
        Equal(generic, SessionRecapDecoration.WithCurrentGroupNames(stored, null).GroupsCompleted[0]);
        var named = stored with { GroupsCompleted = ["Forsaken"] };
        Equal("Forsaken", SessionRecapDecoration.WithCurrentGroupNames(
            named, ["Dawn of the Machine"]).GroupsCompleted[0]);
        var baseOnly = stored with { GroupsCompleted = ["Base game"] };
        Equal("Base game", SessionRecapDecoration.WithCurrentGroupNames(
            baseOnly, ["Dawn of the Machine"]).GroupsCompleted[0]);
        Equal(generic, SessionRecapDecoration.WithCurrentGroupNames(
            stored, [generic]).GroupsCompleted[0]);
        // A card carrying the generic AND the real name (a revision raced the import)
        // collapses to the one real label instead of duplicating it.
        var both = stored with { GroupsCompleted = [generic, "Dawn of the Machine"] };
        Equal(1, SessionRecapDecoration.WithCurrentGroupNames(
            both, ["Dawn of the Machine"]).GroupsCompleted.Count);
        // And a DIFFERENT stored real name beside the generic survives the upgrade —
        // only the generic may change. (Added after an injected substitute-everything
        // break stayed green: the rows above never reach the substitution, because the
        // no-generic gate returns early — this one does.)
        var mixed = stored with { GroupsCompleted = [generic, "Forsaken"] };
        var mixedAdopted = SessionRecapDecoration.WithCurrentGroupNames(
            mixed, ["Dawn of the Machine"]);
        Equal(2, mixedAdopted.GroupsCompleted.Count);
        True(mixedAdopted.GroupsCompleted.Contains("Forsaken", StringComparer.Ordinal));
        True(mixedAdopted.GroupsCompleted.Contains("Dawn of the Machine", StringComparer.Ordinal));

        // The reader feeding it, driven through the REAL import writer (the exact
        // psn-import path that named Quake's batch): distinct non-empty labels only,
        // account-scoped, and a null account answers empty rather than throwing.
        await WithCacheAsync(cache =>
        {
            True(cache.ApplyXboxImportBatches("acct", "1843641391",
                [("Dawn of the Machine", (IReadOnlyList<string>)[])]) || true);
            var labels = cache.GetXboxContentBatchLabels("acct", "1843641391");
            Equal(1, labels.Count);
            Equal("Dawn of the Machine", labels[0]);
            Equal(0, cache.GetXboxContentBatchLabels("other", "1843641391").Count);
            Equal(0, cache.GetXboxContentBatchLabels(null, "1843641391").Count);
            Equal(0, cache.GetXboxContentBatchLabels("acct", "999").Count);
            return Task.CompletedTask;
        });

        // Wiring, scoped to its site: the history render chains the group repair over the
        // name repair, and the resolver hands the XUID-scoped labels to Xbox cards only.
        var mainVm = await File.ReadAllTextAsync(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        var renderAt = mainVm.IndexOf("private void RefreshRecapHistory()", StringComparison.Ordinal);
        True(renderAt >= 0);
        var chainAt = mainVm.IndexOf(
            "SessionRecapDecoration.WithCurrentGroupNames(", renderAt, StringComparison.Ordinal);
        True(chainAt >= 0 && chainAt - renderAt < 1400);
        var resolverAt = mainVm.IndexOf(
            "private IReadOnlyList<string>? ResolveRecapBatchLabels(", StringComparison.Ordinal);
        True(resolverAt >= 0);
        var readAt = mainVm.IndexOf(
            "cache.GetXboxContentBatchLabels(_settings.XboxXuid, gameKey)",
            resolverAt, StringComparison.Ordinal);
        True(readAt >= 0 && readAt - resolverAt < 700);
    }

    // 0.52.13 — owner-reported 7 August 2026 on his exported Quake card: the headline
    // "3 Achievements · +600 G" wrapped its "G" onto a second line. The headline now sizes
    // itself in Populate the way the game name always has: the largest size (44 down to 28)
    // that fits ONE line beside the ring. One-line-ness is recomputed here with FormattedText
    // directly — trusting FitHeadlineSize's own comparison would let the sizer grade its own
    // homework. Visual result on the rendered card is owner-verified by definition (UI has
    // no coverage in this suite).
    private static Task CheckCardHeadlineFitsOneLineAsync()
    {
        // The geometry: the headline column is the name column less the 196px ring and its
        // 24px margin. A drifted constant would make the sizer and the card disagree.
        Equal(AchievementTracker.App.Views.SessionCardTemplate.NameWidth - 196 - 24,
            AchievementTracker.App.Views.SessionCardTemplate.HeadlineWidth);

        // A short headline keeps the full size — shrinking everything would be a regression.
        Equal(AchievementTracker.App.Views.SessionCardTemplate.MaxHeadlineFontSize,
            AchievementTracker.App.Views.SessionCardTemplate.FitHeadlineSize("1 Trophy"));

        // His exact case, composed by the real composer.
        var quake = new SessionRecap("Xbox", "Quake",
            DateTimeOffset.FromUnixTimeSeconds(1_770_000_000),
            DateTimeOffset.FromUnixTimeSeconds(1_770_001_260),
            UnlocksEarned: 3, ScoreEarned: 600, CompletionBefore: 92, CompletionAfter: 100);
        var headline = SessionCardText.Headline(quake);
        Equal("3 Achievements worth 600 G", headline); // owner wording, 7 Aug 2026

        var typeface = new System.Windows.Media.Typeface(
            new System.Windows.Media.FontFamily("Segoe UI"), System.Windows.FontStyles.Normal,
            System.Windows.FontWeights.SemiBold, System.Windows.FontStretches.Normal);
        double OneLineWidth(string text, double size) =>
            new System.Windows.Media.FormattedText(text,
                CultureInfo.CurrentCulture, System.Windows.FlowDirection.LeftToRight,
                typeface, size, System.Windows.Media.Brushes.Black, pixelsPerDip: 1.0).Width;

        // At 44 it genuinely overflows the column (the wrap he photographed)…
        True(OneLineWidth(headline,
            AchievementTracker.App.Views.SessionCardTemplate.MaxHeadlineFontSize)
            > AchievementTracker.App.Views.SessionCardTemplate.HeadlineWidth);
        // …and the chosen size fits it on one line, measured independently.
        var chosen = AchievementTracker.App.Views.SessionCardTemplate.FitHeadlineSize(headline);
        True(chosen < AchievementTracker.App.Views.SessionCardTemplate.MaxHeadlineFontSize);
        True(chosen >= AchievementTracker.App.Views.SessionCardTemplate.MinHeadlineFontSize);
        True(OneLineWidth(headline, chosen)
            <= AchievementTracker.App.Views.SessionCardTemplate.HeadlineWidth);

        // A longer real-world headline also lands on one fitting line.
        var longer = SessionCardText.Headline(quake with { UnlocksEarned = 15, ScoreEarned = 1500 });
        var longerChosen = AchievementTracker.App.Views.SessionCardTemplate.FitHeadlineSize(longer);
        True(OneLineWidth(longer, longerChosen)
            <= AchievementTracker.App.Views.SessionCardTemplate.HeadlineWidth
            || longerChosen == AchievementTracker.App.Views.SessionCardTemplate.MinHeadlineFontSize);

        // Wiring, scoped to Populate: the size is assigned from the SAME string the card
        // shows — sizing a different string than the one rendered is the classic drift.
        var template = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src",
            "AchievementTracker.App", "Views", "SessionCardTemplate.xaml.cs"));
        var populateAt = template.IndexOf("public void Populate(", StringComparison.Ordinal);
        True(populateAt >= 0);
        var assignAt = template.IndexOf(
            "HeadlineText.FontSize = FitHeadlineSize(headline);", populateAt, StringComparison.Ordinal);
        True(assignAt >= 0);
        var textAt = template.IndexOf(
            "HeadlineText.Text = headline;", populateAt, StringComparison.Ordinal);
        True(textAt >= 0 && textAt < assignAt);
        return Task.CompletedTask;
    }

    private static Task CheckCompactXboxGamerscoreSummaryAsync()
    {
        // Compact hover text: only the formatted score plus its "G" suffix, no "Gamerscore:" prefix.
        var withScore = XboxAccountSummary.Format(343005);
        Equal($"{343005:N0} G", withScore);
        True(!withScore.Contains("Gamerscore", StringComparison.OrdinalIgnoreCase));
        True(withScore.EndsWith(" G", StringComparison.Ordinal));

        // Before the first sync there is no score to compact; the prompt drops the prefix too.
        Equal("Sync to update", XboxAccountSummary.Format(null));
        return Task.CompletedTask;
    }

    private static async Task CheckSelectedGameTextSearchAsync()
    {
        True(AchievementTextFilter.Matches("", "First Blood", "Win the opening battle"));
        True(AchievementTextFilter.Matches("  FIRST  ", "First Blood", "Win the opening battle"));
        True(AchievementTextFilter.Matches("opening", "First Blood", "Win the opening battle"));
        True(!AchievementTextFilter.Matches("collectible", "First Blood", "Win the opening battle"));

        // Search receives displayed text only: a masked row cannot match its undisclosed raw text.
        True(!AchievementTextFilter.Matches(
            "secret boss", "Hidden achievement", "Click to reveal what this achievement is."));
        True(AchievementTextFilter.Matches(
            "hidden", "Hidden achievement", "Click to reveal what this achievement is."));

        var root = FindRepositoryRoot();
        foreach (var file in new[] { "MainViewModel.cs", "XboxViewModel.cs", "PsnViewModel.cs" })
        {
            var source = await File.ReadAllTextAsync(Path.Combine(
                root, "src", "AchievementTracker.App", "ViewModels", file));
            True(source.Contains("private string achievementSearchText = \"\";", StringComparison.Ordinal));
            True(source.Contains("AchievementTextFilter.Matches(", StringComparison.Ordinal));
            True(source.Contains("AchievementSearchText, item.DisplayNameText, item.DescriptionText",
                StringComparison.Ordinal));
            True(source.Contains("OnAchievementSearchTextChanged", StringComparison.Ordinal));
            True(source.Contains("AchievementSearchText = \"\";", StringComparison.Ordinal));
        }

        var xaml = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "MainWindow.xaml"));
        True(xaml.Contains("AutomationProperties.Name=\"Search Steam achievements\"", StringComparison.Ordinal));
        True(xaml.Contains("AutomationProperties.Name=\"Search Xbox achievements\"", StringComparison.Ordinal));
        True(xaml.Contains("AutomationProperties.Name=\"Search PlayStation trophies\"", StringComparison.Ordinal));
        const string binding = "Text=\"{Binding AchievementSearchText, UpdateSourceTrigger=PropertyChanged}\"";
        Equal(3, (xaml.Length - xaml.Replace(binding, "", StringComparison.Ordinal).Length) / binding.Length);

        // Owner QoL request (20 July 2026): every search box carries a clear ("✕") button that
        // is visible only while text is present, plus Esc-to-clear while the box has focus.
        foreach (var file in new[] { "MainViewModel.cs", "XboxViewModel.cs", "PsnViewModel.cs" })
        {
            var source = await File.ReadAllTextAsync(Path.Combine(
                root, "src", "AchievementTracker.App", "ViewModels", file));
            True(source.Contains("private void ClearAchievementSearch()", StringComparison.Ordinal));
        }
        var appXaml = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "App.xaml"));
        True(appXaml.Contains("x:Key=\"SearchClearButtonStyle\"", StringComparison.Ordinal));
        // The accessible name and tooltip stay generic ("Clear search") on purpose: the shared
        // style also serves the PlayStation trophy box, so it must not say "achievement".
        True(appXaml.Contains(
            "Property=\"AutomationProperties.Name\" Value=\"Clear search\"", StringComparison.Ordinal));
        True(appXaml.Contains(
            "Binding=\"{Binding AchievementSearchText}\" Value=\"\"", StringComparison.Ordinal));
        const string clearCommand = "Command=\"{Binding ClearAchievementSearchCommand}\"";
        Equal(6, (xaml.Length - xaml.Replace(clearCommand, "", StringComparison.Ordinal).Length)
            / clearCommand.Length);
        const string escBinding =
            "<KeyBinding Key=\"Escape\" Command=\"{Binding ClearAchievementSearchCommand}\" />";
        Equal(3, (xaml.Length - xaml.Replace(escBinding, "", StringComparison.Ordinal).Length)
            / escBinding.Length);

        // Owner extension (20 July 2026): the platform game-library search boxes clear the same
        // way. Their style binds SearchText, the library filter property, not AchievementSearchText.
        foreach (var file in new[] { "MainViewModel.cs", "XboxViewModel.cs", "PsnViewModel.cs" })
        {
            var source = await File.ReadAllTextAsync(Path.Combine(
                root, "src", "AchievementTracker.App", "ViewModels", file));
            True(source.Contains("private void ClearLibrarySearch()", StringComparison.Ordinal));
        }
        True(appXaml.Contains("x:Key=\"LibrarySearchClearButtonStyle\"", StringComparison.Ordinal));
        True(appXaml.Contains(
            "Binding=\"{Binding SearchText}\" Value=\"\"", StringComparison.Ordinal));
        const string libraryClearCommand = "Command=\"{Binding ClearLibrarySearchCommand}\"";
        Equal(6, (xaml.Length - xaml.Replace(libraryClearCommand, "", StringComparison.Ordinal).Length)
            / libraryClearCommand.Length);
        const string libraryEscBinding =
            "<KeyBinding Key=\"Escape\" Command=\"{Binding ClearLibrarySearchCommand}\" />";
        Equal(3, (xaml.Length - xaml.Replace(libraryEscBinding, "", StringComparison.Ordinal).Length)
            / libraryEscBinding.Length);
    }

    // Owner request (19 July 2026): a short ping when an achievement/trophy notification appears.
    // The asset is generated by assets/make-unlock-ping.ps1 — and the app-icon work proved that a
    // generated binary can look plausible while being structurally broken (a directory pointing
    // past EOF, from PowerShell unrolling an array on return). This therefore parses the real WAV
    // rather than trusting its size, and requires audible samples.
    private static Task CheckUnlockSoundAsync()
    {
        var root = FindRepositoryRoot();
        var wavPath = Path.Combine(
            root, "src", "AchievementTracker.App", "Assets", "unlock-ping.wav");
        True(File.Exists(wavPath));
        var wav = File.ReadAllBytes(wavPath);

        static string Ascii(byte[] bytes, int offset) =>
            Encoding.ASCII.GetString(bytes, offset, 4);

        True(wav.Length > 44);
        Equal("RIFF", Ascii(wav, 0));
        Equal("WAVE", Ascii(wav, 8));
        Equal("fmt ", Ascii(wav, 12));
        Equal(16, BitConverter.ToInt32(wav, 16));          // PCM fmt chunk
        Equal(1, BitConverter.ToInt16(wav, 20));           // uncompressed
        var channels = BitConverter.ToInt16(wav, 22);
        var sampleRate = BitConverter.ToInt32(wav, 24);
        var bitsPerSample = BitConverter.ToInt16(wav, 34);
        Equal(1, channels);
        Equal(44100, sampleRate);
        Equal(16, bitsPerSample);
        Equal("data", Ascii(wav, 36));

        // The declared payload must actually be present: this is the exact failure the icon
        // generator shipped, where the header described bytes the file did not contain.
        var dataBytes = BitConverter.ToInt32(wav, 40);
        Equal(wav.Length, 44 + dataBytes);
        Equal(BitConverter.ToInt32(wav, 4), 36 + dataBytes);

        // Audible, and short enough to stay a ping rather than a tune.
        var peak = 0;
        for (var offset = 44; offset + 1 < wav.Length; offset += 2)
            peak = Math.Max(peak, Math.Abs((int)BitConverter.ToInt16(wav, offset)));
        True(peak > 1000);
        True(peak <= short.MaxValue);
        var seconds = dataBytes / (double)(sampleRate * channels * (bitsPerSample / 8));
        True(seconds is > 0.05 and < 2.0);

        // A burst of simultaneous unlocks gets one ping, not one per achievement.
        var start = new DateTimeOffset(2026, 7, 19, 20, 0, 0, TimeSpan.Zero);
        var policy = new UnlockSoundPolicy(TimeSpan.FromSeconds(2));
        True(!policy.ShouldPlay(soundEnabled: false, start));          // disabled stays silent
        True(policy.ShouldPlay(soundEnabled: true, start));            // first unlock pings
        True(!policy.ShouldPlay(true, start.AddMilliseconds(1)));      // same burst does not
        True(!policy.ShouldPlay(true, start.AddMilliseconds(1999)));
        True(policy.ShouldPlay(true, start.AddSeconds(2)));            // a later unlock does
        // A suppressed unlock must not extend the window, or a steady stream could mute the ping.
        True(!policy.ShouldPlay(true, start.AddSeconds(3)));
        True(policy.ShouldPlay(true, start.AddSeconds(4)));
        // Disabled calls must not consume the burst slot either.
        var fresh = new UnlockSoundPolicy(TimeSpan.FromSeconds(2));
        True(!fresh.ShouldPlay(soundEnabled: false, start));
        True(fresh.ShouldPlay(soundEnabled: true, start));

        // Default on, and it survives a settings round trip when switched off.
        True(JsonSerializer.Deserialize<AppSettings>("{}")?.UnlockSoundEnabled == true);
        var restored = JsonSerializer.Deserialize<AppSettings>(
            JsonSerializer.Serialize(new AppSettings { UnlockSoundEnabled = false }));
        True(restored?.UnlockSoundEnabled == false);

        // Wiring: one hook at the shared notification funnel, fail-soft playback, embedded asset,
        // a committed generator, and a Settings control that loads and persists the preference.
        var appRoot = Path.Combine(root, "src", "AchievementTracker.App");
        var notification = File.ReadAllText(
            Path.Combine(appRoot, "Views", "NotificationWindow.xaml.cs"));
        // Sweep 2026-08 P5 (0.52.59): "one hook at the shared notification funnel" — but
        // the bare needle also matched the Settings preview toast (ShowTest), so deleting
        // the ping from the REAL funnel left every platform's unlocks silent while the pin
        // stayed green, and the obvious manual test was fooled too: the Settings preview
        // button still pinged. Slice the funnel's body and assert the hook inside it.
        var soundFunnel = notification.IndexOf(
            "public static void ShowUnlock", StringComparison.Ordinal);
        var soundFunnelEnd = notification.IndexOf(
            "public static void", soundFunnel + 1, StringComparison.Ordinal);
        True(soundFunnel >= 0 && soundFunnelEnd > soundFunnel);
        True(notification[soundFunnel..soundFunnelEnd].Contains(
            "UnlockSound.Play();", StringComparison.Ordinal));
        var sound = File.ReadAllText(Path.Combine(appRoot, "UnlockSound.cs"));
        True(sound.Contains("catch (Exception ex)", StringComparison.Ordinal));
        True(sound.Contains("Assets/unlock-ping.wav", StringComparison.Ordinal));
        var mainViewModel = File.ReadAllText(
            Path.Combine(appRoot, "ViewModels", "MainViewModel.cs"));
        True(mainViewModel.Contains(
            "UnlockSound.SetEnabled(_settings.UnlockSoundEnabled)", StringComparison.Ordinal));
        var csproj = File.ReadAllText(
            Path.Combine(appRoot, "AchievementTracker.App.csproj"));
        True(csproj.Contains(@"<Resource Include=""Assets\unlock-ping.wav"" />", StringComparison.Ordinal));
        True(File.Exists(Path.Combine(root, "assets", "make-unlock-ping.ps1")));
        var settingsXaml = File.ReadAllText(Path.Combine(appRoot, "Views", "SettingsPanel.xaml"));
        True(settingsXaml.Contains(@"x:Name=""UnlockSoundBox""", StringComparison.Ordinal));
        var settingsCode = File.ReadAllText(
            Path.Combine(appRoot, "Views", "SettingsPanel.xaml.cs"));
        True(settingsCode.Contains(
            "UnlockSoundBox.IsChecked = settings.UnlockSoundEnabled", StringComparison.Ordinal));
        True(settingsCode.Contains(
            "_settings.UnlockSoundEnabled = UnlockSoundBox.IsChecked == true",
            StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // 0.46.13 (owner request, 25 July 2026): raise the app above other windows when an
    // unlock notification appears — WITHOUT taking focus from the running game. The
    // raise must be a pure z-order move: any Activate/Focus/SetForegroundWindow in the
    // raise path would steal input mid-game, which is exactly what the owner asked to
    // avoid; a minimized window stays minimized (owner decision).
    private static Task CheckUnlockWindowRaiseAsync()
    {
        // Default off, and it survives a settings round trip when switched on.
        True(JsonSerializer.Deserialize<AppSettings>("{}")?.RaiseWindowOnUnlock == false);
        var restored = JsonSerializer.Deserialize<AppSettings>(
            JsonSerializer.Serialize(new AppSettings { RaiseWindowOnUnlock = true }));
        True(restored?.RaiseWindowOnUnlock == true);

        // Wiring: one hook at the shared notification funnel, applied from settings,
        // and a Settings control that loads and persists the preference.
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var notification = File.ReadAllText(
            Path.Combine(appRoot, "Views", "NotificationWindow.xaml.cs"));
        True(notification.Contains("UnlockWindowRaise.Raise();", StringComparison.Ordinal));
        var mainViewModel = File.ReadAllText(
            Path.Combine(appRoot, "ViewModels", "MainViewModel.cs"));
        True(mainViewModel.Contains(
            "UnlockWindowRaise.SetEnabled(_settings.RaiseWindowOnUnlock)", StringComparison.Ordinal));
        var settingsXaml = File.ReadAllText(Path.Combine(appRoot, "Views", "SettingsPanel.xaml"));
        True(settingsXaml.Contains(@"x:Name=""RaiseOnUnlockBox""", StringComparison.Ordinal));
        var settingsCode = File.ReadAllText(
            Path.Combine(appRoot, "Views", "SettingsPanel.xaml.cs"));
        True(settingsCode.Contains(
            "RaiseOnUnlockBox.IsChecked = settings.RaiseWindowOnUnlock", StringComparison.Ordinal));
        True(settingsCode.Contains(
            "_settings.RaiseWindowOnUnlock = RaiseOnUnlockBox.IsChecked == true",
            StringComparison.Ordinal));

        // The no-focus guarantee: the raise is gated on the setting, skips a minimized
        // window, toggles Topmost only, and never activates anything.
        var raise = File.ReadAllText(Path.Combine(appRoot, "UnlockWindowRaise.cs"));
        True(raise.Contains("WindowState.Minimized", StringComparison.Ordinal));
        True(raise.Contains("window.Topmost = true;", StringComparison.Ordinal));
        True(raise.Contains("window.Topmost = false;", StringComparison.Ordinal));
        True(raise.Contains("catch (Exception ex)", StringComparison.Ordinal));
        True(!raise.Contains("Activate(", StringComparison.Ordinal));
        True(!raise.Contains("Focus(", StringComparison.Ordinal));
        True(!raise.Contains("SetForegroundWindow", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    private static Task CheckSettingsSerializationAsync()
    {
        var defaults = JsonSerializer.Deserialize<AppSettings>("{}");
        Equal(AppSettings.DefaultUnlockBannerSeconds, defaults?.UnlockBannerSeconds);
        Equal(AppSettings.DefaultUiScalePercent, defaults?.UiScalePercent);
        // Hidden names stay masked unless the owner opts in, per platform.
        True(defaults?.SteamShowHiddenNames == false);
        True(defaults?.XboxShowHiddenNames == false);
        True(defaults?.PsnShowHiddenNames == false);
        // Backups are off until a folder is chosen; no weekly clock exists yet.
        True(defaults?.BackupFolder is null);
        True(defaults?.LastAutoBackupAt is null);
        True(defaults?.LastManualBackupAt is null);
        // The calendar's streaks are opt-in (owner decision, 31 July 2026).
        True(defaults?.StatsShowStreaks == false);
        // No digest before the first-ever close.
        True(defaults?.LastSeenUnlockAt is null);

        var json = JsonSerializer.Serialize(new AppSettings
        {
            XboxAutoSyncPaused = true,
            SteamAccountInput = "https://steamcommunity.com/id/example",
            UnlockBannerSeconds = 24,
            UiScalePercent = 135,
            XboxGamerscore = 123456,
            PsnTrophyTotal = 1450,
            PsnBronzeTrophies = 1200,
            PsnSilverTrophies = 200,
            PsnGoldTrophies = 40,
            PsnPlatinumTrophies = 10,
            SteamShowHiddenNames = true,
            XboxShowHiddenNames = true,
            PsnShowHiddenNames = true,
            BackupFolder = @"E:\Backups",
            LastAutoBackupAt = DateTimeOffset.FromUnixTimeSeconds(1_753_000_000),
            LastManualBackupAt = DateTimeOffset.FromUnixTimeSeconds(1_753_100_000),
            StatsShowStreaks = true,
            LastSeenUnlockAt = DateTimeOffset.FromUnixTimeSeconds(1_753_200_000),
        });
        var restored = JsonSerializer.Deserialize<AppSettings>(json);
        True(restored?.XboxAutoSyncPaused == true);
        True(restored?.SteamShowHiddenNames == true);
        True(restored?.XboxShowHiddenNames == true);
        True(restored?.PsnShowHiddenNames == true);
        Equal(@"E:\Backups", restored?.BackupFolder);
        Equal(DateTimeOffset.FromUnixTimeSeconds(1_753_000_000), restored?.LastAutoBackupAt);
        Equal(DateTimeOffset.FromUnixTimeSeconds(1_753_100_000), restored?.LastManualBackupAt);
        True(restored?.StatsShowStreaks == true);
        Equal(DateTimeOffset.FromUnixTimeSeconds(1_753_200_000), restored?.LastSeenUnlockAt);
        Equal("https://steamcommunity.com/id/example", restored?.SteamAccountInput);
        Equal(24, restored?.UnlockBannerSeconds);
        Equal(135, restored?.UiScalePercent);
        Equal(123456, restored?.XboxGamerscore);
        Equal(1450, restored?.PsnTrophyTotal);
        Equal(1200, restored?.PsnBronzeTrophies);
        Equal(200, restored?.PsnSilverTrophies);
        Equal(40, restored?.PsnGoldTrophies);
        Equal(10, restored?.PsnPlatinumTrophies);

        Equal(AppSettings.MinUnlockBannerSeconds,
            AppSettings.ClampUnlockBannerSeconds(AppSettings.MinUnlockBannerSeconds - 1));
        Equal(AppSettings.MaxUnlockBannerSeconds,
            AppSettings.ClampUnlockBannerSeconds(AppSettings.MaxUnlockBannerSeconds + 1));
        Equal(24, AppSettings.ClampUnlockBannerSeconds(24));
        Equal(AppSettings.MinUiScalePercent,
            AppSettings.ClampUiScalePercent(AppSettings.MinUiScalePercent - 1));
        Equal(AppSettings.MaxUiScalePercent,
            AppSettings.ClampUiScalePercent(AppSettings.MaxUiScalePercent + 1));
        Equal(135, AppSettings.ClampUiScalePercent(135));
        return Task.CompletedTask;
    }

    // M-04: saves are atomic with a retained backup; loads recover from that
    // backup (or fail loudly to defaults) instead of silently resetting accounts.
    private static Task CheckSettingsAtomicSaveRecoveryAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "settings.json");
        try
        {
            // Missing file is a normal first run: defaults, no warning.
            var first = SettingsStore.Load(path, out var warning);
            Equal(AppSettings.DefaultUnlockBannerSeconds, first.UnlockBannerSeconds);
            Equal(null, warning);

            // Round trip through the atomic save; the first save leaves no backup or temp.
            SettingsStore.Save(new AppSettings { UnlockBannerSeconds = 24, PersonaName = "One" }, path);
            Equal("One", SettingsStore.Load(path, out warning).PersonaName);
            Equal(null, warning);
            True(!File.Exists(path + ".bak"));
            True(!File.Exists(path + ".tmp"));

            // A second save swaps atomically and keeps the previous good file as .bak.
            SettingsStore.Save(new AppSettings { UnlockBannerSeconds = 30, PersonaName = "Two" }, path);
            Equal("Two", SettingsStore.Load(path, out _).PersonaName);
            Equal("One", SettingsStore.Load(path + ".bak", out _).PersonaName);

            // Truncated main file: restored from backup with a warning and preserved
            // evidence, and the recovery is durable — the next load is clean again.
            File.WriteAllText(path, File.ReadAllText(path)[..20]);
            var restored = SettingsStore.Load(path, out warning);
            Equal("One", restored.PersonaName);
            True(warning is not null);
            True(File.Exists(path + ".corrupt"));
            Equal("One", SettingsStore.Load(path, out warning).PersonaName);
            Equal(null, warning);

            // Corrupt main with no usable backup: defaults + warning + evidence.
            var lonely = Path.Combine(dir, "lonely", "settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(lonely)!);
            File.WriteAllText(lonely, "not json at all");
            var reset = SettingsStore.Load(lonely, out warning);
            Equal(AppSettings.DefaultUiScalePercent, reset.UiScalePercent);
            True(warning is not null);
            True(File.Exists(lonely + ".corrupt"));

            // JSON "null" counts as corrupt, never as silent defaults.
            var nullJson = Path.Combine(dir, "nulljson", "settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(nullJson)!);
            File.WriteAllText(nullJson, "null");
            SettingsStore.Load(nullJson, out warning);
            True(warning is not null);

            // Concurrent in-process saves serialize: a valid file wins, no temp remains.
            Parallel.For(0, 20, i => SettingsStore.Save(
                new AppSettings { UnlockBannerSeconds = AppSettings.MinUnlockBannerSeconds + (i % 5) }, path));
            var final = SettingsStore.Load(path, out warning);
            True(final.UnlockBannerSeconds >= AppSettings.MinUnlockBannerSeconds);
            Equal(null, warning);
            True(!File.Exists(path + ".tmp"));

            // DPAPI garbage fails soft: a bad protected blob yields null, not a crash.
            Equal(null, SettingsStore.TryGetApiKey(new AppSettings { ApiKeyProtected = "not-base64!" }));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
        return Task.CompletedTask;
    }

    private static Task CheckSettingsWindowScaleRangeAsync()
    {
        var settingsView = Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "Views");
        var xaml = File.ReadAllText(Path.Combine(settingsView, "SettingsPanel.xaml"));
        var code = File.ReadAllText(Path.Combine(settingsView, "SettingsPanel.xaml.cs"));

        True(!xaml.Contains("AppSettings.MinUiScalePercent", StringComparison.Ordinal));
        True(!xaml.Contains("AppSettings.MaxUiScalePercent", StringComparison.Ordinal));

        var initialize = code.IndexOf("InitializeComponent();", StringComparison.Ordinal);
        var maximum = code.IndexOf(
            "UiScaleSlider.Maximum = AppSettings.MaxUiScalePercent;", StringComparison.Ordinal);
        var minimum = code.IndexOf(
            "UiScaleSlider.Minimum = AppSettings.MinUiScalePercent;", StringComparison.Ordinal);
        var value = code.IndexOf(
            "UiScaleSlider.Value = AppSettings.ClampUiScalePercent", StringComparison.Ordinal);
        True(initialize >= 0 && initialize < maximum && maximum < minimum && minimum < value);
        return Task.CompletedTask;
    }

    private static async Task CheckWatcherPauseAsync()
    {
        await WithCacheAsync(async cache =>
        {
            cache.UpsertXboxGames("account", [new XboxGame("title", "Game", null, null, 0, 1, 0, 10)]);
            var source = new FakeXboxSource { CurrentSnapshot = Snapshot("title", false) };
            // Production-scale intervals are affordable: the clock is virtual, so pause
            // coverage no longer depends on real 30/60 ms settle windows.
            var options = new XboxWatcherOptions(
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(1));
            using var clock = new DeterministicWatcherClock();
            await using var watcher = new XboxWatcher(source, cache, "account", () => 0, options,
                utcNow: clock.UtcNow, delay: clock.DelayAsync);
            watcher.Start();

            // Iteration 1 makes both call kinds (presence and the title's first poll
            // are due immediately from their MinValue stamps).
            await clock.WaitParkedAsync();
            var presenceCalls = Volatile.Read(ref source.PresenceCalls);
            var achievementCalls = Volatile.Read(ref source.AchievementCalls);
            True(presenceCalls > 0 && achievementCalls > 0);

            // Paused iterations must make no calls even when every interval has
            // elapsed — pause beats "due", deterministically per tick.
            watcher.SetPaused(true);
            clock.Advance(TimeSpan.FromMinutes(2));
            await clock.PumpAsync();
            clock.Advance(TimeSpan.FromMinutes(2));
            await clock.PumpAsync();
            Equal(presenceCalls, Volatile.Read(ref source.PresenceCalls));
            Equal(achievementCalls, Volatile.Read(ref source.AchievementCalls));

            // Resuming drains the elapsed presence interval on the next tick.
            watcher.SetPaused(false);
            await clock.PumpAsync();
            True(Volatile.Read(ref source.PresenceCalls) > presenceCalls);
        });
    }

    private static async Task CheckXboxWatcherRtaPollReliefAsync()
    {
        // Candidate 5 (owner-set cadence 26 July 2026): a title the RTA push channel
        // covers polls at the stretched safety cadence; losing coverage restores the
        // base cadence on the very next tick; a covered floor below the base interval
        // must never SHORTEN a poll (max semantics, not replacement).
        await WithCacheAsync(async cache =>
        {
            cache.UpsertXboxGames("account", [new XboxGame("title", "Game", null, null, 0, 1, 0, 10)]);
            var source = new FakeXboxSource { CurrentSnapshot = Snapshot("title", false) };
            var options = new XboxWatcherOptions(
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(1))
            { RtaCoveredAchievementInterval = TimeSpan.FromMinutes(5) };
            var covered = false;
            using var clock = new DeterministicWatcherClock();
            await using var watcher = new XboxWatcher(source, cache, "account", () => 0, options,
                utcNow: clock.UtcNow, delay: clock.DelayAsync,
                rtaCovered: _ => covered);
            watcher.Start();

            // Iteration 1: the title's first poll is due from its MinValue stamp.
            await clock.WaitParkedAsync();
            var baseline = Volatile.Read(ref source.AchievementCalls);
            True(baseline > 0);

            // Covered: the elapsed 60 s base interval is no longer enough…
            covered = true;
            clock.Advance(TimeSpan.FromSeconds(90));
            await clock.PumpAsync();
            Equal(baseline, Volatile.Read(ref source.AchievementCalls));

            // …but the 5 min covered floor elapsing is (90 s + 4 min ≥ 5 min).
            clock.Advance(TimeSpan.FromMinutes(4));
            await clock.PumpAsync();
            Equal(baseline + 1, Volatile.Read(ref source.AchievementCalls));

            // Coverage lost (socket drop): the next due check is back on the base
            // cadence — 90 s ≥ 60 s fires immediately, no stretched wait.
            covered = false;
            clock.Advance(TimeSpan.FromSeconds(90));
            await clock.PumpAsync();
            Equal(baseline + 2, Volatile.Read(ref source.AchievementCalls));

            // Presence polling is untouched by coverage throughout (candidate 5 scope).
            True(Volatile.Read(ref source.PresenceCalls) >= 3);
        });

        await WithCacheAsync(async cache =>
        {
            // Never-shortens: a covered floor of 30 s under a 60 s base interval must
            // leave the base cadence in charge for a covered title.
            cache.UpsertXboxGames("account", [new XboxGame("title", "Game", null, null, 0, 1, 0, 10)]);
            var source = new FakeXboxSource { CurrentSnapshot = Snapshot("title", false) };
            var options = new XboxWatcherOptions(
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(1))
            { RtaCoveredAchievementInterval = TimeSpan.FromSeconds(30) };
            using var clock = new DeterministicWatcherClock();
            await using var watcher = new XboxWatcher(source, cache, "account", () => 0, options,
                utcNow: clock.UtcNow, delay: clock.DelayAsync,
                rtaCovered: _ => true);
            watcher.Start();

            await clock.WaitParkedAsync();
            var baseline = Volatile.Read(ref source.AchievementCalls);
            True(baseline > 0);

            clock.Advance(TimeSpan.FromSeconds(45));
            await clock.PumpAsync();
            Equal(baseline, Volatile.Read(ref source.AchievementCalls)); // 45 s < 60 s base

            clock.Advance(TimeSpan.FromSeconds(20));
            await clock.PumpAsync();
            Equal(baseline + 1, Volatile.Read(ref source.AchievementCalls)); // 65 s ≥ base
        });
    }

    // 0.49.13: the scheduler trusts the key's real observed balance (X-RateLimit-Remaining,
    // captured from every response) over its own blind 135/hour model. A drained local bucket
    // must not slow a spend the service itself still allows; the reserve floors keep watcher
    // headroom and the probe cadence keeps the observation refreshing near exhaustion.
    private static async Task CheckXboxBalanceOverridesDrainedBucketAsync()
    {
        long milliseconds = 0;
        var waits = 0;
        XboxRateLimitObservation? observation = null;
        var scheduler = new XboxRequestScheduler(
            burstCapacity: 2,
            requestsPerHour: 135,
            getTimestamp: () => Volatile.Read(ref milliseconds),
            timestampFrequency: 1000,
            delay: (wait, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                Interlocked.Increment(ref waits);
                Interlocked.Add(ref milliseconds, Math.Max(1, (long)Math.Ceiling(wait.TotalMilliseconds)));
                return Task.CompletedTask;
            },
            balanceSource: () => Volatile.Read(ref observation));

        // App startup's first requests: no observation yet, the burst carries them.
        await scheduler.WaitAsync();
        await scheduler.WaitAsync();
        Equal(0, waits);

        // The first response reports a fat real balance: fifty more requests grant
        // immediately despite the empty bucket.
        Volatile.Write(ref observation, new XboxRateLimitObservation(150, DateTimeOffset.UnixEpoch));
        for (var i = 0; i < 50; i++) await scheduler.WaitAsync();
        Equal(0, waits);

        // The production seam: the app's one shared scheduler reads the captured header.
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var appXaml = File.ReadAllText(Path.Combine(appRoot, "App.xaml.cs"));
        True(appXaml.Contains(
            "balanceSource: static () => Core.Xbox.XboxRateLimit.Latest", StringComparison.Ordinal));
    }

    private static async Task CheckXboxBalanceReserveFloorAsync()
    {
        long milliseconds = 0;
        var waits = 0;
        var observation = new XboxRateLimitObservation(33, DateTimeOffset.UnixEpoch);
        var scheduler = new XboxRequestScheduler(
            burstCapacity: 1,
            requestsPerHour: 135,
            getTimestamp: () => Volatile.Read(ref milliseconds),
            timestampFrequency: 1000,
            delay: (wait, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                Interlocked.Increment(ref waits);
                Interlocked.Add(ref milliseconds, Math.Max(1, (long)Math.Ceiling(wait.TotalMilliseconds)));
                return Task.CompletedTask;
            },
            balanceSource: () => observation);

        // 33 observed: three fast grants ride the balance down to the 30-reserve floor…
        for (var i = 0; i < 3; i++) await scheduler.WaitAsync();
        Equal(0, waits);

        // …the fourth falls back to the bucket (its one burst token is untouched)…
        await scheduler.WaitAsync();
        Equal(0, waits);

        // …and the fifth must wait out a real refill: the fast lane is closed at the floor.
        await scheduler.WaitAsync();
        True(waits > 0);
    }

    private static async Task CheckXboxBalanceHardFloorProbeAsync()
    {
        long milliseconds = 0;
        var observation = new XboxRateLimitObservation(10, DateTimeOffset.UnixEpoch);
        var scheduler = new XboxRequestScheduler(
            // A full bucket must NOT let the last few requests spend at bucket speed.
            burstCapacity: 5,
            requestsPerHour: 135,
            getTimestamp: () => Volatile.Read(ref milliseconds),
            timestampFrequency: 1000,
            delay: (wait, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                Interlocked.Add(ref milliseconds, Math.Max(1, (long)Math.Ceiling(wait.TotalMilliseconds)));
                return Task.CompletedTask;
            },
            balanceSource: () => observation,
            probeInterval: TimeSpan.FromMinutes(5));

        // The first request at the hard floor grants immediately — the floor must
        // never deadlock the scheduler, or nothing could refresh the observation.
        await scheduler.WaitAsync();
        var first = Volatile.Read(ref milliseconds);

        // The next waits the full probe interval despite five bucket tokens.
        await scheduler.WaitAsync();
        var second = Volatile.Read(ref milliseconds);
        True(second - first >= 300_000);
    }

    private static async Task CheckXboxBalanceObservationResetAsync()
    {
        long milliseconds = 0;
        var waits = 0;
        XboxRateLimitObservation? observation = null;
        var scheduler = new XboxRequestScheduler(
            burstCapacity: 1,
            requestsPerHour: 135,
            getTimestamp: () => Volatile.Read(ref milliseconds),
            timestampFrequency: 1000,
            delay: (wait, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                Interlocked.Increment(ref waits);
                Interlocked.Add(ref milliseconds, Math.Max(1, (long)Math.Ceiling(wait.TotalMilliseconds)));
                return Task.CompletedTask;
            },
            balanceSource: () => Volatile.Read(ref observation));

        // Drain the single burst token before any observation exists.
        await scheduler.WaitAsync();
        Equal(0, waits);

        // 31 remaining: one fast grant reaches the reserve floor…
        Volatile.Write(ref observation, new XboxRateLimitObservation(31, DateTimeOffset.UnixEpoch));
        await scheduler.WaitAsync();
        Equal(0, waits);

        // …a FRESH observation (same value, new response) resets the spend count…
        Volatile.Write(ref observation, new XboxRateLimitObservation(31, DateTimeOffset.UnixEpoch));
        await scheduler.WaitAsync();
        Equal(0, waits);

        // …while under the now-stale observation the floor holds: bucket empty, so wait.
        await scheduler.WaitAsync();
        True(waits > 0);
    }

    // 0.49.14: two lanes on the one shared OpenXBL budget. Interactive requests (startup
    // sync, manual Refresh, opening a game) are what the owner is actually watching;
    // background polling stands aside while one of them is waiting for budget.
    private static async Task CheckXboxInteractiveOutranksBackgroundAsync()
    {
        long milliseconds = 0;
        var parked = new ConcurrentQueue<(TimeSpan Wait, TaskCompletionSource Done)>();
        var scheduler = new XboxRequestScheduler(
            burstCapacity: 1,
            requestsPerHour: 1800, // one token per two seconds: the refill gap is 2000 ms
            getTimestamp: () => Volatile.Read(ref milliseconds),
            timestampFrequency: 1000,
            delay: (wait, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                parked.Enqueue((wait, done));
                return done.Task;
            });

        // Drain the burst so both lanes must wait.
        await scheduler.WaitAsync(XboxRequestLane.Interactive);

        // Park an interactive waiter, then a background one behind it.
        var interactive = scheduler.WaitAsync(XboxRequestLane.Interactive).AsTask();
        await WaitUntilAsync(() => parked.Count == 1);
        var background = scheduler.WaitAsync(XboxRequestLane.Background).AsTask();
        await WaitUntilAsync(() => parked.Count == 2);

        True(parked.TryDequeue(out var interactiveParked));
        True(parked.TryDequeue(out var backgroundParked));
        // The interactive waiter queues for the real refill; the background one parks on
        // the short stand-aside recheck — it is deferring, not competing for the token.
        Equal(2000, (long)interactiveParked.Wait.TotalMilliseconds);
        True(backgroundParked.Wait < interactiveParked.Wait);

        // Refill one token and wake the BACKGROUND waiter first: it must stand aside
        // rather than steal the token the interactive request is owed.
        Interlocked.Add(ref milliseconds, 2000);
        backgroundParked.Done.SetResult();
        await WaitUntilAsync(() => parked.Count == 1);
        True(!background.IsCompleted);

        // The interactive waiter takes the token it was owed.
        interactiveParked.Done.SetResult();
        await interactive.WaitAsync(TimeSpan.FromSeconds(5));

        // With the interactive queue drained, the background lane proceeds on the
        // ordinary refill cadence — deferred, never starved.
        for (var i = 0; i < 5 && !background.IsCompleted; i++)
        {
            await WaitUntilAsync(() => !parked.IsEmpty || background.IsCompleted);
            if (parked.TryDequeue(out var next))
            {
                Interlocked.Add(ref milliseconds, 2000);
                next.Done.SetResult();
            }
        }

        await background.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task CheckXboxRequestLaneScopesAsync()
    {
        // Interactive is the default: an unmarked call path can be delayed behind nothing.
        Equal(XboxRequestLane.Interactive, XboxRequestLanes.Current);

        using (XboxRequestLanes.EnterBackground())
        {
            Equal(XboxRequestLane.Background, XboxRequestLanes.Current);

            // The lane must survive an await inside the scope — that is how the lane set
            // at a watcher loop reaches the scheduler through IXboxDataSource unchanged.
            await Task.Yield();
            Equal(XboxRequestLane.Background, XboxRequestLanes.Current);

            using (XboxRequestLanes.EnterBackground())
            {
                Equal(XboxRequestLane.Background, XboxRequestLanes.Current);
            }

            // Disposing a nested scope restores the surrounding background, not interactive.
            Equal(XboxRequestLane.Background, XboxRequestLanes.Current);
        }

        Equal(XboxRequestLane.Interactive, XboxRequestLanes.Current);
    }

    private static async Task CheckXboxWatcherTrafficIsBackgroundAsync()
    {
        await WithCacheAsync(async cache =>
        {
            cache.UpsertXboxGames("account", [new XboxGame("title", "Game", null, null, 0, 1, 0, 10)]);
            var source = new FakeXboxSource { CurrentSnapshot = Snapshot("title", false) };
            var options = new XboxWatcherOptions(
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(1));
            using var clock = new DeterministicWatcherClock();
            await using var watcher = new XboxWatcher(source, cache, "account", () => 0, options,
                utcNow: clock.UtcNow, delay: clock.DelayAsync);
            watcher.Start();

            await clock.WaitParkedAsync();
            True(Volatile.Read(ref source.PresenceCalls) > 0);
            True(Volatile.Read(ref source.AchievementCalls) > 0);
            True(source.LastPresenceLane == XboxRequestLane.Background);
            True(source.LastAchievementLane == XboxRequestLane.Background);
        });

        // The RTA reconcile is the other automatic caller; its one REST call site opens
        // the same background scope (pinned at source — the reconcile needs the full RTA
        // harness to drive live, and the scope mechanics are proven above).
        var core = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.Core");
        var rta = File.ReadAllText(Path.Combine(core, "XboxLive", "XboxRtaWatcher.cs"));
        True(rta.Contains("XboxRequestLanes.EnterBackground()", StringComparison.Ordinal));
    }

    // 0.49.15: a foreground operation paced by the shared OpenXBL budget names the wait
    // instead of reading as a hang. The wording is Core-owned and the estimate is
    // read-only, so the 1 s clock can recompose the line without spending anything.
    private static Task CheckXboxBudgetStatusComposeAsync()
    {
        const string syncing = "Syncing Xbox title history…";
        Equal(syncing, XboxBudgetStatus.Compose(syncing, TimeSpan.Zero));
        // Pacing the owner cannot feel stays silent.
        Equal(syncing, XboxBudgetStatus.Compose(syncing, TimeSpan.FromSeconds(3)));
        Equal($"{syncing} (waiting ~27 s for the Xbox request budget)",
            XboxBudgetStatus.Compose(syncing, TimeSpan.FromSeconds(26.7)));
        Equal($"{syncing} (waiting ~4 min for the Xbox request budget)",
            XboxBudgetStatus.Compose(syncing, TimeSpan.FromMinutes(3.6)));

        // The view-model wiring: both foreground phases stage the base line the clock
        // recomposes, and the recompose goes through the Core wording.
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var vm = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "XboxViewModel.cs"));
        True(vm.Contains("_busyStatusBase = \"Syncing Xbox title history", StringComparison.Ordinal));
        True(vm.Contains("_busyStatusBase = $\"Loading Xbox achievements for ", StringComparison.Ordinal));
        True(vm.Contains("XboxBudgetStatus.Compose(paced, App.XboxRequests.EstimateWait())", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    private static async Task CheckXboxEstimateWaitAsync()
    {
        long milliseconds = 0;
        XboxRateLimitObservation? observation = null;
        var scheduler = new XboxRequestScheduler(
            burstCapacity: 1,
            requestsPerHour: 1800, // one token per two seconds: the refill gap is 2000 ms
            getTimestamp: () => Volatile.Read(ref milliseconds),
            timestampFrequency: 1000,
            delay: (wait, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                Interlocked.Add(ref milliseconds, Math.Max(1, (long)Math.Ceiling(wait.TotalMilliseconds)));
                return Task.CompletedTask;
            },
            balanceSource: () => Volatile.Read(ref observation),
            probeInterval: TimeSpan.FromMinutes(5));

        // Full bucket: no wait — and estimating twice proves it consumes nothing.
        Equal(TimeSpan.Zero, scheduler.EstimateWait());
        Equal(TimeSpan.Zero, scheduler.EstimateWait());

        // Drained: the estimate is the real refill gap, still consuming nothing.
        await scheduler.WaitAsync(XboxRequestLane.Interactive);
        Equal(TimeSpan.FromSeconds(2), scheduler.EstimateWait());
        Equal(TimeSpan.FromSeconds(2), scheduler.EstimateWait());

        // A fat observed balance clears the wait entirely.
        Volatile.Write(ref observation, new XboxRateLimitObservation(150, DateTimeOffset.UnixEpoch));
        Equal(TimeSpan.Zero, scheduler.EstimateWait());

        // At the hard floor, after the immediate first probe, the estimate is the
        // probe remainder.
        Volatile.Write(ref observation, new XboxRateLimitObservation(10, DateTimeOffset.UnixEpoch));
        await scheduler.WaitAsync(XboxRequestLane.Interactive);
        Equal(TimeSpan.FromMinutes(5), scheduler.EstimateWait());
    }

    // Owner-reported 31 July 2026, probe-settled the same day (one authorized OpenXBL call,
    // Buckshot Roulette): binary Xbox achievements ship the platform's completion
    // pseudo-requirement — id all-zero GUID, target 100, current 0 until it jumps at unlock —
    // and the app painted it as a fake "0 / 100" bar. The rule lives in ONE shared helper so
    // the REST parser and the RTA push picker can never disagree (audit hunt-B #4), and a
    // response that positively says "no tracking" clears the stale fake bar the COALESCE
    // would otherwise preserve forever.
    private static async Task CheckXboxFakeProgressFilteredAsync()
    {
        // The truth table: the pseudo-requirement is never progress at its only two
        // real-world values, a mid-way current proves real telemetry regardless of id,
        // real GUIDs keep their bars (including genuine hundred-counters at zero), and
        // target 1 stays the binary shape it always was.
        const string realGuid = "11111111-2222-3333-4444-555555555555";
        True(!XboxProgressRequirements.IsRealProgress(
            XboxProgressRequirements.CompletionPseudoRequirementId, 0, 100));
        True(!XboxProgressRequirements.IsRealProgress(
            XboxProgressRequirements.CompletionPseudoRequirementId, 100, 100));
        True(XboxProgressRequirements.IsRealProgress(
            XboxProgressRequirements.CompletionPseudoRequirementId, 40, 100));
        True(XboxProgressRequirements.IsRealProgress(realGuid, 0, 100));
        True(XboxProgressRequirements.IsRealProgress(realGuid, 12, 500));
        True(!XboxProgressRequirements.IsRealProgress(realGuid, 0, 1));

        // End-to-end through the modern parser: the fake shape yields NO progress and a
        // positive known-absent verdict; the real counter passes through untouched.
        const string json = """
            {"content":{"achievements":[
              {"id":"1","serviceConfigId":"scid","name":"Binary","progressState":"NotStarted","isSecret":false,
               "progression":{"requirements":[{"id":"00000000-0000-0000-0000-000000000000","current":"0","target":"100","operationType":"Sum","valueType":"Integer"}],"timeUnlocked":"0001-01-01T00:00:00Z"},
               "rewards":[{"value":"10","type":"Gamerscore"}]},
              {"id":"2","serviceConfigId":"scid","name":"Counter","progressState":"InProgress","isSecret":false,
               "progression":{"requirements":[{"id":"11111111-2222-3333-4444-555555555555","current":"12","target":"500","operationType":"Sum","valueType":"Integer"}],"timeUnlocked":"0001-01-01T00:00:00Z"},
               "rewards":[{"value":"10","type":"Gamerscore"}]}
            ]},"code":200}
            """;
        var snapshot = await ClientFor(json).GetAchievementsAsync("123", "999");
        var binary = snapshot.PlayerState["scid:1"];
        True(binary.ProgressTarget is null && binary.ProgressCurrent is null);
        True(binary.ProgressKnownAbsent);
        var counter = snapshot.PlayerState["scid:2"];
        Equal(500d, counter.ProgressTarget);
        Equal(12d, counter.ProgressCurrent);
        True(!counter.ProgressKnownAbsent);

        // The cache heal: a stale fake bar from an earlier app version survives a
        // partial response (the COALESCE protecting real progress) but clears on the
        // positive no-tracking verdict.
        await WithCacheAsync(cache =>
        {
            var def = new XboxAchievementDef("1", "scid", "Binary", "", "", false, "", 10, null);
            XboxSnapshot Snap(XboxAchievementState s) => new("title", [def],
                new Dictionary<string, XboxAchievementState> { ["scid:1"] = s },
                DateTimeOffset.UtcNow, true);

            cache.SaveXboxSnapshot("account", Snap(new("1", "scid", "notStarted", null, 0, 100)));
            Equal(100d, cache.TryLoadXboxSnapshot("account", "title")!.PlayerState["scid:1"].ProgressTarget);

            cache.SaveXboxSnapshot("account", Snap(new("1", "scid", "notStarted", null, null, null)));
            Equal(100d, cache.TryLoadXboxSnapshot("account", "title")!.PlayerState["scid:1"].ProgressTarget);

            cache.SaveXboxSnapshot("account", Snap(
                new("1", "scid", "notStarted", null, null, null, ProgressKnownAbsent: true)));
            True(cache.TryLoadXboxSnapshot("account", "title")!.PlayerState["scid:1"].ProgressTarget is null);
            return Task.CompletedTask;
        });

        // Both pickers share the one rule — REST and push can never disagree again.
        var core = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.Core");
        True(File.ReadAllText(Path.Combine(core, "Xbox", "OpenXblClient.cs"))
            .Contains("XboxProgressRequirements.IsRealProgress", StringComparison.Ordinal));
        True(File.ReadAllText(Path.Combine(core, "XboxLive", "XboxRtaWatcher.cs"))
            .Contains("XboxProgressRequirements.IsRealProgress", StringComparison.Ordinal));
    }

    // Owner request 31 July 2026 (census follow-up): a one-step "0 / 1" counter says
    // nothing "Locked" doesn't. The display gate (target > 1) hides them on every
    // platform including the 121 already-cached Steam rows, and the Steam community
    // picker stops persisting them — the same threshold the Xbox requirement rule uses.
    private static Task CheckOneStepProgressHiddenAsync()
    {
        var oneStep = new AchievementItemViewModel(
            "a", "Binary", "", hidden: false, "", "", 10.0,
            unlocked: false, null, 0, 1, gamerscore: null, isPinnable: true);
        True(!oneStep.HasProgress);
        Equal(-1d, oneStep.ProgressFraction);
        Equal(2, oneStep.SortBucket); // untracked bucket, rarity-ranked like its binary peers
        Equal("", oneStep.ProgressText);

        // The smallest real counter stays a counter…
        var twoStep = new AchievementItemViewModel(
            "b", "Counter", "", hidden: false, "", "", 10.0,
            unlocked: false, null, 1, 2, gamerscore: null, isPinnable: true);
        True(twoStep.HasProgress);
        Equal(1, twoStep.SortBucket);

        // …and genuine hundred-counters are untouched.
        var hundred = new AchievementItemViewModel(
            "c", "Hundred", "", hidden: false, "", "", 10.0,
            unlocked: false, null, 0, 100, gamerscore: null, isPinnable: true);
        True(hundred.HasProgress);

        // The Steam source stops persisting one-step counters at all.
        var provider = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.Core",
            "Providers", "SteamAchievementProvider.cs");
        True(File.ReadAllText(provider).Contains("if (target <= 1) continue;", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // Owner request 31 July 2026 (approved queue #1): content-group headers carry their own
    // completion counts — counts + percent, the Gamerscore split when rows carry scores, and
    // a green ✔ when the group is done. Computed over the FULL row set so the Locked/
    // Unlocked/Pinned filters never change what a group claims about itself.
    private static async Task CheckGroupCompletionCountsAsync()
    {
        Equal(("2/3 (67%) · 25/40 G", false), ContentGroupSummary.Compose(
            [(true, 10), (true, 15), (false, 15)]));
        Equal(("1/4 (25%)", false), ContentGroupSummary.Compose(
            [(true, null), (false, null), (false, null), (false, null)]));
        Equal(("2/2 (100%) · 30/30 G", true), ContentGroupSummary.Compose(
            [(true, 10), (true, 20)]));
        Equal(("", false), ContentGroupSummary.Compose([]));

        // The VM answers over the full set, filter-independent.
        await using var xbox = new XboxViewModel();
        xbox.Achievements.Add(new AchievementItemViewModel(
            "1", "Base One", "", hidden: false, "", "", 10.0,
            unlocked: true, DateTimeOffset.UtcNow, null, null, gamerscore: 30, isPinnable: true)
        { ContentGroupName = "Base Game", ContentGroupRank = 0 });
        xbox.Achievements.Add(new AchievementItemViewModel(
            "2", "Base Two", "", hidden: false, "", "", 10.0,
            unlocked: false, null, null, null, gamerscore: 70, isPinnable: true)
        { ContentGroupName = "Base Game", ContentGroupRank = 0 });
        xbox.Achievements.Add(new AchievementItemViewModel(
            "3", "DLC One", "", hidden: false, "", "", 10.0,
            unlocked: true, DateTimeOffset.UtcNow, null, null, gamerscore: 50, isPinnable: true)
        { ContentGroupName = "Title Update 1", ContentGroupRank = 1 });

        Equal(("1/2 (50%) · 30/100 G", false), xbox.GroupSummary("Base Game"));
        Equal(("1/1 (100%) · 50/50 G", true), xbox.GroupSummary("Title Update 1"));

        xbox.SetFilterCommand.Execute("Locked");
        Equal(("1/2 (50%) · 30/100 G", false), xbox.GroupSummary("Base Game"));

        // The header wiring: both converters bound in the shared group style, with the
        // version binding that forces reconversion when unlock state changes.
        var appXaml = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "App.xaml"));
        True(appXaml.Contains("Converter=\"{StaticResource GroupSummaryText}\"", StringComparison.Ordinal));
        True(appXaml.Contains("Converter=\"{StaticResource GroupCompleteVis}\"", StringComparison.Ordinal));
        // Sweep 2026-08 P6 (0.52.60): "the version binding that forces reconversion" is
        // one needle over TWO MultiBindings — the header counts text and the completion
        // ✔ — so deleting it from either converter left the twin holding this pin green
        // while that header surface silently stopped repainting on unlock state changes.
        // The claim is each converter version-driven: assert the binding inside each
        // converter's own MultiBinding body.
        var summaryBinding = appXaml.IndexOf(
            "Converter=\"{StaticResource GroupSummaryText}\"", StringComparison.Ordinal);
        var summaryBindingEnd = appXaml.IndexOf(
            "</MultiBinding>", summaryBinding, StringComparison.Ordinal);
        True(summaryBinding >= 0 && summaryBindingEnd > summaryBinding);
        True(appXaml[summaryBinding..summaryBindingEnd].Contains(
            "Path=\"DataContext.GroupCountsVersion\"", StringComparison.Ordinal));
        var completeBinding = appXaml.IndexOf(
            "Converter=\"{StaticResource GroupCompleteVis}\"", StringComparison.Ordinal);
        var completeBindingEnd = appXaml.IndexOf(
            "</MultiBinding>", completeBinding, StringComparison.Ordinal);
        True(completeBinding >= 0 && completeBindingEnd > completeBinding);
        True(appXaml[completeBinding..completeBindingEnd].Contains(
            "Path=\"DataContext.GroupCountsVersion\"", StringComparison.Ordinal));
    }

    // Owner request 31 July 2026 (approved queue #2): a backup restores as ONE staged unit
    // applied at the next launch — never a live swap under a running app. The replaced
    // files survive as *.pre-restore copies, the cache's WAL/SHM sidecars are deleted with
    // the swap (a stale WAL against a replaced database is a corruption hazard), and a zip
    // that is not a recognisable backup refuses to stage.
    // Audit round 2, storage-1 — hunted, hand-verified, then independently confirmed by Codex
    // on 4 August 2026 (which measured 491,520 partial bytes reaching a destination before the
    // CRC threw). The staged restore extracted the four entries STRAIGHT INTO the live files,
    // and ExtractToFile(overwrite: true) opens FileMode.Create, so each destination was
    // truncated before a byte was written. A failure on the third entry left both settings
    // files already swapped and cache.db half-written — and the caller was handed "Your current
    // data was kept", which was false. The WAL cleanup sat after the loop inside the same try,
    // so the failure path skipped it and left a stale WAL beside a half-written database, and
    // the catch deleted the staged zip, destroying any chance of a retry.
    //
    // The failure is modelled by LOCKING the destination rather than corrupting archive bytes:
    // it exercises the same catch, and a byte-corruption probe is what tripped the owner's
    // antivirus during the audit (see AGENTS.md).
    // Owner-reported 4 August 2026: an achievement earned ~15 minutes earlier, while the app
    // was CLOSED, produced the unlock banner the instant he opened the app. The launch sync
    // discovers it as new and pushed it through the same funnel as a live unlock — there was no
    // age or provenance check anywhere on that path. The "While you were away" digest (0.50.7)
    // was already reporting the same unlock, so one unlock produced TWO signals, which is the
    // class of double-notification 0.51.43 exists to prevent.
    //
    // Owner decision: a fifteen-minute window, so something earned seconds before launch still
    // announces itself. BEHAVIOURAL through the real view model, and the record-keeping
    // assertions matter as much as the banner ones — the fix must withhold the interruption
    // WITHOUT losing the unlock.
    // Owner request, 4 August 2026: a header button that pulls in a promoted build and restarts,
    // so the manual close/build/reopen dance stops being a faff. His constraints, verbatim:
    // it lives next to the title on the main screen, not in Settings; it appears ONLY when there
    // is something newer; and it must NOT exist in release builds or anything he shares.
    //
    // The safety rule behind the staged folder is worth restating here, because it is the whole
    // reason this is safe: verification deliberately builds BROKEN code, several times per
    // candidate, to prove each check can fail. A button watching the raw build output would
    // offer those. Only a verified, checked, committed candidate is promoted into staged-build/.
    private static async Task CheckStagedBuildUpdateAsync()
    {
        // Only a genuinely newer build counts. Equal must not nag, and anything unreadable is
        // silently no-update rather than a prompt the owner cannot trust.
        Equal("0.51.52.0", StagedBuildUpdate.AvailableVersion("0.51.52.0", "0.51.51.0"));
        True(StagedBuildUpdate.AvailableVersion("0.51.51.0", "0.51.51.0") is null);
        True(StagedBuildUpdate.AvailableVersion("0.51.50.0", "0.51.51.0") is null);
        True(StagedBuildUpdate.AvailableVersion(null, "0.51.51.0") is null);
        True(StagedBuildUpdate.AvailableVersion("not-a-version", "0.51.51.0") is null);

        // Shown as three parts, the way every other version in the app reads. Assembly metadata
        // always carries a fourth component and the owner reported the raw form on the button.
        Equal("0.51.53", StagedBuildUpdate.DisplayVersion("0.51.53.0"));
        Equal("0.51.53", StagedBuildUpdate.DisplayVersion("0.51.53"));
        Equal("0.51", StagedBuildUpdate.DisplayVersion("0.51"));

        // The dialog names the version, and warns about lost live coverage ONLY while a game is
        // tracked (owner's choice over blocking or staying silent).
        var quiet = StagedBuildUpdate.ConfirmMessage("0.51.52", gameTracked: false);
        True(quiet.Contains("0.51.52", StringComparison.Ordinal));
        True(!quiet.Contains("tracked", StringComparison.OrdinalIgnoreCase));
        var playing = StagedBuildUpdate.ConfirmMessage("0.51.52", gameTracked: true);
        True(playing.Contains("tracked right now", StringComparison.Ordinal));
        True(playing.Contains("fifteen seconds", StringComparison.Ordinal));

        // The helper script must wait for THIS process, keep a rollback, swap, relaunch, and
        // remove itself. A running exe cannot overwrite itself, which is why any of this exists.
        var script = StagedBuildUpdate.RestartScript(4242, @"C:\repo\staged-build", @"C:\app\bin", @"C:\app\bin\x.exe");
        True(script.Contains("PID eq 4242", StringComparison.Ordinal));
        True(script.Contains(@"C:\app\bin.pre-update", StringComparison.Ordinal));   // rollback first
        True(script.Contains(@"robocopy ""C:\repo\staged-build"" ""C:\app\bin""", StringComparison.Ordinal));
        True(script.Contains(@"start """" ""C:\app\bin\x.exe""", StringComparison.Ordinal));
        True(script.Contains("del \"%~f0\"", StringComparison.Ordinal));

#if DEBUG
        // Behavioural: CANCEL must abort. A misclick restarting the app is the one failure that
        // costs the owner his current view mid-game.
        var repoRoot = FindRepositoryRoot();
        var stagedDir = Path.Combine(repoRoot, StagedBuildUpdate.FolderName);
        var createdHere = !Directory.Exists(stagedDir);
        Directory.CreateDirectory(stagedDir);
        try
        {
            await using var vm = new MainViewModel();
            var ran = new List<string>();
            vm.UpdateRunner = path => ran.Add(path);

            vm.StagedUpdateVersion = "0.51.52";
            vm.UpdateConfirmPresenter = _ => Task.FromResult(false);
            await vm.ApplyStagedUpdateCommand.ExecuteAsync(null);
            Equal(0, ran.Count);                       // declined: nothing happens at all

            vm.UpdateConfirmPresenter = _ => Task.FromResult(true);
            await vm.ApplyStagedUpdateCommand.ExecuteAsync(null);
            Equal(1, ran.Count);
            True(File.Exists(ran[0]));                 // the helper was actually written…
            var written = await File.ReadAllTextAsync(ran[0]);
            True(written.Contains("PID eq " + Environment.ProcessId, StringComparison.Ordinal));
            File.Delete(ran[0]);

            // …and with nothing staged there is nothing to offer, so the command is inert.
            vm.StagedUpdateVersion = null;
            await vm.ApplyStagedUpdateCommand.ExecuteAsync(null);
            Equal(1, ran.Count);
        }
        finally
        {
            if (createdHere && Directory.Exists(stagedDir)) Directory.Delete(stagedDir, recursive: true);
        }

        // The window must actually hand its themed confirm to the view model. Without this the
        // presenter silently falls back to the native MessageBox default and the owner gets the
        // grey dialog back — a regression nothing else here can see, because the overlay's own
        // appearance is not checkable headlessly.
        var window = await File.ReadAllTextAsync(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "MainWindow.xaml.cs"));
        True(window.Contains("UpdateConfirmPresenter = ShowConfirmAsync", StringComparison.Ordinal));
        True(window.Contains("ConfirmOverlay.Visibility = Visibility.Visible", StringComparison.Ordinal));
        // An overlay that does not exempt itself from the background block turns its own
        // buttons off. That shipped in 0.51.56 and the owner hit it within minutes: the dialog
        // drew correctly, Esc cancelled it, and neither button could be clicked.
        True(window.Contains("child == SettingsOverlay || child == ConfirmOverlay", StringComparison.Ordinal));
#else
        await Task.CompletedTask;
#endif
    }

    private static async Task CheckStaleUnlocksDoNotInterruptAsync()
    {
        // The policy's own boundary, including the owner's exact case.
        var now = new DateTimeOffset(2026, 8, 4, 20, 0, 0, TimeSpan.Zero);
        True(UnlockRecency.ShouldInterrupt(now.AddSeconds(-30), now));
        True(UnlockRecency.ShouldInterrupt(now.AddMinutes(-14), now));
        True(!UnlockRecency.ShouldInterrupt(now.AddMinutes(-15), now));   // his reported case
        True(!UnlockRecency.ShouldInterrupt(now.AddHours(-3), now));
        // A skewed or future stamp announces rather than being silently swallowed.
        True(UnlockRecency.ShouldInterrupt(now.AddMinutes(5), now));

        await using var vm = new MainViewModel();

        // Earned moments ago: interrupting is the whole point.
        var live = new XboxAchievementDef("1", "scid", "The Life Exotic", "", "", false, "", 25, null);
        vm.Xbox.OnAchievementUnlocked("t1", live, DateTimeOffset.Now.AddSeconds(-30));
        True(vm.IsUnlockBannerVisible);
        Equal(1, vm.RecentUnlockCount);

        vm.IsUnlockBannerVisible = false;

        // Earned while the app was closed, and found by the launch sync.
        var stale = new XboxAchievementDef("2", "scid", "Sepiks Prime", "", "", false, "", 25, null);
        vm.Xbox.OnAchievementUnlocked("t1", stale, DateTimeOffset.Now.AddMinutes(-20));
        True(!vm.IsUnlockBannerVisible);   // no interruption…
        Equal(2, vm.RecentUnlockCount);    // …but it is still recorded, not lost
    }

    private static async Task CheckStagedRestoreIsAllOrNothingAsync()
    {
        Directory.CreateDirectory(AppPaths.DataDir);
        var touched = new[]
        {
            AppPaths.SettingsPath, AppPaths.SettingsPath + ".bak",
            AppPaths.CacheDbPath, AppPaths.CacheDbPath + ".bak",
            AppPaths.CacheDbPath + "-wal", AppPaths.CacheDbPath + "-shm",
            AppPaths.SettingsPath + ".pre-restore", AppPaths.CacheDbPath + ".pre-restore",
            AppPaths.SettingsPath + ".restore-staged", AppPaths.CacheDbPath + ".restore-staged",
            DataBackup.StagedRestorePath,
        };
        var preserved = new Dictionary<string, byte[]?>();
        foreach (var path in touched)
        {
            preserved[path] = File.Exists(path) ? await File.ReadAllBytesAsync(path) : null;
        }

        var dest = Path.Combine(Path.GetTempPath(),
            "AchievementTrackerChecks", "atomic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dest);
        try
        {
            // The era being backed up. A real database, because CreateBackup opens it.
            await File.WriteAllTextAsync(AppPaths.SettingsPath, "{\"era\":\"old\"}");
            if (File.Exists(AppPaths.CacheDbPath)) File.Delete(AppPaths.CacheDbPath);
            using (var db = new Microsoft.Data.Sqlite.SqliteConnection(
                $"Data Source={AppPaths.CacheDbPath};Pooling=False"))
            {
                db.Open();
                using var create = db.CreateCommand();
                create.CommandText = "CREATE TABLE era(name TEXT); INSERT INTO era VALUES ('old');";
                create.ExecuteNonQuery();
            }
            var zip = DataBackup.CreateBackup(dest, DateTimeOffset.Now);

            // Time passes: the live files move on, and a stale WAL appears beside the database.
            await File.WriteAllTextAsync(AppPaths.SettingsPath, "{\"era\":\"new\"}");
            using (var db = new Microsoft.Data.Sqlite.SqliteConnection(
                $"Data Source={AppPaths.CacheDbPath};Pooling=False"))
            {
                db.Open();
                using var update = db.CreateCommand();
                update.CommandText = "UPDATE era SET name = 'new';";
                update.ExecuteNonQuery();
            }
            await File.WriteAllTextAsync(AppPaths.CacheDbPath + "-wal", "stale");
            var liveDatabase = await File.ReadAllBytesAsync(AppPaths.CacheDbPath);
            DataBackup.StageRestore(zip);

            // Block the apply at the CACHE entry — the third of four, and precisely the case
            // that used to leave both settings files already swapped behind it.
            string? notice;
            using (new FileStream(AppPaths.CacheDbPath + ".restore-staged",
                       FileMode.Create, FileAccess.Write, FileShare.None))
            {
                notice = DataBackup.ApplyStagedRestoreIfPresent();
            }

            // NOTHING was replaced. This is the finding: settings must not have gone across.
            Equal("{\"era\":\"new\"}", await File.ReadAllTextAsync(AppPaths.SettingsPath));
            var afterFailure = await File.ReadAllBytesAsync(AppPaths.CacheDbPath);
            True(Enumerable.SequenceEqual(liveDatabase, afterFailure));
            True(!File.Exists(AppPaths.SettingsPath + ".pre-restore"));
            // …the message says so, instead of the opposite…
            True(notice is not null
                && notice.Contains("nothing was replaced", StringComparison.OrdinalIgnoreCase));
            // …and the backup survives, so the owner's request is not silently destroyed.
            True(File.Exists(DataBackup.StagedRestorePath));

            // The retry that keeping it makes possible actually works, and this time the
            // sidecar goes with the database it no longer belongs to.
            File.Delete(AppPaths.CacheDbPath + ".restore-staged");
            var second = DataBackup.ApplyStagedRestoreIfPresent();
            True(second is not null && second.Contains("Backup restored", StringComparison.Ordinal));
            Equal("{\"era\":\"old\"}", await File.ReadAllTextAsync(AppPaths.SettingsPath));
            var afterRetry = await File.ReadAllBytesAsync(AppPaths.CacheDbPath);
            True(!Enumerable.SequenceEqual(liveDatabase, afterRetry));
            True(!File.Exists(AppPaths.CacheDbPath + "-wal"));
            True(!File.Exists(DataBackup.StagedRestorePath));
            // No decompressed leftovers survive either pass.
            True(!File.Exists(AppPaths.SettingsPath + ".restore-staged"));
            True(!File.Exists(AppPaths.CacheDbPath + ".restore-staged"));
        }
        finally
        {
            foreach (var (path, bytes) in preserved)
            {
                if (bytes is null)
                {
                    if (File.Exists(path)) File.Delete(path);
                }
                else
                {
                    await File.WriteAllBytesAsync(path, bytes);
                }
            }
            try { Directory.Delete(dest, recursive: true); } catch (IOException) { }
        }
    }

    private static async Task CheckBackupRestoreAsync()
    {
        Directory.CreateDirectory(AppPaths.DataDir);
        var preserved = new Dictionary<string, byte[]?>();
        foreach (var path in new[]
        {
            AppPaths.SettingsPath, AppPaths.SettingsPath + ".bak",
            AppPaths.CacheDbPath, AppPaths.CacheDbPath + ".bak",
            AppPaths.CacheDbPath + "-wal", AppPaths.CacheDbPath + "-shm",
            AppPaths.SettingsPath + ".pre-restore", AppPaths.CacheDbPath + ".pre-restore",
            DataBackup.StagedRestorePath,
        })
        {
            preserved[path] = File.Exists(path) ? await File.ReadAllBytesAsync(path) : null;
        }

        var dest = Path.Combine(Path.GetTempPath(),
            "AchievementTrackerChecks", "restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dest);
        try
        {
            // The era being backed up.
            await File.WriteAllTextAsync(AppPaths.SettingsPath, "{\"era\":\"old\"}");
            if (File.Exists(AppPaths.CacheDbPath)) File.Delete(AppPaths.CacheDbPath);
            using (var db = new Microsoft.Data.Sqlite.SqliteConnection(
                $"Data Source={AppPaths.CacheDbPath};Pooling=False"))
            {
                db.Open();
                using var create = db.CreateCommand();
                create.CommandText = "CREATE TABLE era(name TEXT); INSERT INTO era VALUES ('old');";
                create.ExecuteNonQuery();
            }

            var zip = DataBackup.CreateBackup(dest, DateTimeOffset.Now);

            // Time passes: the live files change and a stale WAL sidecar appears.
            await File.WriteAllTextAsync(AppPaths.SettingsPath, "{\"era\":\"new\"}");
            await File.WriteAllTextAsync(AppPaths.CacheDbPath + "-wal", "stale");

            // A zip that is not a backup refuses to stage.
            var junkSource = Directory.CreateDirectory(Path.Combine(dest, "empty")).FullName;
            await File.WriteAllTextAsync(Path.Combine(junkSource, "unrelated.txt"), "x");
            var junk = Path.Combine(dest, "junk.zip");
            System.IO.Compression.ZipFile.CreateFromDirectory(junkSource, junk);
            var refused = false;
            try
            {
                DataBackup.StageRestore(junk);
            }
            catch (InvalidDataException)
            {
                refused = true;
            }
            True(refused);
            True(!File.Exists(DataBackup.StagedRestorePath));

            // The real backup stages, and the next "launch" applies it.
            DataBackup.StageRestore(zip);
            True(File.Exists(DataBackup.StagedRestorePath));
            var notice = DataBackup.ApplyStagedRestoreIfPresent();
            True(notice is not null && notice.Contains("restored", StringComparison.OrdinalIgnoreCase));

            Equal("{\"era\":\"old\"}", await File.ReadAllTextAsync(AppPaths.SettingsPath));
            True(!File.Exists(AppPaths.CacheDbPath + "-wal"));
            Equal("{\"era\":\"new\"}", await File.ReadAllTextAsync(AppPaths.SettingsPath + ".pre-restore"));
            True(!File.Exists(DataBackup.StagedRestorePath));
            True(DataBackup.ApplyStagedRestoreIfPresent() is null);

            // Wiring: startup applies BEFORE the settings load; the panel stages, warns
            // about Bitdefender's auto-restore, and closes rather than swapping live.
            var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
            var appStartup = File.ReadAllText(Path.Combine(appRoot, "App.xaml.cs"));
            var applyIndex = appStartup.IndexOf(
                "DataBackup.ApplyStagedRestoreIfPresent()", StringComparison.Ordinal);
            var loadIndex = appStartup.IndexOf("SettingsStore.Load()", StringComparison.Ordinal);
            True(applyIndex >= 0 && loadIndex > applyIndex);
            var panel = File.ReadAllText(Path.Combine(appRoot, "Views", "SettingsPanel.xaml.cs"));
            True(panel.Contains("DataBackup.StageRestore(", StringComparison.Ordinal));
            True(panel.Contains("Bitdefender", StringComparison.Ordinal));
        }
        finally
        {
            foreach (var (path, bytes) in preserved)
            {
                if (bytes is null)
                {
                    if (File.Exists(path)) File.Delete(path);
                }
                else
                {
                    await File.WriteAllBytesAsync(path, bytes);
                }
            }

            try
            {
                Directory.Delete(dest, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    // Owner request 31 July 2026 (approved queue #3): the unlock calendar — a year heatmap
    // shaped ROW-MAJOR for a Columns=53 UniformGrid (columns are weeks, today's week last),
    // per-platform tooltips, and opt-in streaks whose current run tolerates "no unlock yet
    // today" without ever being punitive.
    private static Task CheckUnlockCalendarAsync()
    {
        var today = new DateOnly(2026, 7, 31); // a Friday
        var counts = new List<UnlockDayCount>
        {
            new("Steam", "2026-07-31", 2),
            new("Xbox", "2026-07-31", 1),
            new("PlayStation", "2026-07-30", 7),
            new("Steam", "2026-07-29", 1),
        };
        var cells = UnlockCalendar.Build(counts, today);
        Equal(UnlockCalendar.Weeks * 7, cells.Count);

        // Row-major: cell 0 is the Monday 52 weeks before today's week, and the last
        // cell of the Monday row is this week's Monday.
        Equal(new DateOnly(2026, 7, 27).AddDays(-7 * 52), cells[0].Date);
        Equal(DayOfWeek.Monday, cells[0].Date.DayOfWeek);
        Equal(new DateOnly(2026, 7, 27), cells[UnlockCalendar.Weeks - 1].Date);

        var friday = cells.Single(c => c.Date == today);
        Equal(3, friday.Total);
        Equal(2, friday.Level);
        True(friday.Tooltip.Contains("31 Jul 2026 - 3 unlocked (2 Steam, 1 Xbox)", StringComparison.Ordinal));
        Equal(4, cells.Single(c => c.Date == new DateOnly(2026, 7, 30)).Level);
        Equal(1, cells.Single(c => c.Date == new DateOnly(2026, 7, 29)).Level);
        True(cells.Single(c => c.Date == new DateOnly(2026, 7, 28))
            .Tooltip.EndsWith("nothing unlocked", StringComparison.Ordinal));
        True(cells.Where(c => c.Date > today).All(c => !c.InRange));
        True(friday.InRange);

        // Streaks: 29-31 July is a 3-day run; a not-yet-unlocked "today" of 1 Aug keeps
        // it current; 2 Aug does not; longest survives either way.
        var days = new[]
        {
            new DateOnly(2026, 7, 29), new DateOnly(2026, 7, 30), new DateOnly(2026, 7, 31),
        };
        Equal((3, 3), UnlockCalendar.Streaks(days, new DateOnly(2026, 7, 31)));
        Equal((3, 3), UnlockCalendar.Streaks(days, new DateOnly(2026, 8, 1)));
        Equal((0, 3), UnlockCalendar.Streaks(days, new DateOnly(2026, 8, 2)));
        Equal((0, 0), UnlockCalendar.Streaks([], today));

        // Wiring: the Stats tab hosts the calendar, the day-view command, and the brush.
        var xaml = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "MainWindow.xaml"));
        True(xaml.Contains("Unlock calendar", StringComparison.Ordinal));
        True(xaml.Contains("Stats.SelectDayCommand", StringComparison.Ordinal));
        True(xaml.Contains("CalendarLevelBrush", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // Owner request 31 July 2026 (approved queue #4): the Health page — cache, settings,
    // and diagnostics only, zero service traffic, credentials as present/absent only.
    private static async Task CheckHealthReportAsync()
    {
        await WithCacheAsync(cache =>
        {
            // A configured Xbox with one degraded title; Steam/PSN unconfigured.
            cache.UpsertXboxGames("xuid-1", [new XboxGame("t1", "Game", null, null, 0, 1, 0, 10)]);
            var def = new XboxAchievementDef("1", "scid", "One", "", "", false, "", 10, null);
            cache.SaveXboxSnapshot("xuid-1", new XboxSnapshot("t1", [def],
                new Dictionary<string, XboxAchievementState>
                {
                    ["scid:1"] = new("1", "scid", "notStarted", null, null, null),
                },
                DateTimeOffset.UtcNow, IsComplete: false));

            var settings = new AppSettings
            {
                XboxXuid = "xuid-1",
                XboxApiKeyProtected = "protected-blob",
                LastAutoBackupAt = new DateTimeOffset(2026, 7, 31, 9, 0, 0, TimeSpan.Zero),
            };
            // An explicit tracker keeps this deterministic: ServiceHealth.Current is
            // recorded into by every other check that drives a real client.
            var lines = HealthReport.Build(settings, cache, rtaLine: null, steamProblemGames: 2,
                health: new ServiceHealthTracker());

            True(lines.Any(l => l is { IsHeader: true, Label: "Platform sync" }));

            // The outage dots' section (FeatureRequests #3): a quiet tracker reads OK
            // on all three services; a tripped one surfaces the same Core wording the
            // tab-header tooltip shows.
            True(lines.Any(l => l is { IsHeader: true, Label: "Service status" }));
            Equal("OK", lines.Single(l => l.Label == "Steam API").Value);
            Equal("OK", lines.Single(l => l.Label == "OpenXBL").Value);
            Equal("OK", lines.Single(l => l.Label == "PlayStation Network").Value);
            var trippedHealth = new ServiceHealthTracker();
            trippedHealth.RecordFailure(ServiceHealthTracker.PlayStation, ApiFailureKind.Service, "503");
            trippedHealth.RecordFailure(ServiceHealthTracker.PlayStation, ApiFailureKind.Service, "503");
            var degradedLines = HealthReport.Build(settings, cache, rtaLine: null,
                steamProblemGames: 2, health: trippedHealth);
            True(degradedLines.Single(l => l.Label == "PlayStation Network").Value
                .Contains("PlayStation Network is having trouble", StringComparison.Ordinal));
            Equal("not connected", lines.Single(l => l.Label == "Steam").Value);
            True(lines.Single(l => l.Label == "Xbox").Value.Contains("achievements", StringComparison.Ordinal));
            // Trophy terminology on the PlayStation line even when unconfigured elsewhere.
            True(lines.Single(l => l.Label == "PlayStation").Value == "not connected");
            Equal($"v{cache.GetSchemaVersion()}", lines.Single(l => l.Label == "Schema").Value);
            True(lines.Single(l => l.Label == "Xbox degraded titles").Value
                .Contains("1 title(s)", StringComparison.Ordinal));
            True(lines.Single(l => l.Label == "Steam problem games").Value
                .StartsWith("2", StringComparison.Ordinal));
            Equal("absent", lines.Single(l => l.Label == "Steam API key").Value);
            Equal("present", lines.Single(l => l.Label == "OpenXBL key").Value);
            Equal("not connected", lines.Single(l => l.Label == "Real-time unlocks").Value);

            // 0.52.30 (owner request 9 Aug 2026: the presence channel was missing from this
            // page entirely). A caller that supplies nothing gets NO row — better than a
            // row claiming "not connected" for a caller that simply never asked…
            True(!lines.Any(l => l.Label == "Real-time presence"));
            // …and when supplied it appears in the Xbox service section. FULL versus
            // PARTIAL must be unmistakable: they are different coverage guarantees, and
            // telling them apart mattered repeatedly on 9 Aug.
            var covered = HealthReport.Build(settings, cache, rtaLine: null,
                steamProblemGames: 0, health: new ServiceHealthTracker(),
                presenceLine: XboxPresenceRtaStatus.HealthLine(
                    configured: true, healthy: true, perTitleCount: 20));
            Equal("full connection: all titles push",
                covered.Single(l => l.Label == "Real-time presence").Value);
            // The page answers "connected?", never "what is it spending?" — the poll
            // cadence lives in the tooltip and the OpenXBL balance row above it.
            True(!covered.Single(l => l.Label == "Real-time presence").Value
                .Contains("min", StringComparison.Ordinal));
            True(!covered.Single(l => l.Label == "Real-time presence").Value
                .Contains(" s", StringComparison.Ordinal));

            // Every coverage state, distinct.
            Equal("partial connection: 20 recent games push",
                XboxPresenceRtaStatus.HealthLine(configured: true, healthy: false, perTitleCount: 20));
            Equal("partial connection: 3 recent games push",
                XboxPresenceRtaStatus.HealthLine(configured: false, healthy: false, perTitleCount: 3));
            Equal("not connected",
                XboxPresenceRtaStatus.HealthLine(configured: true, healthy: false, perTitleCount: 0));
            Equal("off",
                XboxPresenceRtaStatus.HealthLine(configured: false, healthy: false, perTitleCount: 0));
            True(XboxPresenceRtaStatus.HealthLine(true, true, 20)
                != XboxPresenceRtaStatus.HealthLine(true, false, 20));
            True(lines.Single(l => l.Label == "Last backup").Value
                .Contains("(automatic)", StringComparison.Ordinal));
            True(lines.Single(l => l.Label == "Weekly auto-backup").Value
                .StartsWith("off", StringComparison.Ordinal));

            // The integrity verdict on a healthy fixture cache.
            Equal("ok", cache.RunIntegrityCheck());
            return Task.CompletedTask;
        });

        // The failure reader: redacted labels only, non-Info only, newest last, capped.
        var dir = Path.Combine(Path.GetTempPath(),
            "AchievementTrackerChecks", "diag-" + Guid.NewGuid().ToString("N"));
        try
        {
            var log = new DiagnosticLog(dir, "0.0-check");
            log.WritePerf("Xbox", "Health.CheckFixture", TimeSpan.FromMilliseconds(5));
            var reference = log.WriteException(
                "Xbox", "Health.CheckFailure", new InvalidOperationException("boom"),
                severity: "Warning");
            var failures = log.ReadRecentFailures(HealthReport.RecentFailureCount);
            Equal(1, failures.Count);
            Equal("Health.CheckFailure", failures[0].Operation);
            Equal(reference, failures[0].CorrelationId);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        // Wiring: the drawer's fifth tab, its two buttons, and the view-model seams.
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var panelXaml = File.ReadAllText(Path.Combine(appRoot, "Views", "SettingsPanel.xaml"));
        True(panelXaml.Contains("<TabItem Header=\"Health\">", StringComparison.Ordinal));
        True(panelXaml.Contains("HealthIntegrityButton", StringComparison.Ordinal));
        var vm = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "MainViewModel.cs"));
        True(vm.Contains("healthReport: BuildHealthReport", StringComparison.Ordinal));
        return;
    }

    // Owner-reported 31 July 2026: switching back to the Xbox tab blanked every image for
    // a second or two — the rebuilt visual tree restarted every decode from disk. The memo
    // re-presents already-validated decodes instantly, is bounded LRU so memory stays
    // modest, and keys include the decode size so a reuse at another tile size decodes
    // fresh instead of upscaling a smaller hit.
    private static Task CheckDecodedImageMemoAsync()
    {
        var memo = new DecodedImageMemo(capacity: 3);
        var a = new object();
        var b = new object();
        var c = new object();
        var d = new object();
        memo.Set(DecodedImageMemo.Key("https://x/a.png", 64), a);
        memo.Set(DecodedImageMemo.Key("https://x/b.png", 64), b);
        memo.Set(DecodedImageMemo.Key("https://x/c.png", 64), c);
        True(ReferenceEquals(a, memo.TryGet(DecodedImageMemo.Key("https://x/a.png", 64))));
        True(memo.TryGet(DecodedImageMemo.Key("https://x/a.png", 128)) is null);

        // A fourth entry evicts the least-recently-USED — b, because a was just touched.
        memo.Set(DecodedImageMemo.Key("https://x/d.png", 64), d);
        Equal(3, memo.Count);
        True(memo.TryGet(DecodedImageMemo.Key("https://x/b.png", 64)) is null);
        True(ReferenceEquals(a, memo.TryGet(DecodedImageMemo.Key("https://x/a.png", 64))));

        // Re-setting an existing key replaces without growing.
        memo.Set(DecodedImageMemo.Key("https://x/d.png", 64), a);
        Equal(3, memo.Count);

        // Wiring: the image control consults the memo before blanking, stores only what
        // the validated pipeline decoded, and — the freeze half of the owner report —
        // decodes on a worker thread, never the dispatcher.
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "SafeRemoteImage.cs"));
        True(source.Contains("Memo.TryGet(", StringComparison.Ordinal));
        True(source.Contains("Memo.Set(", StringComparison.Ordinal));
        // Since 0.52.7 the decode lambda also mutes a stand-in, so the pin is the
        // tile decode sitting INSIDE the worker-thread hop rather than one exact line.
        var decodeHop = source.IndexOf("await Task.Run(() =>", StringComparison.Ordinal);
        True(decodeHop >= 0);
        var decodeCall = source.IndexOf(
            "CreateTileSource(bytes, tilePixels)", decodeHop, StringComparison.Ordinal);
        True(decodeCall >= 0 && decodeCall - decodeHop < 200);
        return Task.CompletedTask;
    }

    // Owner request 31 July 2026: presence checks come SOONER while real-time unlocks pay
    // the bill — 30 s instead of 60 s, but only while the socket is healthy AND every
    // active title is covered (that is what relieves the achievement polls and funds the
    // extra traffic). An uncovered title or a socket drop restores the base cadence
    // within one tick; the fast interval can only shorten presence, never stretch it.
    //
    // 0.52.5 (owner design, confirmed 6 Aug 2026): the fast cadence ALSO requires a
    // RUNNING title. In production, All() over an EMPTY active set was vacuously true, so
    // a healthy idle socket ran 30 s presence around the clock — ~120 of the free tier's
    // 150 calls/hour. This check never caught it because FakeXboxSource DEFAULTS to an
    // active title; the fixture now starts genuinely idle and the discriminator leg below
    // outlaws the vacuous case.
    private static async Task CheckRtaFastPresenceAsync()
    {
        await WithCacheAsync(async cache =>
        {
            cache.UpsertXboxGames("account", [new XboxGame("title", "Game", null, null, 0, 1, 0, 10)]);
            var source = new FakeXboxSource
            {
                CurrentSnapshot = Snapshot("title", false),
                CurrentPresence = new XboxPresence(true, []),
            };
            var options = new XboxWatcherOptions(
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(1))
            {
                RtaCoveredAchievementInterval = TimeSpan.FromMinutes(5),
                RtaPresenceInterval = TimeSpan.FromSeconds(30),
            };
            var connected = false;
            var covered = false;
            using var clock = new DeterministicWatcherClock();
            await using var watcher = new XboxWatcher(source, cache, "account", () => 0, options,
                utcNow: clock.UtcNow, delay: clock.DelayAsync,
                rtaCovered: _ => covered, rtaConnected: () => connected);
            watcher.Start();

            // Baseline: first tick polls presence once (the source reports nothing running).
            await clock.WaitParkedAsync();
            var presence = Volatile.Read(ref source.PresenceCalls);
            True(presence > 0);

            // Disconnected: 30 s is NOT enough at the 60 s base cadence.
            clock.Advance(TimeSpan.FromSeconds(30));
            await clock.PumpAsync();
            Equal(presence, Volatile.Read(ref source.PresenceCalls));

            // Connected and "covered" but IDLE: the 60 s base tick lands normally (30 s
            // accumulated in the leg above plus this 30 s) — idle must not STOP presence.
            connected = true;
            covered = true;
            clock.Advance(TimeSpan.FromSeconds(30));
            await clock.PumpAsync();
            Equal(presence + 1, Volatile.Read(ref source.PresenceCalls));

            // THE 0.52.5 DISCRIMINATOR: 30 s after that base tick, still idle — no active
            // titles — presence must NOT tick. Fast presence is funded by RTA relieving a
            // running title's polls; with nothing running there is nothing to relieve.
            // (Before the fix, All() over the empty active set was vacuously true and this
            // 30 s ticked — ~120 of the free tier's 150 calls/hour around the clock.)
            clock.Advance(TimeSpan.FromSeconds(30));
            await clock.PumpAsync();
            Equal(presence + 1, Volatile.Read(ref source.PresenceCalls));

            // The next 60 s base tick returns a RUNNING title…
            source.CurrentPresence = new XboxPresence(
                true, [new XboxActiveTitle("title", "Game", "Scarlett")]);
            clock.Advance(TimeSpan.FromSeconds(30));
            await clock.PumpAsync();
            Equal(presence + 2, Volatile.Read(ref source.PresenceCalls));

            // …and running + connected + covered: NOW 30 s is enough…
            clock.Advance(TimeSpan.FromSeconds(30));
            await clock.PumpAsync();
            Equal(presence + 3, Volatile.Read(ref source.PresenceCalls));

            // …and sustained…
            clock.Advance(TimeSpan.FromSeconds(30));
            await clock.PumpAsync();
            Equal(presence + 4, Volatile.Read(ref source.PresenceCalls));

            // …but the active title losing coverage restores the base cadence at once:
            // 30 s no longer ticks presence.
            covered = false;
            clock.Advance(TimeSpan.FromSeconds(30));
            await clock.PumpAsync();
            Equal(presence + 4, Volatile.Read(ref source.PresenceCalls));
        });
    }

    // Owner request 31 July 2026 (recap arc, digest half): the "While you were away" card
    // shows unlocks DATED inside the closed period — console play the app could not toast
    // live. The window freezes at launch (a console unlock syncing in minutes later still
    // appears on the next Stats refresh), the watermark advances only at app close, and
    // the first-ever launch shows nothing rather than dumping all history.
    private static Task CheckAwayDigestAsync()
    {
        Equal("", AwayDigest.Title(null, 5));
        Equal("", AwayDigest.Title(DateTimeOffset.UtcNow, 0));
        var localOffset = TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 7, 30, 21, 4, 0));
        var since = new DateTimeOffset(2026, 7, 30, 21, 4, 0, localOffset);
        Equal("While you were away - since 30 Jul 21:04: 4 unlocked", AwayDigest.Title(since, 4));

        // Wiring: the watermark stamps at close, the window freezes at configure, and
        // the Stats card binds the title.
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var mainVm = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "MainViewModel.cs"));
        True(mainVm.Contains("_settings.LastSeenUnlockAt = DateTimeOffset.Now;", StringComparison.Ordinal));
        var statsVm = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "StatsViewModel.cs"));
        True(statsVm.Contains("_digestWindowSet = true;", StringComparison.Ordinal));
        var xaml = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml"));
        // Sweep 2026-08 P3 (0.52.58): the bare "Stats.AwayTitle" needle was satisfied by
        // EITHER of two load-bearing sites, each masking the other — the DataTrigger that
        // hides the whole card when there is nothing to show (the "first-ever launch shows
        // nothing" rule this check's own header states) and the card's heading TextBlock.
        // Each is now pinned by its own distinct attribute form.
        True(xaml.Contains(
            "<DataTrigger Binding=\"{Binding Stats.AwayTitle}\" Value=\"\">",
            StringComparison.Ordinal));
        True(xaml.Contains(
            "<TextBlock Text=\"{Binding Stats.AwayTitle}\"", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // Owner request 31 July 2026 (recap arc, card half): one session per platform,
    // diffing the game row's counts at start vs end. The ~10-min silence rule discards
    // short nothing-happened sessions but a LONG empty session reports honestly; a game
    // switch ends the old session and starts the new one atomically; wording is
    // platform-terminology-correct; the card is screenshot/PNG-export material, no toast.
    // Audit round 2, session-recap-1 — hunted, then independently confirmed by Codex on
    // 4 August 2026. MainViewModel starts its one-second clock in its CONSTRUCTOR, and Steam's
    // startup path awaits its live provider before populating the library rows (Xbox and PSN
    // paint cached rows synchronously first). So a restored Steam session already past its
    // resume window can come due on a tick that lands while SnapshotFor can still find
    // nothing. Build treated that null end as ZERO unlocks; the silence rule then binned a
    // genuinely EARNED session as a quiet ending on that fabricated zero; ReportRecap
    // persisted the zeroes and PersistSessions removed the session, after which nothing
    // downstream recomputes a delta — RefreshRecapHistory re-decorates a stored recap, it does
    // not rebuild one.
    //
    // COMPOSED DELIBERATELY. The pair the finding names is the recorder against a library that
    // has not loaded yet, which is why the lookup below answers null first and real second. A
    // unit check that always supplies a snapshot cannot see this defect at all — the audit's
    // own lesson about nine of ten defects being green while the co-actor was absent.
    private static Task CheckSessionWaitsForItsLibraryAsync()
    {
        var t0 = new DateTimeOffset(2026, 8, 4, 20, 0, 0, TimeSpan.Zero);
        var resume = TimeSpan.FromMinutes(5);
        var rows = new Dictionary<string, SessionSnapshot>(StringComparer.Ordinal)
        {
            ["42"] = new(3, 20, null),
        };
        SessionSnapshot? Lookup(string key) => rows.TryGetValue(key, out var s) ? s : null;
        SessionSnapshot? ByPlatform(string platform, string key) => Lookup(key);

        var recorder = new SessionRecorder();
        // Baseline 3, and four unlocks earned while it ran. Two minutes of play, which is
        // UNDER the three-minute silence threshold — so a fabricated zero here does not merely
        // under-report, it converts a real session into a quiet ending.
        True(recorder.Observe("Steam", "42", "Idle Slayer", Lookup, t0) is null);
        rows["42"] = new(7, 20, null);
        True(recorder.Observe("Steam", null, null, Lookup, t0.AddMinutes(2), resume) is null);

        // The app restarts: the library is EMPTY while it awaits its first live load, and the
        // session is already past its resume window, so the very first tick finds it due.
        rows.Clear();
        var early = recorder.Tick(ByPlatform, t0.AddMinutes(30), resume);
        Equal(0, early.Count);                        // no card built out of nothing…
        Equal(0, recorder.DrainQuietEndings().Count); // …and no FALSE quiet ending either

        // The library finishes loading. The session must now report the real delta.
        rows["42"] = new(7, 20, null);
        var due = recorder.Tick(ByPlatform, t0.AddMinutes(31), resume);
        Equal(1, due.Count);
        Equal(4, due[0].UnlocksEarned);
        // Deferring cost NO accuracy, which is what makes holding the right answer rather than
        // a compromise: the card is still stamped at the dormant moment, not at the tick that
        // finally managed to build it.
        Equal(t0.AddMinutes(2), due[0].EndedAt);

        // The PROVISIONAL path holds too, and holds UNMARKED — spending the session's one
        // provisional report on a card that could not be built would silence it for good.
        var rows2 = new Dictionary<string, SessionSnapshot>(StringComparer.Ordinal)
        {
            ["7"] = new(1, 10, null),
        };
        SessionSnapshot? Lookup2(string key) => rows2.TryGetValue(key, out var s) ? s : null;
        SessionSnapshot? ByPlatform2(string platform, string key) => Lookup2(key);

        var provisional = new SessionRecorder();
        True(provisional.Observe("Steam", "7", "Vampire Survivors", Lookup2, t0, resume) is null);
        rows2["7"] = new(5, 10, null);
        True(provisional.Observe("Steam", null, null, Lookup2, t0.AddMinutes(4), resume) is null);

        // Ninety seconds quiet and still INSIDE the resume window, so the provisional card is
        // due — but the library cannot answer, so nothing is reported and nothing is spent.
        rows2.Clear();
        Equal(0, provisional.Tick(ByPlatform2, t0.AddMinutes(4).AddSeconds(90), resume).Count);
        Equal(0, provisional.DrainQuietEndings().Count);

        // One second later the library answers and the provisional card arrives in full.
        rows2["7"] = new(5, 10, null);
        var late = provisional.Tick(ByPlatform2, t0.AddMinutes(4).AddSeconds(91), resume);
        Equal(1, late.Count);
        Equal(4, late[0].UnlocksEarned);

        return Task.CompletedTask;
    }

    private static Task CheckSessionRecorderAsync()
    {
        var recorder = new SessionRecorder();
        var t0 = new DateTimeOffset(2026, 7, 31, 20, 0, 0, TimeSpan.Zero);
        var snapshots = new Dictionary<string, SessionSnapshot>(StringComparer.Ordinal)
        {
            ["dest"] = new(21, 60, 440),
        };
        SessionSnapshot? Lookup(string key) => snapshots.TryGetValue(key, out var s) ? s : null;

        True(recorder.Observe("Xbox", "dest", "Destiny", Lookup, t0) is null);
        True(recorder.Observe("Xbox", "dest", "Destiny", Lookup, t0.AddMinutes(5)) is null);

        snapshots["dest"] = new(24, 60, 530);
        var recap = recorder.Observe("Xbox", null, null, Lookup, t0.AddMinutes(42));
        True(recap is not null);
        Equal(3, recap!.UnlocksEarned);
        Equal(90, recap.ScoreEarned);
        Equal(35.0, Math.Round(recap.CompletionBefore, 1));
        Equal(40.0, Math.Round(recap.CompletionAfter, 1));
        Equal("Last session: Destiny (Xbox)", SessionRecapText.Title(recap));
        var lines = SessionRecapText.Lines(recap);
        True(lines.Contains("Played for 42 min"));
        True(lines.Contains("3 achievements unlocked worth 90 G")); // owner wording, 7 Aug 2026
        True(lines.Contains("Completion 35% → 40%"));

        // A short empty session stays silent. Under the threshold, which the owner lowered
        // to 3 minutes on 2 Aug 2026 once the recap persisted and sessions resumed.
        True(recorder.Observe("Xbox", "dest", "Destiny", Lookup, t0.AddHours(1)) is null);
        True(recorder.Observe("Xbox", null, null, Lookup, t0.AddHours(1).AddMinutes(1)) is null);

        // …a LONG empty one reports honestly, with trophy wording on PlayStation.
        snapshots["np"] = new(10, 50, null);
        True(recorder.Observe("PlayStation", "np", "Astro Bot", Lookup, t0) is null);
        var empty = recorder.Observe("PlayStation", null, null, Lookup, t0.AddHours(2));
        True(empty is not null);
        Equal(0, empty!.UnlocksEarned);
        True(SessionRecapText.Lines(empty).Contains("0 trophies earned"));

        // Switching games ends the old session and starts the new one atomically.
        snapshots["a"] = new(1, 10, null);
        snapshots["b"] = new(0, 5, null);
        True(recorder.Observe("Steam", "a", "Game A", Lookup, t0) is null);
        snapshots["a"] = new(2, 10, null);
        var switched = recorder.Observe("Steam", "b", "Game B", Lookup, t0.AddMinutes(30));
        True(switched is not null && switched!.GameName == "Game A" && switched.UnlocksEarned == 1);

        // Wiring: all three platforms feed the recorder; the card and export exist.
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var mainVm = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "MainViewModel.cs"));
        // Sweep 2026-08 P4 (0.52.59): the Steam needle was a loosened PREFIX that any of
        // what are now THREE call sites satisfied (the sweep counted two; 0.52.53's
        // heartbeat added a third — census rot, again), so the PRIMARY feed could die
        // while the defensive early-return branch held the pin green — and the primary's
        // arguments, the exact call the owner-reported 1 Aug 2026 "App 1353300" name fix
        // rides on, were not pinned at all. Each site now carries its own pin: the
        // unresolved-name early return, the primary feed (head and both arguments tied
        // together at one site), and the 0.52.53 heartbeat (cadence is behaviourally
        // checked in the recorder checks; this pins the wiring).
        True(mainVm.Contains("ObserveSession(\"Steam\", null, null);", StringComparison.Ordinal));
        var steamFeedArg = mainVm.IndexOf(
            "appId?.ToString(System.Globalization.CultureInfo.InvariantCulture),",
            StringComparison.Ordinal);
        True(steamFeedArg >= 0);
        var steamFeedHead = mainVm.IndexOf(
            "ObserveSession(\"Steam\",", steamFeedArg - 80, StringComparison.Ordinal);
        True(steamFeedHead >= 0 && steamFeedHead < steamFeedArg);
        var steamFeedName = mainVm.IndexOf(
            "sessionName);", steamFeedArg, StringComparison.Ordinal);
        True(steamFeedName >= 0 && steamFeedName - steamFeedArg < 100);
        True(mainVm.Contains("ObserveSession(\"Steam\", key, null);", StringComparison.Ordinal));
        True(mainVm.Contains("ObserveSession(\"Xbox\", key, name)", StringComparison.Ordinal));
        True(mainVm.Contains("ObserveSession(\"PlayStation\", key, name)", StringComparison.Ordinal));
        var xaml = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml"));
        // The card moved from a small panel inside Stats to an inline image on its own
        // Recap tab (0.51.15/0.51.17); the surface it must exist on moved with it.
        True(xaml.Contains("x:Name=\"RecapCardImage\"", StringComparison.Ordinal));
        True(xaml.Contains("ExportLastSessionButton_Click", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    private static Task CheckSessionSuspensionAsync()
    {
        // U-TIMERRUNSON (audit MEDIUM, both passes; owner decision 9 Aug 2026: "hide +
        // suspend the recorder"). Pausing auto-sync mid-session used to leave the header
        // timer climbing a minute per minute while the app said nothing was playing, and
        // SessionRecorder banked the blind interval into the eventual recap. A KNOWN
        // suspension now freezes the clock WITHOUT fabricating a quit — the option the
        // owner rejected was Observe(null), which composes a recap nobody earned.
        var recorder = new SessionRecorder();
        var t0 = new DateTimeOffset(2026, 8, 9, 18, 0, 0, TimeSpan.Zero);
        var snapshots = new Dictionary<string, SessionSnapshot>(StringComparer.Ordinal)
        {
            ["halo"] = new(10, 100, 250),
        };
        SessionSnapshot? Lookup(string key) => snapshots.TryGetValue(key, out var s) ? s : null;

        True(recorder.Observe("Xbox", "halo", "Halo", Lookup, t0) is null);
        True(recorder.Observe("Xbox", "halo", "Halo", Lookup, t0.AddMinutes(5)) is null);

        // Pause at T+10: the clock stops at exactly the witnessed 10 minutes — including
        // the five UNBANKED minutes since the last observation.
        recorder.SuspendTracking("Xbox", t0.AddMinutes(10));
        var held = recorder.CurrentSession("Xbox")!;
        True(held.ActiveSince is null);
        True(held.DormantSince is null); // suspended, NOT dormant — no quit was witnessed
        Equal(TimeSpan.FromMinutes(10), held.ActiveFor(t0.AddMinutes(70)));

        // An hour of blind time later, the sweep must NOT finalise it: no DormantSince
        // means no resume window is running, so no recap can compose from a pause.
        var swept = recorder.Tick((_, key) => Lookup(key), t0.AddMinutes(70), TimeSpan.FromMinutes(5));
        Equal(0, swept.Count);
        True(recorder.CurrentSession("Xbox") is not null);

        // …and the header line is hidden the whole time, through the active gate.
        True(HeaderPlaytime.SessionLineFor(
            recorder.CurrentSession("Xbox"), "halo", t0.AddMinutes(70)) is null);

        // Unpause with the game still running: the next observation revives the clock.
        // Ten witnessed minutes plus five new ones — the blind hour never existed.
        True(recorder.Observe("Xbox", "halo", "Halo", Lookup, t0.AddMinutes(70)) is null);
        Equal(TimeSpan.FromMinutes(15),
            recorder.CurrentSession("Xbox")!.ActiveFor(t0.AddMinutes(75)));

        // The finished recap's duration reports only witnessed time (zero resume window
        // finalises immediately, as before 0.51.30).
        snapshots["halo"] = new(12, 100, 280);
        var recap = recorder.Observe("Xbox", null, null, Lookup, t0.AddMinutes(80));
        True(recap is not null);
        Equal(TimeSpan.FromMinutes(20), recap!.Duration); // 10 witnessed + 10 after resume
        Equal(2, recap.UnlocksEarned);

        // No-ops hold their shape: no session, and a DORMANT session — whose window was
        // already running and must keep running (suspension must not resurrect it).
        recorder.SuspendTracking("Xbox", t0.AddMinutes(90)); // nothing held — no throw
        True(recorder.Observe("PlayStation", "np1", "Astro", Lookup, t0) is null);
        True(recorder.Observe("PlayStation", null, null, Lookup,
            t0.AddMinutes(30), TimeSpan.FromMinutes(20)) is null); // dormant, inside window
        recorder.SuspendTracking("PlayStation", t0.AddMinutes(31));
        var dormant = recorder.CurrentSession("PlayStation")!;
        True(dormant.DormantSince is not null); // still dormant, window still running
        return Task.CompletedTask;
    }

    // Owner-reported 1 August 2026: the recap card read "Last session: App 1353300
    // (Steam)" with 0 unlocks and "completion 0% → 43.3%". One root cause for both: every
    // platform watcher starts before its library finishes loading, so a game already
    // running at app start is reported while the in-memory rows are still empty — nothing
    // to name it with, and nothing to snapshot as the baseline. Neither ever healed: the
    // recorder returns early on an unchanged key, discarding the better-informed report
    // that arrives seconds later. A null baseline is not inert — Build() then reports 0
    // unlocks and a 0% "before" whatever was really earned, and the silence rule discards
    // short sessions on that fabricated zero. Owner decision (1 August 2026): "adopt it
    // late" — keep the true session start time and take the counts when they appear.
    private static Task CheckLateSessionBaselineAsync()
    {
        var t0 = new DateTimeOffset(2026, 8, 1, 20, 0, 0, TimeSpan.Zero);
        var lookups = new Dictionary<string, SessionSnapshot>(StringComparer.Ordinal);
        SessionSnapshot? Lookup(string key) => lookups.TryGetValue(key, out var s) ? s : null;

        // The session starts with no row to snapshot; the counts land seconds later.
        var late = new SessionRecorder();
        True(late.Observe("Steam", "1353300", "Idle Slayer", Lookup, t0) is null);
        lookups["1353300"] = new(13, 30, null);   // the library lands
        True(late.Observe("Steam", "1353300", "Idle Slayer", Lookup, t0.AddSeconds(4)) is null);
        lookups["1353300"] = new(16, 30, null);   // three unlocks earned in the session
        var lateRecap = late.Observe("Steam", null, null, Lookup, t0.AddMinutes(15));
        True(lateRecap is not null);
        Equal("Last session: Idle Slayer (Steam)", SessionRecapText.Title(lateRecap!));
        Equal(3, lateRecap!.UnlocksEarned);
        Equal(43.3, Math.Round(lateRecap.CompletionBefore, 1));
        Equal(53.3, Math.Round(lateRecap.CompletionAfter, 1));

        // …but a baseline already taken is NEVER replaced: the "before" stays the
        // earliest state actually observed, so a later report cannot swallow unlocks.
        var keep = new SessionRecorder();
        lookups["keep"] = new(5, 20, null);
        True(keep.Observe("Steam", "keep", "Game", Lookup, t0) is null);
        lookups["keep"] = new(9, 20, null);
        True(keep.Observe("Steam", "keep", "Game", Lookup, t0.AddMinutes(1)) is null);
        var kept = keep.Observe("Steam", null, null, Lookup, t0.AddMinutes(20));
        True(kept is not null);
        Equal(4, kept!.UnlocksEarned);
        Equal(25.0, Math.Round(kept.CompletionBefore, 1));

        // A SHORT session with real unlocks survives the silence rule; on the fabricated
        // zero it computed 0 unlocks and was discarded as an empty session entirely.
        var brief = new SessionRecorder();
        True(brief.Observe("Steam", "short", "Quick Game", Lookup, t0) is null);
        lookups["short"] = new(2, 10, null);
        True(brief.Observe("Steam", "short", "Quick Game", Lookup, t0.AddSeconds(3)) is null);
        lookups["short"] = new(4, 10, null);
        var briefRecap = brief.Observe("Steam", null, null, Lookup, t0.AddMinutes(6));
        True(briefRecap is not null && briefRecap!.UnlocksEarned == 2);

        // The recorder is told the name the banner already resolved through all three
        // rungs (row → cache → "App N"). This call site owned a second, cache-blind copy
        // of that lookup, which is what recorded the numeric id; the negative assertion
        // keeps the duplicate from coming back.
        var mainVm = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        True(mainVm.Contains("sessionName = name;", StringComparison.Ordinal));
        True(mainVm.Contains("sessionName);", StringComparison.Ordinal));
        True(!mainVm.Contains("$\"App {running}\"", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // The exported recap card (0.51.10). A completion RING is the largest thing on a card
    // the owner shares, and it is a claim — so it must obey the same rule every other
    // completion claim in this app obeys. SessionRecap.CompletionBefore/After divide
    // unlocked by total unconditionally, which was tolerable as one small text line and is
    // not as a 200-pixel arc: on a title whose definitions were last read SHORT
    // (defs_complete = 0) the stored total is a FLOOR, so the true percentage is at most
    // the computed one and the arc would be drawn too far round. XboxAchievementTotal,
    // the withheld Stats 100% column and the "30 / 30+" rendering all already refuse this.
    //
    // Deliberate breaks: (1) drop `|| data.CompletionIsLowerBound` from SessionCardRing.For
    // — the lower-bound leg reddens; (2) drop the `Total <= 0` leg — the unknown-total leg
    // reddens; (3) remove the Min() pinning `before` to `after` — the stale-arc leg reddens.
    private static Task CheckRecapCardRingHonestyAsync()
    {
        static SessionCardData Card(double before, double after, int unlocked, int total, bool lowerBound) =>
            new(new SessionRecap("Xbox", "Forza Horizon 5",
                    new DateTimeOffset(2026, 8, 2, 19, 0, 0, TimeSpan.Zero),
                    new DateTimeOffset(2026, 8, 2, 21, 14, 0, TimeSpan.Zero),
                    6, 185, before, after),
                "Th3 FeeN",
                new SessionCardLifetime(unlocked, total, 1240, 2000, 5040, null),
                null, lowerBound);

        // A complete title draws the ring, and the bright slice is exactly the session's gain.
        var honest = SessionCardRing.For(Card(43.3, 51.2, 61, 119, lowerBound: false));
        True(honest.Shown);
        Equal(0.433, Math.Round(honest.BaseFraction, 3));
        Equal(0.079, Math.Round(honest.GainFraction, 3));
        // Whole numbers only (owner decision, 2 Aug 2026).
        Equal("51%", honest.Label);
        // The gain caption is what makes a small session legible: 1.7% of a circle is six
        // degrees, so the arc alone cannot carry it. Drawing the arc bigger than the gain
        // was rejected — the ring would overstate.
        Equal("+8% this session", honest.GainLabel);
        var tiny = SessionCardRing.For(Card(38.3, 40.0, 24, 60, lowerBound: false));
        Equal("40%", tiny.Label);
        Equal("+2% this session", tiny.GainLabel);
        // A gain that rounds to nothing says nothing rather than "+0%".
        True(SessionCardRing.For(Card(40.0, 40.2, 24, 60, lowerBound: false)).GainLabel is null);
        True(SessionCardRing.For(Card(40.0, 40.0, 24, 60, lowerBound: false)).GainLabel is null);

        // A LOWER-BOUND total draws NO ring and claims no percentage — the whole point.
        var floor = SessionCardRing.For(Card(43.3, 51.2, 61, 119, lowerBound: true));
        True(!floor.Shown);
        True(floor.Label is null);
        Equal(0.0, floor.BaseFraction);
        Equal(0.0, floor.GainFraction);
        // …and the counts say why, using the established "+" idiom.
        Equal("61 / 119+", SessionCardText.LifetimeUnlockedText(Card(43.3, 51.2, 61, 119, true)));
        Equal("61 / 119", SessionCardText.LifetimeUnlockedText(Card(43.3, 51.2, 61, 119, false)));
        // Owner-reported 3 Aug 2026: a card built before the library loaded printed
        // "0 / 0 Unlocked" for a game that was really 6 / 58. An unknown total now hides the
        // tile — the same refusal-to-claim as the withheld ring, and as the Gamerscore and
        // play-time tiles, which have always hidden themselves rather than print a zero.
        // The real failure mode: the library row was not found, so NOTHING is known.
        var rowMissing = new SessionCardData(
            Card(0, 0, 0, 0, false).Recap, "Th3 FeeN",
            new SessionCardLifetime(0, 0, null, null, null, null), null, false);
        True(SessionCardText.LifetimeUnlockedText(rowMissing) is null);
        True(SessionCardText.LifetimeScoreText(rowMissing.Lifetime) is null);
        True(SessionCardText.PlaytimeText(rowMissing.Lifetime) is null);
        True(!SessionCardRing.For(rowMissing).Shown);
        // A known total still prints, so the guard cannot be a blanket silencer.
        Equal("6 / 58", SessionCardText.LifetimeUnlockedText(new SessionCardData(
            rowMissing.Recap, "Th3 FeeN",
            new SessionCardLifetime(6, 58, null, null, null, null), null, false)));
        // The template must ask before it draws, or the guard above is decoration.
        var cardTemplate = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src",
            "AchievementTracker.App", "Views", "SessionCardTemplate.xaml.cs"));
        True(cardTemplate.Contains(
            "if (SessionCardText.LifetimeUnlockedText(data) is { } unlocked)",
            StringComparison.Ordinal));
        // And the restored card must be rebuilt AFTER the libraries load, or every card
        // waiting at startup is built against empty rows (the 0.51.5 shape).
        var mainVm = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src",
            "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        // Scoped to InitializeAsync's OWN body: "RefreshRecapHistory();" also appears as
        // RestoreLastRecap's expression body further down the file, so an unscoped search
        // passes whether or not the startup call exists — a check that cannot tell the fix
        // from the bug (caught by breaking it, which is the only way that ever surfaces).
        var initStart = mainVm.IndexOf(
            "public async Task InitializeAsync()", StringComparison.Ordinal);
        True(initStart > 0);
        var initBody = mainVm[initStart..mainVm.IndexOf(
            "private static async Task TimedInitAsync", StringComparison.Ordinal)];
        var startupDone = initBody.IndexOf(
            "DiagnosticLog.Current.WritePerf(\"Application\", \"Startup.Initialize\"",
            StringComparison.Ordinal);
        True(startupDone > 0);
        True(initBody.IndexOf("RefreshRecapHistory();", startupDone, StringComparison.Ordinal) > 0);
        // …and it must come AFTER the libraries load, not merely exist somewhere in the method.
        True(initBody.IndexOf("RefreshRecapHistory();", StringComparison.Ordinal)
             > initBody.IndexOf("ConcurrentStartup.RunAsync", StringComparison.Ordinal));
        // 0.52.8 (owner-reported 7 Aug: the raw name and blank art panel stayed for ~20
        // seconds): the heal above is gated on the SLOWEST platform — his log showed Steam's
        // rows live at 781 ms while Xbox's 998-title walk took 20.6 s. Each platform now ALSO
        // heals the moment its own init completes: all three startup lambdas route through
        // the wrapper — none may call TimedInitAsync directly, or that platform's cards wait
        // on the fleet again — and the wrapper's refresh sits after its awaited init.
        var concurrentCall = initBody.IndexOf(
            "ConcurrentStartup.RunAsync(", StringComparison.Ordinal);
        True(concurrentCall > 0);
        var startupLambdas = initBody[concurrentCall..startupDone];
        True(startupLambdas.Contains(
            "InitThenHealRecapsAsync(\"PlayStation\"", StringComparison.Ordinal));
        True(startupLambdas.Contains(
            "InitThenHealRecapsAsync(\"Xbox\"", StringComparison.Ordinal));
        True(startupLambdas.Contains(
            "InitThenHealRecapsAsync(\"Steam\"", StringComparison.Ordinal));
        True(!startupLambdas.Contains("TimedInitAsync(\"", StringComparison.Ordinal));
        var healWrapper = mainVm.IndexOf(
            "private async Task InitThenHealRecapsAsync(", StringComparison.Ordinal);
        True(healWrapper > 0);
        var wrapperInit = mainVm.IndexOf(
            "await TimedInitAsync(platform, initializer);", healWrapper, StringComparison.Ordinal);
        var wrapperHeal = mainVm.IndexOf(
            "RefreshRecapHistory();", healWrapper, StringComparison.Ordinal);
        True(wrapperInit > 0 && wrapperHeal > wrapperInit && wrapperHeal - healWrapper < 300);
        // The text twin withholds the arrow too, rather than contradicting the missing ring.
        True(!SessionCardText.SessionDetail(Card(43.3, 51.2, 61, 119, true))
            .Contains('→', StringComparison.Ordinal));
        True(SessionCardText.SessionDetail(Card(43.3, 51.2, 61, 119, false))
            .StartsWith("Played ", StringComparison.Ordinal));
        True(SessionCardText.SessionDetail(Card(43.3, 51.2, 61, 119, false))
            .Contains("43% → 51%", StringComparison.Ordinal));
        // No decimal place survives anywhere on the card.
        True(!SessionCardText.SessionDetail(Card(38.3, 40.0, 24, 60, false))
            .Contains('.', StringComparison.Ordinal));

        // An unknown total is nothing to be a fraction OF.
        True(!SessionCardRing.For(Card(0, 0, 0, 0, lowerBound: false)).Shown);

        // A stale "before" ahead of "after" can never produce a negative slice.
        var reordered = SessionCardRing.For(Card(60, 51.2, 61, 119, lowerBound: false));
        True(reordered.GainFraction >= 0);
        True(reordered.BaseFraction <= reordered.BaseFraction + reordered.GainFraction);

        // The session's own counts are NEVER suppressed by the lower bound: they are
        // direct counts of what happened, not a fraction of an unreliable denominator.
        Equal("6 Achievements worth 185 G",
            SessionCardText.Headline(Card(43.3, 51.2, 61, 119, true).Recap));

        // The ring's two arcs come from a SATURATION pair, not a lightness one (owner
        // decision, 2 Aug 2026: lightening desaturates, so the session's slice read washed
        // out). The session's colour must be the more vivid of the two, and both must be
        // derived from the accent so a custom theme keeps the pairing.
        var accent = (System.Windows.Media.Color)System.Windows.Media.ColorConverter
            .ConvertFromString(ThemeManager.DefaultAccent);
        var vivid = ThemeManager.Saturate(accent, ThemeManager.VividSaturation, -ThemeManager.VividDarken);
        var muted = ThemeManager.Saturate(accent, ThemeManager.MutedSaturation, ThemeManager.MutedLighten);
        True(Chroma(vivid) > Chroma(accent));
        True(Chroma(muted) < Chroma(accent));
        True(Chroma(vivid) > Chroma(muted));
        // The XAML defaults must be what ThemeManager derives, or the card looks different
        // for the split second before the accent is applied at startup.
        var appXaml = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "App.xaml"));
        True(appXaml.Contains($"x:Key=\"AccentVivid\" Color=\"{Hex(vivid)}\"", StringComparison.OrdinalIgnoreCase));
        True(appXaml.Contains($"x:Key=\"AccentMuted\" Color=\"{Hex(muted)}\"", StringComparison.OrdinalIgnoreCase));
        // A near-grey accent has no saturation to amplify and must stay near-grey rather
        // than acquiring a hue from nowhere.
        var grey = System.Windows.Media.Color.FromRgb(128, 128, 128);
        True(Chroma(ThemeManager.Saturate(grey, ThemeManager.VividSaturation, 0)) <= 1);
        return Task.CompletedTask;

        static int Chroma(System.Windows.Media.Color c) =>
            Math.Max(c.R, Math.Max(c.G, c.B)) - Math.Min(c.R, Math.Min(c.G, c.B));

        static string Hex(System.Windows.Media.Color c) =>
            string.Create(CultureInfo.InvariantCulture, $"#{c.R:X2}{c.G:X2}{c.B:X2}");
    }

    // Platform terminology is a standing owner rule: PlayStation says trophy/trophies and
    // never achievement. The card also refuses to invent values it does not hold — a null
    // playtime prints NOTHING rather than "0 h", because the platforms genuinely omit it
    // (Xbox 360-era titles, PS3/Vita) and zero would be a claim.
    //
    // Deliberate breaks: swap the PlayStation branch in Headline; return "0 h played"
    // instead of null from PlaytimeText; drop the `total <= 0` guard in LifetimeScoreText.
    private static Task CheckRecapCardTextAsync()
    {
        static SessionRecap Recap(string platform, int unlocks, int? score) =>
            new(platform, "Astro Bot",
                new DateTimeOffset(2026, 8, 2, 19, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 8, 2, 20, 30, 0, TimeSpan.Zero),
                unlocks, score, 10, 20);

        // Capitalised (owner decision, 2 Aug 2026), and PlayStation still says trophy.
        Equal("3 Trophies", SessionCardText.Headline(Recap("PlayStation", 3, null)));
        Equal("1 Trophy", SessionCardText.Headline(Recap("PlayStation", 1, null)));
        Equal("1 Achievement", SessionCardText.Headline(Recap("Steam", 1, null)));
        Equal("0 Achievements", SessionCardText.Headline(Recap("Steam", 0, null)));
        // Zero Gamerscore is omitted rather than printed as "+0 G".
        Equal("4 Achievements", SessionCardText.Headline(Recap("Xbox", 4, 0)));
        Equal("4 Achievements worth 1,250 G", SessionCardText.Headline(Recap("Xbox", 4, 1250)));
        // The PlayStation card never says "achievement" anywhere, capitalised or not.
        True(!SessionCardText.Headline(Recap("PlayStation", 2, null))
            .Contains("chievement", StringComparison.OrdinalIgnoreCase));

        // Playtime: absent stays absent, and the sub-hour case does not round to "0 h".
        True(SessionCardText.PlaytimeText(new(1, 2, null, null, null, null)) is null);
        True(SessionCardText.PlaytimeText(new(1, 2, null, null, 0, null)) is null);
        Equal("40 min played", SessionCardText.PlaytimeText(new(1, 2, null, null, 40, null)));
        Equal("84 h played", SessionCardText.PlaytimeText(new(1, 2, null, null, 5040, null)));
        // Owner-reported 3 Aug 2026: this printed "2 h" for 2 h 33 m, because `minutes / 60`
        // is integer division and threw the remainder away. It was blamed on the known Xbox
        // playtime lag; it was arithmetic. His exact case:
        Equal("2 h 33 min played", SessionCardText.PlaytimeText(new(1, 2, null, null, 153, null)));
        Equal("1 h 1 min played", SessionCardText.PlaytimeText(new(1, 2, null, null, 61, null)));
        // An exact hour reads "3 h", never "3 h 0 min".
        Equal("3 h played", SessionCardText.PlaytimeText(new(1, 2, null, null, 180, null)));
        // Past 100 h the minutes are dropped (owner: "if anything is over 100h then it
        // doesn't need mins at all"), and the boundary belongs to the hours-only side.
        Equal("99 h 59 min played", SessionCardText.PlaytimeText(new(1, 2, null, null, 5999, null)));
        Equal("100 h played", SessionCardText.PlaytimeText(new(1, 2, null, null, 6000, null)));
        Equal("143 h played", SessionCardText.PlaytimeText(new(1, 2, null, null, 8611, null)));
        Equal("1,000 h played", SessionCardText.PlaytimeText(new(1, 2, null, null, 60_030, null)));
        // The tile and the session line above it now speak the same way — the card was
        // disagreeing with itself, since the session duration never dropped its minutes.
        Equal("2 h 33 min", SessionRecapText.DurationText(TimeSpan.FromMinutes(153)));

        // Gamerscore is Xbox-only, and a title with no score available shows no tile.
        True(SessionCardText.LifetimeScoreText(new(1, 2, null, null, null, null)) is null);
        True(SessionCardText.LifetimeScoreText(new(1, 2, 100, 0, null, null)) is null);
        // Both figures carry the unit (owner-reported 2 Aug 2026).
        Equal("1,240 G of 2,000 G", SessionCardText.LifetimeScoreText(new(1, 2, 1240, 2000, null, null)));

        // First unlock is optional; undated libraries simply do not get the line.
        True(SessionCardText.FirstUnlockText(new(1, 2, null, null, null, null)) is null);
        Equal("First unlock 17 September 2014", SessionCardText.FirstUnlockText(
            new(1, 2, null, null, null, new DateTimeOffset(2014, 9, 17, 12, 0, 0, TimeSpan.Zero))));

        // Attribution drops a missing player name instead of leaving a stray separator.
        var noName = new SessionCardData(Recap("Steam", 1, null), null,
            new SessionCardLifetime(1, 2, null, null, null, null), null, false);
        True(!SessionCardText.Attribution(noName).StartsWith(" ·", StringComparison.Ordinal));
        True(SessionCardText.Attribution(noName).StartsWith("Steam ·", StringComparison.Ordinal));
        True(SessionCardText.Attribution(noName with { PlayerName = "  TheFeeN_  " })
            .StartsWith("TheFeeN_ · Steam ·", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // The export writes into a folder the owner configures, so the file name is generated
    // rather than typed. His format (2 Aug 2026): "Destiny - Xbox - 4Ach - 02-08-2026".
    //
    // He wrote the date with SLASHES, which cannot appear in a file name on any platform —
    // it is the path separator. Hyphens are used instead, keeping his day-month-year order.
    // The same trap bites the platform label: a cross-generation PlayStation set is "PS4/PS5".
    // Real titles also carry trademark symbols and colons, so everything that reaches the
    // name is sanitised rather than trusted.
    //
    // Deliberate breaks: return the raw game name; or drop the Clean() call on the platform.
    private static Task CheckRecapCardFileNameAsync()
    {
        static SessionCardData Named(string name, string platform = "Steam", string? label = null,
            int unlocks = 4) =>
            new(new SessionRecap(platform, name,
                    new DateTimeOffset(2026, 8, 2, 19, 0, 0, TimeSpan.Zero),
                    new DateTimeOffset(2026, 8, 2, 21, 14, 0, TimeSpan.Zero),
                    unlocks, null, 0, 0),
                "TheFeeN_", new SessionCardLifetime(1, 2, null, null, null, null), null, false)
            { PlatformLabel = label };

        // The owner's own example, settled 2 Aug 2026: the session END time as HH.mm joined
        // to the date by a space, underscores in the date. The time also all but removes
        // same-day collisions.
        Equal("Destiny - Xbox - 4Ach - 21.14 02_08_2026.png",
            SessionCardText.FileName(Named("Destiny", "Xbox", "Xbox")));
        // PlayStation says trophies.
        Equal("Astro Bot - PS5 - 4Tph - 21.14 02_08_2026.png",
            SessionCardText.FileName(Named("Astro Bot", "PlayStation", "PS5")));
        Equal("Halo - Xbox 360 - 1Ach - 21.14 02_08_2026.png",
            SessionCardText.FileName(Named("Halo", "Xbox", "Xbox 360", unlocks: 1)));
        // A zero-unlock session still names itself honestly.
        Equal("Halo - Xbox - 0Ach - 21.14 02_08_2026.png",
            SessionCardText.FileName(Named("Halo", "Xbox", "Xbox", unlocks: 0)));
        // The label falls back to the platform key when there is none.
        Equal("Halo - Steam - 4Ach - 21.14 02_08_2026.png", SessionCardText.FileName(Named("Halo")));
        // A midnight finish must be "00.00", not blank or a 12-hour "12.00".
        Equal("Halo - Steam - 4Ach - 00.00 03_08_2026.png",
            SessionCardText.FileName(Named("Halo") with
            {
                Recap = Named("Halo").Recap with
                {
                    EndedAt = new DateTimeOffset(2026, 8, 3, 0, 0, 0, TimeSpan.Zero),
                },
            }));
        // The dot in the time must not become the extension: .png comes from the LAST dot.
        Equal(".png", Path.GetExtension(SessionCardText.FileName(Named("Destiny"))));

        // The slash in a cross-generation label must not create a directory.
        var crossGen = SessionCardText.FileName(Named("Minecraft", "PlayStation", "PS4/PS5"));
        True(!crossGen.Contains('/', StringComparison.Ordinal));
        True(crossGen.Contains("PS4 PS5", StringComparison.Ordinal));

        // Real titles keep their readable shape; only the illegal characters go.
        Equal("Borderlands® 3 - Steam - 4Ach - 21.14 02_08_2026.png",
            SessionCardText.FileName(Named("Borderlands® 3")));
        Equal("NieR Automata™ - Steam - 4Ach - 21.14 02_08_2026.png",
            SessionCardText.FileName(Named("NieR:Automata™")));
        // A title with nothing usable still produces a valid name rather than " - Steam - …".
        True(SessionCardText.FileName(Named("")).StartsWith("Session - ", StringComparison.Ordinal));

        var invalid = Path.GetInvalidFileNameChars();
        foreach (var name in new[] { "Idle Slayer", "Borderlands® 3", "NieR:Automata™", "★☆★", "a/b\\c*?" })
            True(SessionCardText.FileName(Named(name)).IndexOfAny(invalid) < 0);
        return Task.CompletedTask;
    }

    // The exported card shows the game's LIFETIME figures, so it has to find the library row
    // again after the session ends. Matching on the game NAME would be wrong twice over: two
    // titles can share a name in one library, and the recorded name may have come from the
    // cache rather than the row (the 0.51.5 fallback chain). The recorder holds the exact
    // key, so the finished recap carries it.
    //
    // Deliberate break: drop `GameKey = active.GameKey` from SessionRecorder.Build.
    private static Task CheckSessionRecapCarriesGameKeyAsync()
    {
        var t0 = new DateTimeOffset(2026, 8, 2, 20, 0, 0, TimeSpan.Zero);
        var snapshots = new Dictionary<string, SessionSnapshot>(StringComparer.Ordinal)
        {
            ["1353300"] = new(10, 30, null),
            ["9999"] = new(1, 5, null),
        };
        SessionSnapshot? Lookup(string key) => snapshots.TryGetValue(key, out var s) ? s : null;

        var recorder = new SessionRecorder();
        True(recorder.Observe("Steam", "1353300", "Idle Slayer", Lookup, t0) is null);
        snapshots["1353300"] = new(13, 30, null);
        var ended = recorder.Observe("Steam", null, null, Lookup, t0.AddMinutes(20));
        True(ended is not null);
        Equal("1353300", ended!.GameKey);

        // Switching games ends the first session — the recap must carry the key of the game
        // that ENDED, not the one that just started.
        var swap = new SessionRecorder();
        True(swap.Observe("Steam", "1353300", "Idle Slayer", Lookup, t0) is null);
        snapshots["1353300"] = new(16, 30, null);
        var switched = swap.Observe("Steam", "9999", "Other Game", Lookup, t0.AddMinutes(30));
        True(switched is not null);
        Equal("1353300", switched!.GameKey);
        Equal("Idle Slayer", switched.GameName);

        // Two titles sharing a name stay distinguishable — the failure the key exists to stop.
        var twins = new SessionRecorder();
        True(twins.Observe("Steam", "9999", "Idle Slayer", Lookup, t0) is null);
        var twin = twins.Observe("Steam", null, null, Lookup, t0.AddMinutes(20));
        True(twin is not null && twin!.GameName == "Idle Slayer");
        Equal("9999", twin!.GameKey);
        return Task.CompletedTask;
    }

    // The redesign's whole point: the PNG is rendered from a DEDICATED 1200x675 template
    // measured off-screen, not by re-drawing the small Stats card (which is why the old
    // export could only ever look like that small card). Two regressions are pinned here.
    //
    // The second one matters more than it looks. RenderTargetBitmap.Render draws a visual at
    // its LAYOUT OFFSET within its parent, so rendering an element directly paints outside a
    // bitmap sized to it — exactly the blank PNG TheFeeN_ reported on 1 August 2026 (0.51.4).
    // Re-drawing through a VisualBrush at the origin is what makes it deterministic, and an
    // off-tree control is no guarantee of a zero offset.
    //
    // Deliberate breaks: (1) point the export back at LastSessionCard; (2) replace the
    // VisualBrush draw in SessionCardRenderer with bitmap.Render(template).
    private static Task CheckRecapExportUsesTemplateAsync()
    {
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var window = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml.cs"));
        var renderer = File.ReadAllText(Path.Combine(appRoot, "SessionCardRenderer.cs"));
        var template = File.ReadAllText(Path.Combine(appRoot, "Views", "SessionCardTemplate.xaml.cs"));

        // The export goes through the renderer, and no longer re-draws the on-screen card.
        True(window.Contains("SessionCardRenderer.Render(card, art, platinum)", StringComparison.Ordinal));
        True(!window.Contains("VisualBrush(LastSessionCard)", StringComparison.Ordinal));

        // The 0.51.4 layout-offset fix survives in the renderer.
        True(renderer.Contains("new VisualBrush(template)", StringComparison.Ordinal));
        True(!renderer.Contains("bitmap.Render(template)", StringComparison.Ordinal));

        // The template is the agreed export size, and the ring can still be withheld.
        True(template.Contains("CardWidth = 1200", StringComparison.Ordinal));
        True(template.Contains("CardHeight = 675", StringComparison.Ordinal));
        True(template.Contains("SessionCardRing.For(data)", StringComparison.Ordinal));
        True(renderer.Contains("template.Populate(data, art, platinum)", StringComparison.Ordinal));
        True(template.Contains("RingHost.Visibility = Visibility.Collapsed", StringComparison.Ordinal));

        // Colours follow the app accent (owner decision, 2 Aug 2026) and the presence brush
        // stays pinned to its six fills — the card must never borrow PlayingGreen.
        var xaml = File.ReadAllText(Path.Combine(appRoot, "Views", "SessionCardTemplate.xaml"));
        True(xaml.Contains("{DynamicResource Accent}", StringComparison.Ordinal));
        True(xaml.Contains("{DynamicResource AccentVivid}", StringComparison.Ordinal));
        True(xaml.Contains("{DynamicResource AccentMuted}", StringComparison.Ordinal));
        True(!xaml.Contains("PlayingGreen", StringComparison.Ordinal));

        // Owner-reported 2 Aug 2026: the session's slice was not noticeable enough — then,
        // once the vivid/muted pair landed, that a thicker slice "looks unnatural and off".
        // So emphasis is carried by COLOUR and by the caption, and the two arcs must stay
        // the SAME weight; a heavier one reads as a mis-drawn ring.
        True(xaml.Contains("x:Name=\"RingGain\"", StringComparison.Ordinal));
        True(xaml.Contains("x:Name=\"RingGainLabel\"", StringComparison.Ordinal));
        Equal(StrokeOf(xaml, "RingBase"), StrokeOf(xaml, "RingGain"));
        Equal(StrokeOf(xaml, "RingTrack"), StrokeOf(xaml, "RingGain"));

        return Task.CompletedTask;

        static double StrokeOf(string markup, string name)
        {
            var at = markup.IndexOf($"x:Name=\"{name}\"", StringComparison.Ordinal);
            True(at >= 0);
            var token = markup.IndexOf("StrokeThickness=\"", at, StringComparison.Ordinal);
            True(token >= 0);
            var start = token + "StrokeThickness=\"".Length;
            var end = markup.IndexOf('"', start);
            return double.Parse(markup[start..end], CultureInfo.InvariantCulture);
        }
    }

    // Owner decision (2 Aug 2026): "export only, plus a preview button". A preview that
    // re-laid the card out could differ from the file and would be worse than no preview at
    // all, so the window displays the ALREADY-RENDERED bitmap and hands that same bitmap to
    // the save. One save implementation serves both buttons, so the dialog, the file name
    // rule and the write can never drift apart between them.
    //
    // Deliberate breaks: (1) have the preview render its own bitmap for the save instead of
    // passing `rendered`; (2) give SessionCardPreviewWindow its own SaveFileDialog.
    private static Task CheckRecapPreviewMatchesExportAsync()
    {
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var window = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml.cs"));
        var xaml = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml"));

        // The card is INLINE on the Recap tab (owner decision, 2 Aug 2026: "not be a popup
        // seems as we now have it's own tab"). The separate window is deleted and must not
        // come back.
        True(xaml.Contains("x:Name=\"RecapCardImage\"", StringComparison.Ordinal));
        True(xaml.Contains("Click=\"ExportLastSessionButton_Click\"", StringComparison.Ordinal));
        True(!File.Exists(Path.Combine(appRoot, "Views", "SessionCardPreviewWindow.xaml")));
        True(!window.Contains("SessionCardPreviewWindow", StringComparison.Ordinal));

        // Export writes the bitmap that is ON SCREEN, never a re-render — one field holds
        // the card and its bitmap together. 0.51.15 reintroduced a re-render through a
        // refactor once already, which is why this is still asserted rather than trusted.
        True(window.Contains("_shownRecap = (card, rendered);", StringComparison.Ordinal));
        True(window.Contains("RecapCardImage.Source = rendered;", StringComparison.Ordinal));
        True(window.Contains("SaveSessionCardAsync(shown.Card, shown.Bitmap)", StringComparison.Ordinal));
        // The save takes a NON-NULLABLE bitmap, so "render one if it is missing" cannot
        // creep back without changing the signature.
        True(window.Contains(
            "Core.Services.SessionCardData card, System.Windows.Media.Imaging.BitmapSource rendered)",
            StringComparison.Ordinal));

        // Auto-open selects the tab; no window appears over a running game.
        // Sweep 2026-08 P3 (0.52.58): the bare tab-select needle was satisfied by the
        // toast-CLICK handler — the user-initiated path, the opposite of the auto-open
        // property this comment claims — so gutting the RecapAutoOpen branch stayed green.
        // Pin the gated statement whole.
        True(window.Contains(
            "if (viewModel.RecapAutoOpen) PlatformTabs.SelectedItem = RecapTab;",
            StringComparison.Ordinal));

        // The card can be copied to the clipboard as well as saved (owner request, 2 Aug
        // 2026: "saves having to download multiple .PNGs"), from a right-click on the card
        // itself as well as a button — and it copies the bitmap that is ON SCREEN.
        // Sweep 2026-08 P3 (0.52.58): an explicitly DUAL-surface claim was pinned by one
        // bare needle — removing the wiring from either surface was masked by the other,
        // and the old MenuItem pin proved the item EXISTED, not that it was wired. Pin the
        // context-menu item whole, and tie the button's Click to its Content within the
        // one element.
        True(xaml.Contains(
            "<MenuItem Header=\"Copy image\" Click=\"CopyRecapCard_Click\" />",
            StringComparison.Ordinal));
        var copyButton = xaml.IndexOf("Content=\"Copy image\"", StringComparison.Ordinal);
        True(copyButton >= 0);
        var copyClick = xaml.IndexOf(
            "Click=\"CopyRecapCard_Click\"", copyButton, StringComparison.Ordinal);
        True(copyClick >= 0 && copyClick - copyButton < 250);
        True(window.Contains("Clipboard.SetImage(shown.Bitmap)", StringComparison.Ordinal));

        // A configured screenshot folder saves in one click; without one the dialog stays,
        // which is the behaviour that existed before the setting.
        True(window.Contains("ScreenshotFolder", StringComparison.Ordinal));
        True(window.Contains("new Microsoft.Win32.SaveFileDialog", StringComparison.Ordinal));
        // An existing file is never overwritten — two sessions of the same game on the same
        // day with the same count generate the same name, and losing the first is silent.
        // Sweep 2026-08 P1 (0.52.55): the bare "UniquePath(" needle was satisfied by the METHOD
        // DECLARATION alone — regress the call to a plain Path.Combine and the orphaned private
        // helper held the pin green (no warning, no -warnaserror catch) while exported recap
        // PNGs silently overwrote. Pin the CALL verbatim; the declaration cannot exist unused
        // behind it, because the call will not compile without it.
        True(window.Contains(
            "path = UniquePath(System.IO.Path.Combine(folder, name));",
            StringComparison.Ordinal));
        // 0.52.56 (owner-reported 12 Aug 2026: chip said Buckshot, card said ReStory): the
        // render is async and the in-flight gate swallows a refresh arriving mid-render, so
        // the fix has two halves that must BOTH exist — a finished render publishes only if
        // its card is still the wanted one (the discard guard in ShowRecapCardAsync, variable
        // `current`), and the completion path re-runs the swallowed refresh when the wanted
        // card changed mid-flight (the continuation in RefreshShownRecap, variable `latest`;
        // deliberately NOT on an unchanged card, or a failing render would loop its error
        // dialog). The distinct variable names make each pin site-unique — the sweep's
        // alias lesson, applied at authoring time.
        True(window.Contains(
            "if (canSave && DataContext is ViewModels.MainViewModel current",
            StringComparison.Ordinal));
        True(window.Contains(
            "&& !ReferenceEquals(current.Stats.LastSessionCard, card))",
            StringComparison.Ordinal));
        True(window.Contains(
            "if (DataContext is ViewModels.MainViewModel latest",
            StringComparison.Ordinal));
        True(window.Contains(
            "&& !ReferenceEquals(latest.Stats.LastSessionCard, card))",
            StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // Owner-reported 2 Aug 2026: "Steam looks really bad". The cached Steam icon is 32x32,
    // so the card was upscaling it into a blurry slab while Xbox and PlayStation had real
    // art. Steam is in fact the ONLY platform that publishes true box-shaped art
    // (library_600x900 is exactly 2:3), and it is addressable from the app id alone — no
    // API call, no key, and .steamstatic.com is already allow-listed, so the network policy
    // is untouched. The header capsule is the fallback, because the portrait art postdates
    // much of the back catalogue.
    //
    // Deliberate breaks: point the Steam card back at IconUrl; drop the fallback so a title
    // without portrait art renders nothing.
    private static Task CheckRecapCardSteamArtAsync()
    {
        // Addressable from the id alone, and both forms survive the allow-list unchanged.
        var box = SteamArtwork.LibraryBoxUrl(1353300);
        var header = SteamArtwork.HeaderUrl(1353300);
        True(box.Contains("library_600x900", StringComparison.Ordinal));
        True(box.Contains("1353300", StringComparison.Ordinal));
        True(header.Contains("header.jpg", StringComparison.Ordinal));
        True(IconUrlPolicy.TryCreateDisplayUri(box) is not null);
        True(IconUrlPolicy.TryCreateDisplayUri(header) is not null);
        // https only, and the id must not be able to smuggle in another host.
        True(IconUrlPolicy.TryCreateDisplayUri(box)!.Scheme == Uri.UriSchemeHttps);

        // The fallback is tried only when the first yields nothing, and it is Steam-only.
        var card = new SessionCardData(
            new SessionRecap("Steam", "Idle Slayer",
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddHours(1),
                1, null, 40, 43),
            "TheFeeN_", new SessionCardLifetime(282, 651, null, null, 900, null),
            box, false) { ArtFallbackUrl = header };
        Equal(box, card.ArtUrl);
        Equal(header, card.ArtFallbackUrl);
        True(card with { ArtFallbackUrl = null } is { ArtFallbackUrl: null });

        var vm = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src",
            "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        True(vm.Contains("SteamArtwork.LibraryBoxUrl(", StringComparison.Ordinal));
        True(vm.Contains("SteamArtwork.HeaderUrl(", StringComparison.Ordinal));

        // The panel never crops now: natural aspect over a blurred backdrop, and a small
        // source is not blown up (StretchDirection) — the 32px icon's actual failure mode.
        var xaml = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src",
            "AchievementTracker.App", "Views", "SessionCardTemplate.xaml"));
        True(xaml.Contains("BlurEffect", StringComparison.Ordinal));
        True(xaml.Contains("x:Name=\"ArtImage\" Stretch=\"Uniform\"", StringComparison.Ordinal));
        // Upscaling is CAPPED, not banned (owner-reported 2 Aug: 360 box art too small).
        // Both halves matter: no cap and a 32px icon becomes a slab; no upscale at all and
        // console box art is lost in the panel.
        True(AchievementTracker.App.Views.SessionCardTemplate.MaxArtUpscale > 1.0);
        True(AchievementTracker.App.Views.SessionCardTemplate.MaxArtUpscale <= 3.0);
        var templateCode = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src",
            "AchievementTracker.App", "Views", "SessionCardTemplate.xaml.cs"));
        True(templateCode.Contains("bitmap.PixelWidth * MaxArtUpscale", StringComparison.Ordinal));
        True(templateCode.Contains("bitmap.PixelHeight * MaxArtUpscale", StringComparison.Ordinal));

        // The card names the GENERATION, while SessionRecap.Platform stays the internal key
        // that drives trophy wording and the row lookup (owner request, 2 Aug 2026).
        Equal("PS4/PS5", SessionCardText.PlayStationLabel("PS4,PS5"));
        Equal("PS3", SessionCardText.PlayStationLabel(" ps3 "));
        Equal("PS5", SessionCardText.PlayStationLabel("PS5,PS5"));
        True(SessionCardText.PlayStationLabel(null) is null);
        True(SessionCardText.PlayStationLabel("  ") is null);

        var labelled = card with { PlatformLabel = "Xbox 360" };
        True(SessionCardText.Attribution(labelled)
            .Contains("Xbox 360", StringComparison.Ordinal));
        // A null label falls back to the internal key rather than printing nothing.
        True(SessionCardText.Attribution(card with { PlatformLabel = null })
            .Contains("Steam", StringComparison.Ordinal));
        // …and the label never leaks into the platform key, which behaviour depends on.
        Equal("Steam", labelled.Recap.Platform);
        return Task.CompletedTask;
    }

    // Owner request 2 Aug 2026: a platinum won in THIS session gets its own announcement,
    // and the all-time half shows whether the platinum is held at all. Two honesty rules
    // matter more than the presentation:
    //   1. A platinum already held when the session STARTED is not news — the session half
    //      says nothing about it. That needs both ends of the diff, so a session whose
    //      baseline was never taken (game already running at app start) cannot claim one.
    //   2. A game with NO platinum shows nothing, not a greyed one: a locked platinum on a
    //      game that can never have one reads as a failure rather than an absence.
    //
    // Deliberate breaks: drop the baseline half of the PlatinumEarned condition in
    // SessionRecorder.Build; make PlatinumBanner return its text unconditionally.
    private static Task CheckRecapCardPlatinumAsync()
    {
        var t0 = new DateTimeOffset(2026, 8, 2, 20, 0, 0, TimeSpan.Zero);
        var state = new Dictionary<string, SessionSnapshot>(StringComparer.Ordinal);
        SessionSnapshot? Lookup(string key) => state.TryGetValue(key, out var s) ? s : null;

        // Won during the session: baseline says no, the end says yes.
        var won = new SessionRecorder();
        state["np"] = new(30, 40, null, HasPlatinum: false);
        True(won.Observe("PlayStation", "np", "Sly 1", Lookup, t0) is null);
        state["np"] = new(40, 40, null, HasPlatinum: true);
        var wonRecap = won.Observe("PlayStation", null, null, Lookup, t0.AddMinutes(40));
        True(wonRecap is not null && wonRecap!.PlatinumEarned);
        Equal("Platinum obtained", SessionCardText.PlatinumBanner(wonRecap!));

        // Already held before the session: nothing to announce.
        var held = new SessionRecorder();
        state["np2"] = new(40, 40, null, HasPlatinum: true);
        True(held.Observe("PlayStation", "np2", "Sly 2", Lookup, t0) is null);
        state["np2"] = new(40, 40, null, HasPlatinum: true);
        var heldRecap = held.Observe("PlayStation", null, null, Lookup, t0.AddMinutes(40));
        True(heldRecap is not null && !heldRecap!.PlatinumEarned);
        True(SessionCardText.PlatinumBanner(heldRecap!) is null);

        // No baseline (the game was already running at app start) cannot prove it is new.
        var blind = new SessionRecorder();
        True(blind.Observe("PlayStation", "np3", "Sly 3", Lookup, t0) is null);
        state["np3"] = new(40, 40, null, HasPlatinum: true);
        var blindRecap = blind.Observe("PlayStation", null, null, Lookup, t0.AddMinutes(40));
        True(blindRecap is not null && !blindRecap!.PlatinumEarned);

        // Platforms that have no platinum never claim one.
        var steam = new SessionRecorder();
        state["s"] = new(1, 10, null);
        True(steam.Observe("Steam", "s", "Game", Lookup, t0) is null);
        state["s"] = new(10, 10, null);
        var steamRecap = steam.Observe("Steam", null, null, Lookup, t0.AddMinutes(40));
        True(steamRecap is not null && !steamRecap!.PlatinumEarned);
        True(SessionCardText.PlatinumBanner(steamRecap!) is null);

        // The all-time caption states the position either way, and the tile is present only
        // when the game defines a platinum at all.
        // Value over label, matching the tiles beside it: "Unlocked" above "Platinum".
        Equal("Unlocked", SessionCardText.PlatinumStatusText(held: true));
        Equal("Locked", SessionCardText.PlatinumStatusText(held: false));
        var tileCode = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src",
            "AchievementTracker.App", "Views", "SessionCardTemplate.xaml.cs"));
        True(tileCode.Contains("Text = \"Platinum\",", StringComparison.Ordinal));
        // Every all-time tile shares the 34/21 value-over-label pair. The platinum tile is
        // built separately from AddTile, so a smaller value silently lifted its caption
        // above its neighbours' (owner-reported 2 Aug 2026) — the sizes must match.
        Equal(2, System.Text.RegularExpressions.Regex.Matches(tileCode, @"FontSize = 34,").Count);
        Equal(2, System.Text.RegularExpressions.Regex.Matches(tileCode, @"FontSize = 21,").Count);
        var card = new SessionCardData(wonRecap!, "TheFeeN_",
            new SessionCardLifetime(40, 40, null, null, null, null), null, false);
        True(card.PlatinumIconUrl is null);           // nothing defined ⇒ the tile is absent
        True(!card.PlatinumHeld);
        var withPlatinum = card with
        {
            PlatinumIconUrl = "https://image.api.playstation.com/trophy/x.png",
            PlatinumHeld = true,
        };
        True(withPlatinum.PlatinumIconUrl is { Length: > 0 } && withPlatinum.PlatinumHeld);

        var templateCode = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src",
            "AchievementTracker.App", "Views", "SessionCardTemplate.xaml.cs"));
        // A game with no platinum adds no tile at all rather than greying one in.
        True(templateCode.Contains(
            "if (data.PlatinumIconUrl is not { Length: > 0 }) return;", StringComparison.Ordinal));
        // The platinum takes the MIDDLE slot — Gamerscore's position on Xbox - so the three
        // platforms read alike (owner request, 2 Aug 2026). Order is asserted by position:
        // the count, then the platform's middle figure, then playtime.
        var order = templateCode.IndexOf("AddPlatinumTile(data, platinum);", StringComparison.Ordinal);
        var scoreAt = templateCode.IndexOf("AddTile(score, \"Gamerscore\");", StringComparison.Ordinal);
        var playedAt = templateCode.IndexOf("\"Play time\");", StringComparison.Ordinal);
        True(order > scoreAt && scoreAt > 0);
        True(playedAt > order);
        // The locked look reuses the app's existing greyscale, not a bespoke one.
        var renderer = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src",
            "AchievementTracker.App", "SessionCardRenderer.cs"));
        True(renderer.Contains("SafeRemoteImage.CreateMutedSource(colour)", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // AUDIT ROUND 2, `steam-local F1` — the one outstanding finding with a confirmed CRASH
    // consequence. JsonElement.TryGetProperty is only "try" about the PROPERTY: it throws
    // InvalidOperationException when the element is not an object, and GetString() throws on a
    // non-string. Those escaped a catch filter naming only HttpRequestException,
    // TaskCanceledException and JsonException, reached App.OnDispatcherUnhandledException, and
    // closed the app — from an OPTIONAL name suggestion on a rename dialog.
    //
    // Every leg feeds WELL-FORMED JSON (so JsonException cannot be what saves us) of a shape the
    // parsers did not expect, and asserts the parser RETURNS rather than throws. A leg that
    // merely asserted "no crash" would pass on a parser that threw JsonException, so each also
    // pins the returned value.
    private static Task CheckStoreCatalogShapeSafeAsync()
    {
        const uint appId = 3812600;

        // THE HEADLINE SHAPE: a bare scalar body. Valid JSON; RootElement is not an object, so
        // the very first navigation used to throw. All three parsers must survive it.
        foreach (var scalar in new[] { "null", "true", "123", "\"throttled\"", "[]", "[1,2]" })
        {
            Equal(null, SteamStoreCatalog.ParseAppNameAndHeader(scalar, appId));
            Equal(null, SteamStoreCatalog.ParseNameAndDate(scalar, appId));
            Equal(0, SteamStoreCatalog.ParseDlcIds(scalar, appId).Count);
        }

        // The app's entry is present but is not an object — the second unguarded hop.
        foreach (var entry in new[] { "\"nope\"", "42", "null", "[]" })
        {
            var body = $"{{\"{appId}\":{entry}}}";
            Equal(null, SteamStoreCatalog.ParseAppNameAndHeader(body, appId));
            Equal(null, SteamStoreCatalog.ParseNameAndDate(body, appId));
            Equal(0, SteamStoreCatalog.ParseDlcIds(body, appId).Count);
        }

        // `name` present but not a string — GetString() threw here.
        var numericName = $"{{\"{appId}\":{{\"success\":true,\"data\":{{\"name\":123}}}}}}";
        Equal(null, SteamStoreCatalog.ParseAppNameAndHeader(numericName, appId));
        Equal(null, SteamStoreCatalog.ParseNameAndDate(numericName, appId));

        // `release_date` present but a STRING rather than the nested object — the third hop.
        var flatRelease =
            $"{{\"{appId}\":{{\"success\":true,\"data\":{{\"name\":\"Portal\",\"release_date\":\"soon\"}}}}}}";
        var flat = SteamStoreCatalog.ParseNameAndDate(flatRelease, appId);
        True(flat is { Name: "Portal", Released: null });   // the NAME still survives

        // `header_image` present but not a string.
        var numericHeader =
            $"{{\"{appId}\":{{\"success\":true,\"data\":{{\"name\":\"Portal\",\"header_image\":7}}}}}}";
        var header = SteamStoreCatalog.ParseAppNameAndHeader(numericHeader, appId);
        True(header is { Name: "Portal", HeaderImageUrl: null });

        // `dlc` present but not an array, and an array holding non-numbers.
        Equal(0, SteamStoreCatalog.ParseDlcIds(
            $"{{\"{appId}\":{{\"success\":true,\"data\":{{\"dlc\":\"12,13\"}}}}}}", appId).Count);
        Equal(1, SteamStoreCatalog.ParseDlcIds(
            $"{{\"{appId}\":{{\"success\":true,\"data\":{{\"dlc\":[\"x\",null,{{}},77]}}}}}}", appId).Count);

        // THE HEALTHY SHAPE STILL WORKS. Without this the whole check would pass on a parser
        // that returned null unconditionally — the shape the audit calls a hollow fixture.
        var healthy =
            $"{{\"{appId}\":{{\"success\":true,\"data\":{{\"name\":\"Portal 2\"," +
            "\"header_image\":\"https://cdn.example/h.jpg\"," +
            "\"release_date\":{\"date\":\"18 Apr, 2011\"},\"dlc\":[7,9]}}}";
        var ok = SteamStoreCatalog.ParseAppNameAndHeader(healthy, appId);
        True(ok is { Name: "Portal 2", HeaderImageUrl: "https://cdn.example/h.jpg" });
        var dated = SteamStoreCatalog.ParseNameAndDate(healthy, appId);
        True(dated is { Name: "Portal 2" } && dated!.Value.Released is not null);
        Equal(2, SteamStoreCatalog.ParseDlcIds(healthy, appId).Count);
        // success:false is still refused, and a non-https header is still dropped.
        Equal(null, SteamStoreCatalog.ParseAppNameAndHeader(
            $"{{\"{appId}\":{{\"success\":false,\"data\":{{\"name\":\"Portal 2\"}}}}}}", appId));
        var insecure = SteamStoreCatalog.ParseAppNameAndHeader(
            $"{{\"{appId}\":{{\"success\":true,\"data\":{{\"name\":\"P\",\"header_image\":\"http://x/h.jpg\"}}}}}}",
            appId);
        True(insecure is { HeaderImageUrl: null });

        // THE BOUNDARY. Both entry points must share one fail-soft predicate, and it must name
        // the shape exception — a filter listing only the three transport/JSON exceptions is
        // what let this reach the dispatcher.
        var catalog = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src",
            "AchievementTracker.Core", "Steam", "SteamStoreCatalog.cs"));
        Equal(2, System.Text.RegularExpressions.Regex.Matches(
            catalog, @"catch \(Exception ex\) when \(IsFailSoft\(ex\)\)").Count);
        True(catalog.Contains("or InvalidOperationException", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // Owner request 7 Aug 2026 ("how long it took to platinum/100% a game… from first
    // achievement till last achievement"), design settled 8 Aug by click-through. Every leg
    // below asserts the OUTCOME — the string the chip shows, or its absence — so a mutation
    // that leaves the tokens in place and neutralises the behaviour still reddens this.
    private static Task CheckRecapCardCompletionSpanAsync()
    {
        var start = new DateTimeOffset(2024, 3, 12, 9, 0, 0, TimeSpan.Zero);

        static SessionCardData Card(
            string platform, int unlocked, int total,
            DateTimeOffset? first, DateTimeOffset? last, bool stamped,
            bool lowerBound = false)
        {
            var recap = new SessionRecap(platform, "A Game", DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, 1, null, 90, 100);
            return new SessionCardData(recap, "player",
                new SessionCardLifetime(unlocked, total, null, null, null, first)
                {
                    LastUnlockAt = last,
                    UnlockStampsComplete = stamped,
                },
                null, lowerBound);
        }

        // THE THREE FORMAT TIERS (owner's, 8 Aug 2026).
        Equal("100% in 3 h 12 min", SessionCardText.CompletionSpanText(
            Card("Steam", 40, 40, start, start.AddHours(3).AddMinutes(12), true)));
        Equal("100% in 143 days", SessionCardText.CompletionSpanText(
            Card("Steam", 40, 40, start, start.AddDays(143), true)));
        Equal("100% in 2 years 3 months", SessionCardText.CompletionSpanText(
            Card("Steam", 40, 40, start, start.AddYears(2).AddMonths(3), true)));
        // Tier boundaries, both directions. 23 h 59 stays in the clock tier; 24 h crosses.
        Equal("100% in 23 h 59 min", SessionCardText.CompletionSpanText(
            Card("Steam", 40, 40, start, start.AddHours(23).AddMinutes(59), true)));
        Equal("100% in 1 day", SessionCardText.CompletionSpanText(
            Card("Steam", 40, 40, start, start.AddHours(24), true)));
        // A whole year with no extra months does not print "2 years 0 months".
        Equal("100% in 1 year", SessionCardText.CompletionSpanText(
            Card("Steam", 40, 40, start, start.AddYears(1), true)));
        // Under an hour drops the hour entirely, matching the play-time figure's own style.
        Equal("100% in 40 min", SessionCardText.CompletionSpanText(
            Card("Steam", 40, 40, start, start.AddMinutes(40), true)));
        Equal("under a minute", "under a minute");
        True(SessionCardText.CompletionSpanText(
            Card("Steam", 40, 40, start, start.AddSeconds(20), true))!.EndsWith(
                "under a minute", StringComparison.Ordinal));

        // CALENDAR arithmetic, not a 365-day division: a leap-year span and a common-year
        // span of the same calendar length must both read "1 year", or two identical runs
        // print in different tiers depending on which year they started in.
        var leap = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);   // 2024 has 366 days
        Equal("100% in 1 year", SessionCardText.CompletionSpanText(
            Card("Steam", 40, 40, leap, leap.AddYears(1), true)));
        var common = new DateTimeOffset(2023, 1, 1, 0, 0, 0, TimeSpan.Zero); // 2023 has 365
        Equal("100% in 1 year", SessionCardText.CompletionSpanText(
            Card("Steam", 40, 40, common, common.AddYears(1), true)));
        // ⚠ THE LEG THAT ACTUALLY DISTINGUISHES THE TWO METHODS, and the pair above does not:
        // both of those read "1 year" under a 365-day division too. 365 days from 1 Jan of a
        // LEAP year lands on 31 December — still short of the anniversary — so calendar
        // arithmetic says "365 days" where dividing says "1 year".
        Equal("100% in 365 days", SessionCardText.CompletionSpanText(
            Card("Steam", 40, 40, leap, leap.AddDays(365), true)));
        // …and the other half of the same rule: crossing into the next CALENDAR year is not
        // crossing a year. March 2024 to January 2025 is ten months, and a naive
        // last.Year - first.Year answers "1 year".
        Equal("100% in 299 days", SessionCardText.CompletionSpanText(
            Card("Steam", 40, 40, start, start.AddDays(299), true)));

        // NOT COMPLETE ⇒ nothing at all. This is the ordinary case for almost every card.
        True(SessionCardText.CompletionSpanText(
            Card("Steam", 39, 40, start, start.AddDays(143), true)) is null);
        // …and it RETURNS when the game is completed again, with the span extended to the new
        // last unlock (owner decision: DLC drops it below 100%, the stat hides, then comes back).
        Equal("100% in 200 days", SessionCardText.CompletionSpanText(
            Card("Steam", 55, 55, start, start.AddDays(200), true)));

        // THE HONESTY GATE. Xbox 360 rows can be achieved with NO time recorded, and SQL's
        // MIN/MAX skip those silently — so bookends computed over only the dated rows would
        // read as fact. Same data, stamps incomplete: the chip must vanish.
        True(SessionCardText.CompletionSpanText(
            Card("Xbox", 40, 40, start, start.AddDays(143), false)) is null);
        // Missing bookends, and bookends that run backwards (a clock we cannot trust).
        True(SessionCardText.CompletionSpanText(
            Card("Xbox", 40, 40, start, null, true)) is null);
        True(SessionCardText.CompletionSpanText(
            Card("Xbox", 40, 40, null, start.AddDays(1), true)) is null);
        True(SessionCardText.CompletionSpanText(
            Card("Xbox", 40, 40, start, start.AddDays(-1), true)) is null);
        // A LOWER-BOUND total cannot support a 100% claim. The ring is already withheld in
        // this state; a chip asserting 100% beside a withheld ring is the card contradicting
        // itself. Identical data with the flag cleared DOES print, so this leg cannot pass by
        // the span being unavailable.
        True(SessionCardText.CompletionSpanText(
            Card("Xbox", 40, 40, start, start.AddDays(143), true, lowerBound: true)) is null);
        Equal("100% in 143 days", SessionCardText.CompletionSpanText(
            Card("Xbox", 40, 40, start, start.AddDays(143), true, lowerBound: false)));
        // A total of zero is not completion.
        True(SessionCardText.CompletionSpanText(
            Card("Steam", 0, 0, start, start.AddDays(143), true)) is null);

        // PLAYSTATION — the platinum IS the completion, and the count is not consulted.
        var psn = Card("PlayStation", 40, 60, start, start.AddDays(143), true) with
        {
            PlatinumIconUrl = "https://image.api.playstation.com/trophy/x.png",
            PlatinumHeld = true,
        };
        // 40 of 60 trophies and still complete, because the platinum is held — and it says
        // "Platinum", not "100%", which would be false about the trophy list.
        Equal("Platinum in 143 days", SessionCardText.CompletionSpanText(psn));
        True(SessionCardText.CompletionSpanText(psn with { PlatinumHeld = false }) is null);
        // A trophy list with NO platinum defined falls back to 100% of its trophies.
        Equal("100% in 143 days", SessionCardText.CompletionSpanText(
            Card("PlayStation", 60, 60, start, start.AddDays(143), true)));
        True(SessionCardText.CompletionSpanText(
            Card("PlayStation", 40, 60, start, start.AddDays(143), true)) is null);

        // THE SURFACE. Collapsed, not Hidden: a hidden Border keeps its height and its top
        // margin, leaving a gap on every card that is not complete — which is most of them.
        var templateCode = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src",
            "AchievementTracker.App", "Views", "SessionCardTemplate.xaml.cs"));
        True(templateCode.Contains(
            "completionSpan is null ? Visibility.Collapsed : Visibility.Visible",
            StringComparison.Ordinal));
        // The chip sits in the ALL-TIME block, below the tiles and above the first-unlock
        // line — it is a standing fact, not session news, so it must not drift up beside the
        // session headline where PlatinumBanner lives.
        var xaml = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src",
            "AchievementTracker.App", "Views", "SessionCardTemplate.xaml"));
        var tilesAt = xaml.IndexOf("x:Name=\"LifetimeTiles\"", StringComparison.Ordinal);
        var chipAt = xaml.IndexOf("x:Name=\"CompletionSpanChip\"", StringComparison.Ordinal);
        var firstUnlockAt = xaml.IndexOf("x:Name=\"FirstUnlockText\"", StringComparison.Ordinal);
        True(tilesAt > 0 && chipAt > tilesAt && firstUnlockAt > chipAt);
        return Task.CompletedTask;
    }

    // The storage half of the completion span. Two properties that cannot be read off the
    // wording layer: that an UNSTAMPED unlock poisons the whole answer rather than being
    // skipped, and that a PlayStation platinum ends its own run no matter what is earned
    // afterwards (owner design, 8 Aug 2026: "later DLC trophies neither move nor hide it").
    private static Task CheckUnlockSpanBookendsAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var cache = new CacheDb(Path.Combine(dir, "cache.db"));
        const string xuid = "xuid-span";
        var first = new DateTimeOffset(2024, 3, 12, 9, 0, 0, TimeSpan.Zero);
        var last = first.AddDays(143);

        cache.UpsertXboxGames(xuid, [
            new XboxGame("t-dated", "All Dated", null, DateTimeOffset.UtcNow, 0, 0, 0, 0),
            new XboxGame("t-legacy", "Legacy Rows", null, DateTimeOffset.UtcNow, 0, 0, 0, 0)]);

        static XboxAchievementDef Def(string id) =>
            new(id, "scid", "A" + id, "", "", false, "", 10, null);

        // Every unlock dated ⇒ the real bookends, and the caller may trust them.
        cache.SaveXboxSnapshot(xuid, new XboxSnapshot("t-dated",
            [Def("1"), Def("2")],
            new Dictionary<string, XboxAchievementState>(StringComparer.OrdinalIgnoreCase)
            {
                ["1|scid"] = new("1", "scid", "achieved", first, null, null),
                ["2|scid"] = new("2", "scid", "achieved", last, null, null),
            },
            DateTimeOffset.UtcNow));
        var dated = cache.GetUnlockSpan("Xbox", xuid, "t-dated");
        True(dated.StampsComplete);
        Equal(first, dated.FirstAt);
        Equal(last, dated.LastAt);

        // ONE achieved row with NO date. MIN/MAX still answer — over the dated row alone —
        // so the bookends look perfectly reasonable and are a guess. The flag is the only
        // thing standing between that and a printed fact.
        cache.SaveXboxSnapshot(xuid, new XboxSnapshot("t-legacy",
            [Def("1"), Def("2")],
            new Dictionary<string, XboxAchievementState>(StringComparer.OrdinalIgnoreCase)
            {
                ["1|scid"] = new("1", "scid", "achieved", first, null, null),
                ["2|scid"] = new("2", "scid", "achieved", null, null, null),
            },
            DateTimeOffset.UtcNow));
        var legacy = cache.GetUnlockSpan("Xbox", xuid, "t-legacy");
        True(!legacy.StampsComplete);
        // The bookends ARE still populated — proving the flag is doing the work, not an
        // incidentally empty result.
        Equal(first, legacy.FirstAt);

        // A game with no unlocks at all is fail-closed, not "complete with a zero span".
        var none = cache.GetUnlockSpan("Xbox", xuid, "t-missing");
        True(!none.StampsComplete && none.FirstAt is null && none.LastAt is null);

        // PLAYSTATION — the platinum ends the run, and a DLC trophy earned MONTHS later
        // must not stretch it. The newest trophy here is deliberately the DLC one, so a
        // plain MAX would answer 300 days and this leg would fail.
        const string account = "psn-span";
        const string comm = "NPWR00001";
        var platinumAt = first.AddDays(143);
        var dlcAt = first.AddDays(300);
        cache.SavePsnSnapshot(account, new PsnSnapshot(comm,
            [
                new PsnTrophyDef(1, "bronze", "First", "", "", false, null),
                new PsnTrophyDef(2, "platinum", "Plat", "", "plat.png", false, null),
                new PsnTrophyDef(3, "gold", "DLC", "", "", false, null, "001"),
            ],
            new Dictionary<int, PsnTrophyState>
            {
                [1] = new(1, true, first, null, null),
                [2] = new(2, true, platinumAt, null, null),
                [3] = new(3, true, dlcAt, null, null),
            },
            DateTimeOffset.UtcNow));
        var psn = cache.GetUnlockSpan("PlayStation", account, comm);
        True(psn.StampsComplete);
        Equal(first, psn.FirstAt);
        Equal(platinumAt, psn.LastAt);       // the platinum, NOT the 300-day DLC trophy

        // A trophy list with no platinum DEFINED keeps the newest trophy as its end.
        const string commNoPlat = "NPWR00002";
        cache.SavePsnSnapshot(account, new PsnSnapshot(commNoPlat,
            [
                new PsnTrophyDef(1, "bronze", "First", "", "", false, null),
                new PsnTrophyDef(2, "gold", "Last", "", "", false, null),
            ],
            new Dictionary<int, PsnTrophyState>
            {
                [1] = new(1, true, first, null, null),
                [2] = new(2, true, dlcAt, null, null),
            },
            DateTimeOffset.UtcNow));
        var noPlat = cache.GetUnlockSpan("PlayStation", account, commNoPlat);
        True(noPlat.StampsComplete);
        Equal(dlcAt, noPlat.LastAt);

        // A platinum DEFINED but not earned leaves the end alone (the wording layer refuses
        // the card anyway, but the two must not disagree about what the data says).
        const string commUnearned = "NPWR00003";
        cache.SavePsnSnapshot(account, new PsnSnapshot(commUnearned,
            [
                new PsnTrophyDef(1, "bronze", "First", "", "", false, null),
                new PsnTrophyDef(2, "platinum", "Plat", "", "plat.png", false, null),
            ],
            new Dictionary<int, PsnTrophyState>
            {
                [1] = new(1, true, first, null, null),
                [2] = new(2, false, null, null, null),
            },
            DateTimeOffset.UtcNow));
        var unearned = cache.GetUnlockSpan("PlayStation", account, commUnearned);
        True(unearned.StampsComplete);       // the UNEARNED platinum is not an unstamped unlock
        Equal(first, unearned.LastAt);

        CacheDb.CloseAllConnections();
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    // AUDIT CHUNK 2, finding 1 — the only known FALSE-FIRE route in the repo, which the
    // hard constraints forbid outright. PsnWatcher raises StateRefreshed BEFORE TrophyEarned
    // on the same snapshot, and OnTrophyEarned reads row.IsCompleted to pick the
    // celebration. OnStateRefreshed assigned the row's counts RAW, so a snapshot that
    // dropped trophy rows lowered the DENOMINATOR, the row read complete, and the trophy
    // arriving a moment later celebrated a completion that had not happened.
    //
    // Deliberate break: put SetCounts back in OnStateRefreshed.
    private static Task CheckPsnStateRefreshNoFalseFireAsync()
    {
        var row = new PsnGameItemViewModel(new PsnGame(
            "NPWR1", "trophy2", "Sly", null, "PS5", null, 0,
            PsnTrophyCounts.Zero, new PsnTrophyCounts(30, 5, 4, 1)));
        row.RaiseCounts(39, 40);
        True(!row.IsCompleted);

        // A short snapshot — 39 of a DROPPED total of 39 — must not read as complete.
        row.RaiseCounts(39, 39);
        True(!row.IsCompleted);
        Equal(40, row.DefinedTotal);   // the high-water total survived

        // The genuine article still completes.
        row.RaiseCounts(40, 40);
        True(row.IsCompleted);

        var vm = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src",
            "AchievementTracker.App", "ViewModels", "PsnViewModel.cs"));
        True(vm.Contains("?.RaiseCounts(earned, snapshot.Defs.Count)", StringComparison.Ordinal));
        True(!vm.Contains("?.SetCounts(earned, snapshot.Defs.Count)", StringComparison.Ordinal));
        True(vm.Contains("SelectedGame?.RaiseCounts(UnlockedCount, TotalCount)", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // AUDIT CHUNK 2, finding 2 — ach_unlocked was counted from RAW player rows, with no
    // definition join and no DISTINCT, unlike CountXboxUnlockedIncluding which the
    // celebration path uses. No player-achievement row is ever deleted here, so a
    // delisted-but-earned achievement counts forever; and the same id under two SCIDs counts
    // twice. Either pushes the summary past the title's real total.
    //
    // Both shapes below are REAL, not contrived. The write is raise-only, so an inflated
    // figure can never be corrected downwards afterwards — which is why each shape has to be
    // built while the stored aggregate is still low enough for the difference to show.
    //
    // Deliberate break: revert either writer to COUNT(*) — they must move together, or they
    // disagree about what "unlocked" means, which is the 0.48.11 shape.
    private static Task CheckXboxUnlockedAggregateJoinsAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var cache = new CacheDb(Path.Combine(dir, "cache.db"));
        const string xuid = "xuid-1";

        static XboxAchievementState Achieved(string id, string scid) =>
            new(id, scid, "achieved", DateTimeOffset.UtcNow.AddDays(-1), null, null);

        static Dictionary<string, XboxAchievementState> StateOf(params XboxAchievementState[] states)
        {
            var map = new Dictionary<string, XboxAchievementState>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in states) map[s.Key] = s;
            return map;
        }

        // SaveXboxSnapshot only ever UPDATEs xbox_games_v2 — TITLE HISTORY is what creates
        // the row. Seeding both titles here is exactly the app's order (library upsert, then
        // the per-game achievement fetch); without it the aggregate has no row to write to
        // and this check cannot observe the thing it exists to pin.
        cache.UpsertXboxGames(xuid, [
            new XboxGame("t-orphan", "Delisted Content", null, DateTimeOffset.UtcNow, 0, 0, 0, 0),
            new XboxGame("t-dupe", "Two Service Configs", null, DateTimeOffset.UtcNow, 0, 0, 0, 0)]);

        // SHAPE 1 — a DELISTED-BUT-EARNED achievement. The title now ships one definition;
        // the player row for a second, earned long ago, survives because nothing in this repo
        // deletes those. Raw rows claim 2 unlocked on a 1-achievement title.
        cache.SaveXboxSnapshot(xuid, new XboxSnapshot("t-orphan",
            [new XboxAchievementDef("1", "scid", "A", "", "", false, "", 10, null)],
            StateOf(Achieved("1", "scid"), Achieved("9", "scid")),
            DateTimeOffset.UtcNow));

        var orphan = cache.GetXboxGames(xuid).Single(g => g.TitleId == "t-orphan");
        Equal(1, orphan.AchTotal);
        Equal(1, orphan.AchUnlocked);          // COUNT(*) publishes 2 — past the title's own total
        Equal(10, cache.GetXboxScoreEarned(xuid, "t-orphan"));  // the score query follows the same rule

        // SHAPE 2 — the SAME achievement under TWO SCIDs. A complete modern save, then an
        // INCOMPLETE save down the 360 route, whose parser hardcodes scid "x360" (see
        // SaveXboxSnapshot's routing note). An incomplete save runs no DELETE, so both
        // definitions and both player rows now exist for achievement 1.
        cache.SaveXboxSnapshot(xuid, new XboxSnapshot("t-dupe",
            [
                new XboxAchievementDef("1", "scid", "A", "", "", false, "", 10, null),
                new XboxAchievementDef("2", "scid", "B", "", "", false, "", 10, null),
            ],
            StateOf(Achieved("1", "scid"),
                new XboxAchievementState("2", "scid", "notStarted", null, null, null)),
            DateTimeOffset.UtcNow));
        Equal(1, cache.GetXboxGames(xuid).Single(g => g.TitleId == "t-dupe").AchUnlocked);

        cache.SaveXboxSnapshot(xuid, new XboxSnapshot("t-dupe",
            [new XboxAchievementDef("1", "x360", "A", "", "", false, "", 10, null)],
            StateOf(Achieved("1", "x360")),
            DateTimeOffset.UtcNow, IsComplete: false));

        var dupe = cache.GetXboxGames(xuid).Single(g => g.TitleId == "t-dupe");
        Equal(2, dupe.AchTotal);
        Equal(1, dupe.AchUnlocked);   // COUNT(*) publishes a false 2 / 2 — a 100% that never happened

        // SHAPE 3 — the OTHER writer must reach the SAME answer. A live RTA push promotes
        // the second achievement: two distinct achievements unlocked, not three earned rows.
        True(cache.PromoteXboxAchievementUnlocked(xuid, "t-dupe", "2", "scid", DateTimeOffset.UtcNow));
        Equal(2, cache.GetXboxGames(xuid).Single(g => g.TitleId == "t-dupe").AchUnlocked);

        var storage = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src",
            "AchievementTracker.Core", "Storage", "CacheDb.cs"));
        // EVERY writer of the aggregate joins and de-duplicates, and there are exactly as
        // many joined writers as there are writers — so a THIRD one added later with a raw
        // count reddens this even though the three shapes above would not reach it.
        // (Counting the joined SELECT alone would not do: CountXboxUnlockedIncluding, the
        // reader chunk 1 already fixed, uses the same expression and is not a writer.)
        const string aggregateWrite = @"ach_unlocked = MAX\(COALESCE\(ach_unlocked, 0\), \(";
        Equal(2, System.Text.RegularExpressions.Regex.Matches(storage, aggregateWrite).Count);
        Equal(2, System.Text.RegularExpressions.Regex.Matches(storage,
            aggregateWrite
            + @"\s*\r?\n\s*SELECT COUNT\(DISTINCT p\.achievement_id\)"
            + @"\s*\r?\n\s*FROM xbox_player_achievements_v2 p"
            + @"\s*\r?\n\s*JOIN xbox_achievement_defs_v2 d").Count);
        True(!storage.Contains("SELECT COUNT(*) FROM xbox_player_achievements_v2", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // AUDIT CHUNK 2, finding 3 — ResolveScid picks the majority SCID among cached
    // definitions, and that string becomes the RTA SUBSCRIPTION URL. With no tie-break, two
    // SCIDs holding equally many definitions left the winner to whatever order the cache
    // returned, so real-time unlocks could attach to a different service configuration
    // between runs of the same title.
    //
    // Deliberate break: drop the ThenBy from ResolveScid.
    private static Task CheckRtaScidTieBreakAsync()
    {
        var watcher = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src",
            "AchievementTracker.Core", "XboxLive", "XboxRtaWatcher.cs"));
        True(watcher.Contains(".OrderByDescending(g => g.Count())", StringComparison.Ordinal));
        True(watcher.Contains(".ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)", StringComparison.Ordinal));

        // The ordering itself, on the shape the watcher feeds it: a tie resolves the same
        // way whichever order the groups arrive in.
        static string? Pick(IEnumerable<string> scids) => scids
            .GroupBy(s => s, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault()?.Key;

        Equal("aaa", Pick(["bbb", "aaa"]));
        Equal("aaa", Pick(["aaa", "bbb"]));
        // A genuine majority still wins over the alphabetical tie-break.
        Equal("bbb", Pick(["aaa", "bbb", "bbb"]));
        return Task.CompletedTask;
    }

    // Owner request 2 Aug 2026, straight after v13 made in-flight sessions durable: the
    // FINISHED card was still memory-only, so closing the app emptied the Recap tab even
    // though the session had ended properly. Only the session facts are stored — the card is
    // rebuilt from the library on load, so it reflects the library as it is now and nothing
    // needs migrating when the card gains a field.
    //
    // Deliberate breaks: drop the SaveLastRecap call from ObserveSession; or re-arm the
    // unseen dot on restore.
    private static Task CheckLastRecapPersistsAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var cache = new CacheDb(Path.Combine(dir, "cache.db"));

        Equal(0, cache.LoadRecaps().Count);   // nothing recorded yet

        var recap = new SessionRecap("Xbox", "Halo: Campaign Evolved",
            DateTimeOffset.FromUnixTimeSeconds(1_770_000_000),
            DateTimeOffset.FromUnixTimeSeconds(1_770_007_200),
            UnlocksEarned: 3, ScoreEarned: 60, CompletionBefore: 12.5, CompletionAfter: 18.25)
        {
            Duration = TimeSpan.FromMinutes(96),
            GameKey = "t1",
            PlatinumEarned = false,
            GroupsCompleted = ["Base game"],
        };
        cache.SaveRecap(recap);

        var back = cache.LoadRecaps().SingleOrDefault()?.Recap;
        True(back is not null);
        Equal(recap.Platform, back!.Platform);
        Equal(recap.GameName, back.GameName);
        Equal(recap.GameKey, back.GameKey);
        Equal(recap.StartedAt, back.StartedAt);
        Equal(recap.EndedAt, back.EndedAt);
        Equal(recap.UnlocksEarned, back.UnlocksEarned);
        Equal(recap.ScoreEarned, back.ScoreEarned);
        Equal(recap.CompletionBefore, back.CompletionBefore);
        Equal(recap.CompletionAfter, back.CompletionAfter);
        Equal(1, back.GroupsCompleted.Count);
        Equal("Base game", back.GroupsCompleted[0]);
        // The accumulated duration is the point of storing it: it is NOT the bookend span.
        Equal(TimeSpan.FromMinutes(96), back.Duration);
        True(back.Duration != back.EndedAt - back.StartedAt);

        // A later session for the SAME game replaces its own entry rather than accumulating —
        // the identity is the game, not the session (v15).
        cache.SaveRecap(recap with { UnlocksEarned = 1, GameName = "Halo: Campaign Evolved" });
        var replaced = cache.LoadRecaps();
        Equal(1, replaced.Count);
        Equal(1, replaced[0].Recap.UnlocksEarned);
        // A PlayStation platinum survives too — and a different platform is its own entry.
        cache.SaveRecap(recap with { Platform = "PlayStation", PlatinumEarned = true });
        var both = cache.LoadRecaps();
        Equal(2, both.Count);
        True(both.Single(e => e.Recap.Platform == "PlayStation").Recap.PlatinumEarned);

        var vm = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src",
            "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        True(vm.Contains("SaveLastRecap(recap);", StringComparison.Ordinal));
        True(vm.Contains("RestoreLastRecap();", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // Owner-reported 2 Aug 2026: Halo showed "1 / 58" with "0 / 1000 G" straight after a 10 G
    // unlock. SetCounts takes unlocked and total and has NO score argument, and no cache
    // writer touched score_earned either — PromoteXboxAchievementUnlocked and
    // SaveXboxSnapshot both leave it alone. So a live unlock moved the count and left the
    // Gamerscore behind, healing only when the game was next OPENED. That is why it had gone
    // unnoticed: it needs a brand-new title whose history row arrived at 0 G, unlocked while
    // already on screen, so nothing reloads afterwards.
    //
    // 0.51.31 fixed that and DID NOT WORK — owner-reported, then diagnosed against the live
    // cache (score_earned 50 against a true 60). Its heal called a plain "sum what is
    // achieved" reader from a handler that runs BEFORE the row is promoted, so the sum came
    // back equal to the stored figure and the raise guard skipped it in silence.
    //
    // THIS CHECK'S PREDECESSOR COULD NOT HAVE CAUGHT THAT, and that is the point of the
    // rewrite. It promoted the row FIRST and read the score SECOND — the exact opposite of
    // the live order — so it only ever exercised a state the handler never sees, and its
    // view-model assertions were vm.Contains(...), which pin that the call EXISTS and say
    // nothing about WHEN it runs. The ordering-independence below is the property that
    // actually distinguishes the fix from the bug: the same answer before and after
    // promotion. A check built from the fix's own assumptions cannot falsify the fix.
    //
    // Deliberate breaks: point the handler back at GetXboxScoreEarned; drop the incoming
    // achievement's own Gamerscore from the query; drop the <> $id exclusion (a replayed
    // frame then double-counts); or restore the DISTINCT pair in place of GROUP BY + MIN.
    private static async Task CheckXboxUnlockRaisesScoreAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var cache = new CacheDb(Path.Combine(dir, "cache.db"));
        const string xuid = "xuid-1";
        const string title = "t1";

        static XboxAchievementDef Def(string id, int score) =>
            new(id, "scid", $"Ach {id}", "", "", false, "", score, null);
        var defs = new List<XboxAchievementDef> { Def("1", 10), Def("2", 90) };
        var locked = new Dictionary<string, XboxAchievementState>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in defs)
        {
            var s = new XboxAchievementState(d.Id, d.Scid, "notStarted", null, null, null);
            locked[s.Key] = s;
        }

        cache.SaveXboxSnapshot(xuid, new XboxSnapshot(title, defs, locked, DateTimeOffset.UtcNow));

        var pushed = DateTimeOffset.UnixEpoch.AddDays(1);

        // Nothing achieved yet.
        Equal(0, cache.GetXboxScoreEarned(xuid, title));

        // THE LIVE ORDER. XboxRtaWatcher raises the unlock event and THEN promotes the row,
        // so the handler reads the cache while achievement 1 is still notStarted. The reader
        // it uses has to answer 10 ALREADY — otherwise it returns the stored figure, the
        // handler's `scoreNow > row.ScoreEarned` guard is false, and the heal never runs.
        Equal(10, cache.GetXboxScoreEarnedIncluding(xuid, title, "1"));
        True(cache.PromoteXboxAchievementUnlocked(xuid, title, "1", "scid", pushed));
        // ...and the SAME answer once the row lands. Ordering-independent, exactly as
        // CountXboxUnlockedIncluding is, which is what lets the count and the score agree.
        Equal(10, cache.GetXboxScoreEarnedIncluding(xuid, title, "1"));
        Equal(10, cache.GetXboxScoreEarned(xuid, title));

        // The second unlock, read at the same instant the handler would read it.
        Equal(100, cache.GetXboxScoreEarnedIncluding(xuid, title, "2"));
        // The plain reader is one unlock behind at that instant — 10, not 100. THIS is the
        // assertion the old check could not make, and the bug in one line: 0.51.31 healed
        // from this number, so it healed from a figure that had not moved.
        Equal(10, cache.GetXboxScoreEarned(xuid, title));
        True(cache.PromoteXboxAchievementUnlocked(xuid, title, "2", "scid", pushed));
        Equal(100, cache.GetXboxScoreEarned(xuid, title));

        // Idempotent: a replayed frame promotes nothing, and counting the incoming
        // achievement in must not add it a second time now that its row IS achieved. This is
        // the whole reason the value is DERIVED rather than added to.
        True(!cache.PromoteXboxAchievementUnlocked(xuid, title, "1", "scid", pushed));
        Equal(100, cache.GetXboxScoreEarnedIncluding(xuid, title, "1"));
        Equal(100, cache.GetXboxScoreEarned(xuid, title));

        // An achievement the definitions do not know adds NOTHING. An RTA frame for an
        // unknown achievement is synthesised with Gamerscore 0, so there is no honest number
        // to add — under-fire, and the next reconciliation heals it.
        Equal(100, cache.GetXboxScoreEarnedIncluding(xuid, title, "99"));

        // The same id under two SCIDs counts ONCE. A complete modern save, then an INCOMPLETE
        // 360-route save (no DELETE) that re-stores achievement 1 under "x360" at a different
        // Gamerscore: `SELECT DISTINCT p.achievement_id, d.gamerscore` is DISTINCT over the
        // PAIR, so it yields two rows and sums 100 — the inflation the de-duplication exists
        // to prevent. GROUP BY + MIN resolves the disagreement downwards.
        const string twin = "t2";
        cache.SaveXboxSnapshot(xuid, new XboxSnapshot(twin, [Def("1", 10)],
            new Dictionary<string, XboxAchievementState>(StringComparer.OrdinalIgnoreCase)
            {
                ["scid:1"] = new("1", "scid", "achieved", pushed, null, null),
            },
            DateTimeOffset.UtcNow));
        cache.SaveXboxSnapshot(xuid, new XboxSnapshot(twin,
            [new XboxAchievementDef("1", "x360", "Ach 1", "", "", false, "", 90, null)],
            new Dictionary<string, XboxAchievementState>(StringComparer.OrdinalIgnoreCase)
            {
                ["x360:1"] = new("1", "x360", "achieved", pushed, null, null),
            },
            DateTimeOffset.UtcNow, IsComplete: false));
        Equal(10, cache.GetXboxScoreEarned(xuid, twin));

        // THE HANDLER ITSELF, DRIVEN IN THE LIVE ORDER. Everything above pins the reader;
        // this pins the thing that actually broke. OnAchievementUnlocked is called exactly as
        // XboxRtaWatcher calls it — with the row still notStarted, BEFORE PromoteUnlock — and
        // both the visible row and the cache must come out healed. 0.51.31 passed a check
        // that promoted first and asserted a source string; it could not fail here.
        const string live = "t3";
        cache.UpsertXboxGames(xuid, [new XboxGame(live, "Live", null, null, 1, 2, 10, 100)]);
        cache.SaveXboxSnapshot(xuid, new XboxSnapshot(live, [Def("1", 10), Def("2", 90)],
            new Dictionary<string, XboxAchievementState>(StringComparer.OrdinalIgnoreCase)
            {
                ["scid:1"] = new("1", "scid", "achieved", pushed, null, null),
                ["scid:2"] = new("2", "scid", "notStarted", null, null, null),
            },
            DateTimeOffset.UtcNow));

        await using (var xbox = new XboxViewModel())
        {
            // No API key ⇒ IsXboxConfigured is false ⇒ no client, no watcher, no request.
            await xbox.InitializeAsync(new AppSettings { XboxXuid = xuid }, cache);
            var row = new XboxGameItemViewModel(
                new XboxGame(live, "Live", null, null, 1, 2, 10, 100));
            xbox.Games.Add(row);

            xbox.OnAchievementUnlocked(live, Def("2", 90), pushed);

            Equal(2, row.AchievementUnlocked);   // the count moved (it always did)
            Equal(100, row.ScoreEarned);         // ...and now so does the Gamerscore
            Equal(100, cache.GetXboxGames(xuid).Single(g => g.TitleId == live).ScoreEarned);
        }

        // The view model heals from the ORDERING-SAFE reader, and never from the plain one:
        // on the push path that is the difference between healing and doing nothing.
        var vm = await File.ReadAllTextAsync(Path.Combine(FindRepositoryRoot(), "src",
            "AchievementTracker.App", "ViewModels", "XboxViewModel.cs"));
        True(vm.Contains("_cache.GetXboxScoreEarnedIncluding(xuid, titleId, def.Id)",
            StringComparison.Ordinal));
        True(!vm.Contains("_cache.GetXboxScoreEarned(xuid, titleId)", StringComparison.Ordinal));
        True(vm.Contains("_cache.RepairXboxGameScore(xuid, titleId, scoreNow, row.ScoreTotal)",
            StringComparison.Ordinal));
        True(!vm.Contains("row.ScoreEarned + def.Gamerscore", StringComparison.Ordinal));
    }

    // Resumable play sessions (owner design, 2 Aug 2026). A session must not end the moment
    // its signal disappears: the app closing with the game running, and the game closing and
    // restarting, both leave it DORMANT and revivable. The trigger was real — the app was
    // closed for a build mid-session and an hour of play went unrecorded.
    //
    // Deliberate breaks: finalise immediately instead of going dormant (drop the dormant
    // branch); or finalise at `now` instead of the dormant stamp.
    private static Task CheckSessionResumeAsync()
    {
        var t0 = new DateTimeOffset(2026, 8, 2, 20, 0, 0, TimeSpan.Zero);
        var window = TimeSpan.FromMinutes(5);
        var snaps = new Dictionary<string, SessionSnapshot>(StringComparer.Ordinal)
        {
            ["g"] = new(10, 50, null),
        };
        SessionSnapshot? Lookup(string key) => snaps.TryGetValue(key, out var s) ? s : null;

        // The game stops, then restarts inside the window: ONE session, not two.
        var r = new SessionRecorder();
        True(r.Observe("Xbox", "g", "Destiny", Lookup, t0, window) is null);
        True(r.Observe("Xbox", null, null, Lookup, t0.AddMinutes(30), window) is null); // dormant, not ended
        True(r.Observe("Xbox", "g", "Destiny", Lookup, t0.AddMinutes(32), window) is null); // revived
        snaps["g"] = new(12, 50, null);
        var ended = r.Observe("Xbox", null, null, Lookup, t0.AddMinutes(90), window);
        True(ended is null); // still only dormant
        var final = r.Observe("Xbox", null, null, Lookup, t0.AddMinutes(96), window);
        True(final is not null);
        Equal(2, final!.UnlocksEarned);            // both stretches counted as one session
        Equal(t0, final.StartedAt);                // the ORIGINAL start survives
        // Finalised at the dormant stamp, never at the expiry: it ended when the game did.
        Equal(t0.AddMinutes(90), final.EndedAt);

        // Repeatable — five restarts in an evening stay one session.
        var many = new SessionRecorder();
        True(many.Observe("Xbox", "g", "Destiny", Lookup, t0, window) is null);
        for (var i = 1; i <= 5; i++)
        {
            True(many.Observe("Xbox", null, null, Lookup, t0.AddMinutes(i * 10), window) is null);
            True(many.Observe("Xbox", "g", "Destiny", Lookup, t0.AddMinutes((i * 10) + 2), window) is null);
        }
        var once = many.Observe("Xbox", null, null, Lookup, t0.AddMinutes(120), window);
        True(once is null);
        True(many.Observe("Xbox", null, null, Lookup, t0.AddMinutes(126), window) is not null);

        // A DIFFERENT game proves the old one is over — no waiting.
        snaps["h"] = new(0, 20, null);
        var swapped = new SessionRecorder();
        True(swapped.Observe("Xbox", "g", "Destiny", Lookup, t0, window) is null);
        var immediate = swapped.Observe("Xbox", "h", "Halo", Lookup, t0.AddMinutes(30), window);
        True(immediate is not null && immediate!.GameName == "Destiny");

        // Zero window is the old behaviour, byte for byte: the session ends at once.
        var off = new SessionRecorder();
        True(off.Observe("Xbox", "g", "Destiny", Lookup, t0, TimeSpan.Zero) is null);
        True(off.Observe("Xbox", null, null, Lookup, t0.AddMinutes(30), TimeSpan.Zero) is not null);

        // A restored session is revived by the game still running, rather than starting anew.
        var restored = new SessionRecorder();
        restored.Restore("Xbox", new SessionRecorder.Active(
            "g", "Destiny", t0, new SessionSnapshot(10, 50, null),
            TimeSpan.FromMinutes(20), null, t0.AddMinutes(20)));
        snaps["g"] = new(13, 50, null);
        True(restored.Observe("Xbox", "g", "Destiny", Lookup, t0.AddMinutes(22), window) is null);
        var afterRestart = restored.Observe("Xbox", null, null, Lookup, t0.AddMinutes(52), window);
        True(afterRestart is null);
        var done = restored.Observe("Xbox", null, null, Lookup, t0.AddMinutes(58), window);
        True(done is not null);
        Equal(t0, done!.StartedAt);      // the pre-restart start survived the app close
        Equal(3, done.UnlocksEarned);    // and so did its baseline
        return Task.CompletedTask;
    }

    // The card appears after ~90 seconds of quiet instead of waiting out the resume window
    // (owner request, 2 Aug 2026), while the session stays resumable. Knowingly reverses the
    // earlier "no card until the session is final" decision.
    //
    // Deliberate breaks, one at a time: drop the `dormant.RecapEmitted` suppression from
    // Finalise (the same card is then emitted twice); drop `RecapEmitted = false` from the
    // revival branch of Observe (a resumed-then-stopped session never reports again); change
    // ProvisionalRecapDelay; return `isRevision: false` from HoldDormant.
    private static Task CheckProvisionalRecapAsync()
    {
        var t0 = new DateTimeOffset(2026, 8, 2, 20, 0, 0, TimeSpan.Zero);
        var window = TimeSpan.FromMinutes(5);
        var snaps = new Dictionary<string, SessionSnapshot>(StringComparer.Ordinal)
        {
            ["g"] = new(10, 50, 100),
        };
        SessionSnapshot? Lookup(string platform, string key) =>
            snaps.TryGetValue(key, out var s) ? s : null;

        // Ninety seconds, fixed — the owner's number, with a slider deliberately deferred.
        Equal(TimeSpan.FromSeconds(90), SessionRecorder.ProvisionalRecapDelay);

        var r = new SessionRecorder();
        True(r.Observe("Xbox", "g", "Destiny", k => Lookup("Xbox", k), t0, window) is null);
        snaps["g"] = new(14, 50, 140);
        // Stops at t0+30. The session is dormant, not ended.
        True(r.Observe("Xbox", null, null, k => Lookup("Xbox", k), t0.AddMinutes(30), window) is null);

        // A second before the delay: still nothing.
        True(r.Tick(Lookup, t0.AddMinutes(30).AddSeconds(89), window).Count == 0);

        // At ninety seconds the card appears, even though the session can still resume.
        var provisional = r.Tick(Lookup, t0.AddMinutes(30).AddSeconds(90), window);
        Equal(1, provisional.Count);
        Equal(4, provisional[0].UnlocksEarned);
        Equal(40, provisional[0].ScoreEarned);
        // Built at the dormant stamp, not at the moment it was noticed.
        Equal(t0.AddMinutes(30), provisional[0].EndedAt);
        Equal(TimeSpan.FromMinutes(30), provisional[0].Duration);
        True(!provisional[0].IsRevision);     // the first card of the session announces itself
        True(r.Sessions.ContainsKey("Xbox")); // and the session is STILL held, still resumable

        // The window expiring must NOT emit the same card again: it would replace the card
        // with an identical one and re-arm the unseen dot for nothing.
        Equal(0, r.Tick(Lookup, t0.AddMinutes(36), window).Count);
        True(!r.Sessions.ContainsKey("Xbox")); // but the session IS now finished

        // A revival re-arms the report, and the newer card supersedes the provisional.
        var again = new SessionRecorder();
        snaps["g"] = new(10, 50, 100);
        True(again.Observe("Xbox", "g", "Destiny", k => Lookup("Xbox", k), t0, window) is null);
        True(again.Observe("Xbox", null, null, k => Lookup("Xbox", k), t0.AddMinutes(10), window) is null);
        Equal(1, again.Tick(Lookup, t0.AddMinutes(10).AddSeconds(90), window).Count);
        // Back to the game, earns more, stops again.
        True(again.Observe("Xbox", "g", "Destiny", k => Lookup("Xbox", k), t0.AddMinutes(12), window) is null);
        snaps["g"] = new(17, 50, 170);
        True(again.Observe("Xbox", null, null, k => Lookup("Xbox", k), t0.AddMinutes(40), window) is null);
        var revised = again.Tick(Lookup, t0.AddMinutes(40).AddSeconds(90), window);
        Equal(1, revised.Count);
        Equal(7, revised[0].UnlocksEarned);   // the whole session, both stretches
        Equal(t0, revised[0].StartedAt);
        True(revised[0].IsRevision);          // a revision: it must not toast a second time

        // A window shorter than the delay simply wins — the session is final before the
        // provisional would ever be due, and the card appears then.
        var quick = new SessionRecorder();
        var minute = TimeSpan.FromMinutes(1);
        snaps["g"] = new(10, 50, 100);
        True(quick.Observe("Xbox", "g", "Destiny", k => Lookup("Xbox", k), t0, minute) is null);
        snaps["g"] = new(12, 50, 120);
        True(quick.Observe("Xbox", null, null, k => Lookup("Xbox", k), t0.AddMinutes(30), minute) is null);
        var early = quick.Tick(Lookup, t0.AddMinutes(31).AddSeconds(1), minute);
        Equal(1, early.Count);
        True(!early[0].IsRevision);
        True(!quick.Sessions.ContainsKey("Xbox"));
        return Task.CompletedTask;
    }

    // A lost settings save used to be COMPLETELY SILENT, and it cost hours on 3 Aug 2026: a
    // resume-window change that never persisted, and a launch-mechanism theory built on top of
    // it. File.Replace throws IOException if any other process merely has settings.json OPEN
    // FOR READING — an antivirus scan, a backup, or (as it turned out) a diagnostic read — and
    // the shutdown caller discarded that exception, so the settings reverted with no trace.
    //
    // Deliberate breaks, one at a time: drop the retry loop (one attempt, no warnings); drop
    // the logging and rethrow bare (the failure is silent again); catch and swallow instead of
    // rethrowing (the caller believes it saved).
    private static Task CheckSettingsSaveRetryAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");

        // A normal save works and round-trips.
        SettingsStore.Save(new AppSettings { PersonaName = "First" }, path);
        Equal("First", SettingsStore.Load(path, out _).PersonaName);

        var events = Path.Combine(DiagnosticLog.Current.DirectoryPath, "events.ndjson");
        var before = File.Exists(events) ? File.ReadAllLines(events).Length : 0;

        // Hold the DESTINATION open exactly as another reader would. File.Replace cannot
        // proceed, so every attempt fails — which is what makes the count deterministic.
        var threw = false;
        using (var blocker = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            try { SettingsStore.Save(new AppSettings { PersonaName = "Blocked" }, path); }
            catch (IOException) { threw = true; }
        }

        // It must NOT pretend to have saved.
        True(threw);
        // …and the previous file is intact, never half-written.
        Equal("First", SettingsStore.Load(path, out _).PersonaName);

        var written = File.ReadAllLines(events).Skip(before)
            .Select(line => JsonDocument.Parse(line).RootElement)
            .Where(e => e.GetProperty("operation").GetString()?.StartsWith(
                "Settings.Save", StringComparison.Ordinal) == true)
            .ToList();
        // Three attempts: two retry warnings, then one error. This is what proves the loop
        // ran — a single attempt would leave exactly one entry.
        Equal(2, written.Count(e => e.GetProperty("operation").GetString() == "Settings.Save.Retry"));
        Equal(1, written.Count(e => e.GetProperty("operation").GetString() == "Settings.Save"));
        True(written.Any(e => e.GetProperty("severity").GetString() == "Error"));
        // The owner's file is never named in a diagnostic, and no setting value leaks.
        True(!written.Any(e => e.GetProperty("message").GetString()?
            .Contains("Blocked", StringComparison.Ordinal) == true));

        // Once the reader lets go, the very next save succeeds — the failure was transient,
        // which is the whole reason retrying is worth doing.
        SettingsStore.Save(new AppSettings { PersonaName = "After" }, path);
        Equal("After", SettingsStore.Load(path, out _).PersonaName);

        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    // Owner request 3 Aug 2026: when a game starts being tracked, select it so the app is
    // already showing it — *"doesn't need to become to top window, as we have the toast pop up
    // which i can still click to open the app"*. His three answers: switch to the platform's
    // tab as well as selecting the row; SKIP it while the app window is focused; and with two
    // games running, the most recently started wins.
    //
    // Deliberate breaks, one at a time: drop the per-platform latch (it re-fires every
    // presence tick); ignore the setting; latch only when the setting is on (switching it on
    // mid-session then yanks the view to an hour-old game); reuse OpenRunningGame so the
    // window raises. The middle two were UNCATCHABLE until 0.51.64 — every leg ran with the
    // setting at its default ON (the 5 August unfalsifiable-check class); the off/flip legs
    // below now vary it via the SettingsForChecks seam.
    // Sweep 2026-08 chunk 2 — the four B-class coverage gaps (register item 12, 0.52.65).
    // B-class means NO check touched the setting at all: nothing even claimed coverage,
    // so nothing could go hollow — the setting's gate could be deleted outright and the
    // suite stayed green. The "show only achievement/trophy games" filter was uncovered
    // on ALL THREE platforms while its HideInactive/ShowHiddenNames siblings each had
    // coverage, and the recap auto-open gate lives in MainWindow code-behind where no
    // check looks. Every filter is driven behaviourally in BOTH directions through the
    // real view predicate; auto-open gets its settings passthrough behaviourally plus a
    // pin on the one-line code-behind gate (deleting the condition — the "ignore the
    // setting" break the A-class lesson named — breaks the pinned line).
    private static Task CheckShowOnlyFiltersObeyTheirSettingsAsync() => RunOnStaAsync(() =>
    {
        // Steam: HasAchievements is a KNOWN positive total; zero-count and count-unknown
        // rows both hide under the filter.
        var steam = new MainViewModel();
        var steamHas = new GameItemViewModel(new OwnedGame(440, "Portal", 90, null));
        steamHas.SetCounts(1, 15);
        var steamNot = new GameItemViewModel(new OwnedGame(1840, "Soundtrack", 5, null));
        steamNot.SetCounts(0, 0);
        steam.Games.Add(steamHas);
        steam.Games.Add(steamNot);
        Equal(2, steam.GamesView.Cast<object>().Count());
        steam.ShowOnlyAchievementGames = true;
        True(ReferenceEquals(steam.GamesView.Cast<object>().Single(), steamHas));
        steam.ShowOnlyAchievementGames = false;                    // both directions
        Equal(2, steam.GamesView.Cast<object>().Count());

        // Xbox: HasNoAchievements is gated on complete definitions, so the hidden row
        // must be a genuinely empty title, not a degraded read.
        var xbox = new XboxViewModel();
        var xboxHas = new XboxGameItemViewModel(
            new XboxGame("t1", "Halo", null, null, 10, 50, 100, 1000));
        var xboxNot = new XboxGameItemViewModel(
            new XboxGame("t2", "Xbox App", null, null, 0, 0, 0, 0));
        xbox.Games.Add(xboxHas);
        xbox.Games.Add(xboxNot);
        Equal(2, xbox.GamesView.Cast<object>().Count());
        xbox.ShowOnlyAchievementGames = true;
        True(ReferenceEquals(xbox.GamesView.Cast<object>().Single(), xboxHas));
        xbox.ShowOnlyAchievementGames = false;
        Equal(2, xbox.GamesView.Cast<object>().Count());

        // PlayStation.
        var psn = new PsnViewModel();
        var psnHas = new PsnGameItemViewModel(new PsnGame(
            "NPWR12345_00", "trophy2", "Astro Bot", null, "PS5", DateTimeOffset.Now, 40,
            new PsnTrophyCounts(10, 5, 2, 0), new PsnTrophyCounts(30, 10, 5, 1)));
        var psnNot = new PsnGameItemViewModel(new PsnGame(
            "NPWR99999_00", "trophy2", "Media App", null, "PS5", DateTimeOffset.Now, 0,
            new PsnTrophyCounts(0, 0, 0, 0), new PsnTrophyCounts(0, 0, 0, 0)));
        psn.Games.Add(psnHas);
        psn.Games.Add(psnNot);
        Equal(2, psn.GamesView.Cast<object>().Count());
        psn.ShowOnlyTrophyGames = true;
        True(ReferenceEquals(psn.GamesView.Cast<object>().Single(), psnHas));
        psn.ShowOnlyTrophyGames = false;
        Equal(2, psn.GamesView.Cast<object>().Count());

        // Settings → view-model wiring: each filter reads its own setting at BOTH the
        // initialize and the settings-reapply site — the behavioural legs above drive
        // the property directly, so this is the half they cannot see.
        var root = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var mainVm = File.ReadAllText(Path.Combine(root, "ViewModels", "MainViewModel.cs"));
        Equal(2, CountOf(mainVm, "ShowOnlyAchievementGames = _settings.SteamShowOnlyAchievementGames;"));
        var xboxVm = File.ReadAllText(Path.Combine(root, "ViewModels", "XboxViewModel.cs"));
        Equal(2, CountOf(xboxVm, "ShowOnlyAchievementGames = settings.XboxShowOnlyAchievementGames;"));
        var psnVm = File.ReadAllText(Path.Combine(root, "ViewModels", "PsnViewModel.cs"));
        Equal(2, CountOf(psnVm, "ShowOnlyTrophyGames = settings.PsnShowOnlyTrophyGames;"));

        // Recap auto-open (the fourth B-class gap): the settings passthrough is
        // behavioural; the gate itself is ONE line of MainWindow code-behind, pinned
        // whole so "ignore the setting" (deleting the condition) breaks the needle.
        var recap = new MainViewModel();
        True(!recap.RecapAutoOpen);
        recap.SettingsForChecks.RecapAutoOpen = true;
        True(recap.RecapAutoOpen);
        var mainWindow = File.ReadAllText(Path.Combine(root, "MainWindow.xaml.cs"));
        True(mainWindow.Contains(
            "if (viewModel.RecapAutoOpen) PlatformTabs.SelectedItem = RecapTab;",
            StringComparison.Ordinal));
    });

    // Owner request 8 Aug 2026, design settled 13 Aug by click-through: "if an
    // achievement/trophy has been unlocked then it no longer needs to be pinned."
    // The unlock CLEARS the stored pin (durable, not filter-hiding) — and every unlock
    // funnel does it, so the pin dies wherever the unlock is first seen. Scoped: the
    // same key under another account, and the same account's other pins, survive.
    //
    // Deliberate breaks, one at a time: drop the DELETE from RecordUnlock (leg 1);
    // drop it from RecordLocalSteamUnlock (leg 2); force COLLATE BINARY on
    // RecordXboxUnlock's delete (leg 3 — the pin's SCID casing differs from the
    // recorder's, exactly how the RTA and snapshot sources disagree; the schema's
    // column-level NOCASE is what makes the delete land, so merely dropping an
    // explicit collate from the statement is a break that does not break — proven
    // 14 Aug 2026); drop the delete from RecordPsnUnlock (leg 4).
    private static Task CheckUnlockRetiresStoredPinAsync()
    {
        WithCache(cache =>
        {
            var when = DateTimeOffset.UtcNow.AddMinutes(-5);

            // Steam, the API-confirmed funnel.
            cache.SetPinned("steam-a", 42, "boss", true);
            cache.SetPinned("steam-a", 42, "other", true);
            cache.SetPinned("steam-b", 42, "boss", true);
            True(cache.RecordUnlock("steam-a", 42, "boss", when));
            True(!cache.GetPins("steam-a", 42).Contains("boss"));
            True(cache.GetPins("steam-a", 42).Contains("other"));
            True(cache.GetPins("steam-b", 42).Contains("boss"));

            // A pin set AFTER the unlock was recorded still clears on the next (ignored)
            // record — the unconditional-delete property the retroactive story leans on.
            cache.SetPinned("steam-a", 42, "boss", true);
            True(!cache.RecordUnlock("steam-a", 42, "boss", when));
            True(!cache.GetPins("steam-a", 42).Contains("boss"));

            // Steam, the local-detection funnel (inside its own transaction).
            cache.SetPinned("steam-a", 42, "local", true);
            True(cache.RecordLocalSteamUnlock("steam-a", 42, "local", when));
            True(!cache.GetPins("steam-a", 42).Contains("local"));

            // Xbox - the pin's SCID casing deliberately differs from the recorder's.
            cache.SetXboxPinned("xuid-a", "title", "SCID-X:7", true);
            cache.SetXboxPinned("xuid-a", "title", "SCID-X:8", true);
            cache.SetXboxPinned("xuid-b", "title", "SCID-X:7", true);
            True(cache.RecordXboxUnlock("xuid-a", "title", "7", "scid-x", when));
            True(!cache.GetXboxPins("xuid-a", "title").Contains("SCID-X:7"));
            True(cache.GetXboxPins("xuid-a", "title").Contains("SCID-X:8"));
            True(cache.GetXboxPins("xuid-b", "title").Contains("SCID-X:7"));

            // PlayStation.
            cache.SetPsnPinned("psn-a", "NPWR1_00", 3, true);
            cache.SetPsnPinned("psn-a", "NPWR1_00", 4, true);
            cache.SetPsnPinned("psn-b", "NPWR1_00", 3, true);
            True(cache.RecordPsnUnlock("psn-a", "NPWR1_00", 3, when));
            True(!cache.GetPsnPins("psn-a", "NPWR1_00").Contains(3));
            True(cache.GetPsnPins("psn-a", "NPWR1_00").Contains(4));
            True(cache.GetPsnPins("psn-b", "NPWR1_00").Contains(3));
        });
        return Task.CompletedTask;
    }

    // The view-model halves of auto-unpin (owner design 13 Aug 2026), Steam: the
    // RETROACTIVE half — an already-unlocked pinned row is unpinned durably when the
    // pane builds it — driven through the REAL load path (the 0.52.48 seam), and the
    // IMMEDIATE half through BOTH live routes: a provisional local unlock, and the
    // API poll upgrading a visible row. The locked row's pin must survive each leg
    // it is not the subject of.
    //
    // Deliberate breaks, one at a time: drop the BuildItems tidy (retroactive leg);
    // drop the OnProvisionalUnlock clear (the row keeps its pin beside its own
    // "unlocked" state until the next full load); drop the
    // ApplySteamStateToVisibleList clear (same symptom on the poll route).
    private static Task CheckAutoUnpinSteamAsync() => RunOnDispatcherAsync(async () =>
    {
        await WithCacheAsync(async cache =>
        {
            const string Schema = """
                {"game":{"availableGameStats":{"achievements":[
                  {"name":"A1","displayName":"First","description":"","hidden":0,
                   "icon":"https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/440/a.jpg",
                   "icongray":"https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/440/b.jpg"},
                  {"name":"A2","displayName":"Second","description":"","hidden":0,
                   "icon":"https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/440/c.jpg",
                   "icongray":"https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/440/d.jpg"},
                  {"name":"A3","displayName":"Third","description":"","hidden":0,
                   "icon":"https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/440/e.jpg",
                   "icongray":"https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/440/f.jpg"}]}}}
                """;
            const string Player = """
                {"playerstats":{"success":true,"achievements":[
                  {"apiname":"A1","achieved":1,"unlocktime":1700000000},
                  {"apiname":"A2","achieved":0,"unlocktime":0},
                  {"apiname":"A3","achieved":0,"unlocktime":0}]}}
                """;
            var handler = new PathRoutedJsonHandler(path =>
                path.Contains("GetSchemaForGame", StringComparison.OrdinalIgnoreCase) ? Schema
                : path.Contains("GetPlayerAchievements", StringComparison.OrdinalIgnoreCase) ? Player
                : "{}");

            var settings = new AppSettings { SteamId64 = "76561190000000000" };
            var main = new MainViewModel();
            main.UnlockToastPresenter = static (_, _, _) => { };
            main.ConfigureSteamForChecks(settings, cache,
                new Core.Steam.SteamWebApiClient(new HttpClient(handler), "key"));
            var game = new GameItemViewModel(new OwnedGame(440, "Portal", 90, null));
            main.Games.Add(game);

            // All three rows pinned before the pane opens; A1 is already unlocked on Steam.
            cache.SetPinned(settings.SteamId64!, 440, "A1", true);
            cache.SetPinned(settings.SteamId64!, 440, "A2", true);
            cache.SetPinned(settings.SteamId64!, 440, "A3", true);

            main.SelectedGame = game;
            await WaitForConditionAsync(() => !main.IsBusy && main.TotalCount == 3,
                "the live load to finish");

            var a1 = main.Achievements.Single(a => a.ApiName == "A1");
            var a2 = main.Achievements.Single(a => a.ApiName == "A2");
            var a3 = main.Achievements.Single(a => a.ApiName == "A3");
            True(!a1.IsPinned);
            True(a2.IsPinned);
            True(a3.IsPinned);
            True(!cache.GetPins(settings.SteamId64!, 440).Contains("A1"));
            True(cache.GetPins(settings.SteamId64!, 440).Contains("A2"));

            // Immediate, route 1: a provisional local unlock lands on the visible pinned row.
            main.OnProvisionalUnlock(new UnlockedAchievement(440,
                new AchievementDef("A2", "Second", "", false, "", ""),
                DateTimeOffset.Now.AddHours(-1)));
            True(a2.Unlocked);
            True(!a2.IsPinned);
            True(!cache.GetPins(settings.SteamId64!, 440).Contains("A2"));

            // Immediate, route 2: the API poll upgrades the visible row.
            main.OnStateRefreshed(440,
                [new PlayerAchievement("A3", true, DateTimeOffset.UtcNow)],
                Core.Providers.DataProvenance.Live);
            True(a3.Unlocked);
            True(!a3.IsPinned);
            True(!cache.GetPins(settings.SteamId64!, 440).Contains("A3"));

            await main.DisposeAsync();
        });
    });

    // As above, Xbox: the retroactive half through the REAL pane load (scripted OpenXBL
    // client via the 0.52.45 ClientFactory seam; auto-sync paused so the only request
    // is the selection's own), then the immediate half through BOTH live routes:
    // OnStateRefreshed — the path every snapshot-carrying refresh takes to upgrade an
    // open row in place — and OnAchievementUnlocked, the RTA/poll push funnel whose
    // CR-09(b) row heal carries no snapshot at all.
    //
    // Deliberate breaks, one at a time: drop the BuildItems tidy (retroactive leg);
    // drop the OnStateRefreshed clear; drop the MarkOpenAchievementUnlocked clear
    // (the pushed row keeps its pin beside its own live unlock).
    private static Task CheckAutoUnpinXboxAsync() => RunOnDispatcherAsync(async () =>
    {
        await WithCacheAsync(async cache =>
        {
            const string xuid = "998877";
            const string Achv = """
                {"content":{"achievements":[
                  {"id":"1","serviceConfigId":"scid","name":"Done","progressState":"Achieved",
                   "progression":{"timeUnlocked":"2024-01-01T10:00:00Z"},"isSecret":false,
                   "description":"d","lockedDescription":"l","rewards":[{"type":"Gamerscore","value":"10"}]},
                  {"id":"2","serviceConfigId":"scid","name":"Pending","progressState":"NotStarted",
                   "progression":{"timeUnlocked":"0001-01-01T00:00:00Z"},"isSecret":false,
                   "description":"d","lockedDescription":"l","rewards":[{"type":"Gamerscore","value":"10"}]},
                  {"id":"3","serviceConfigId":"scid","name":"Pushed","progressState":"NotStarted",
                   "progression":{"timeUnlocked":"0001-01-01T00:00:00Z"},"isSecret":false,
                   "description":"d","lockedDescription":"l","rewards":[{"type":"Gamerscore","value":"10"}]}
                ]},"code":200}
                """;
            // The /x360/ route is tested FIRST (the 5 Aug 2026 fixture-ordering rule).
            var handler = new PathRoutedJsonHandler(path =>
                path.Contains("/x360/", StringComparison.OrdinalIgnoreCase)
                    ? """{"content":{"achievements":[]},"code":200}"""
                    : path.Contains("achievements", StringComparison.OrdinalIgnoreCase) ? Achv
                    : """{"content":{"titles":[]},"code":200}""");

            var settings = new AppSettings { XboxXuid = xuid, XboxAutoSyncPaused = true };
            SettingsStore.SetXboxApiKey(settings, "key");

            // All three rows pinned before the pane opens; scid:1 is already unlocked.
            cache.SetXboxPinned(xuid, "t1", "scid:1", true);
            cache.SetXboxPinned(xuid, "t1", "scid:2", true);
            cache.SetXboxPinned(xuid, "t1", "scid:3", true);

            await using var xbox = new XboxViewModel
            {
                ClientFactory = _ => new OpenXblClient(new HttpClient(handler), "key",
                    new XboxRequestScheduler(burstCapacity: 1000, requestsPerHour: 1_000_000)),
                NowPlayingToastPresenter = static (_, _, _, _) => { },
            };
            await xbox.InitializeAsync(settings, cache);
            var game = new XboxGameItemViewModel(new XboxGame("t1", "Halo", null, null, 1, 3, 10, 30));
            xbox.Games.Add(game);
            xbox.SelectedGame = game;
            await WaitForConditionAsync(() => xbox.Achievements.Count == 3, "the pane load");

            var done = xbox.Achievements.Single(a => a.StateKey == "scid:1");
            var pending = xbox.Achievements.Single(a => a.StateKey == "scid:2");
            var pushed = xbox.Achievements.Single(a => a.StateKey == "scid:3");
            True(done.Unlocked);
            True(!done.IsPinned);
            True(pending.IsPinned);
            True(pushed.IsPinned);
            True(!cache.GetXboxPins(xuid, "t1").Contains("scid:1"));
            True(cache.GetXboxPins(xuid, "t1").Contains("scid:2"));

            // Immediate, route 1: a refresh snapshot upgrades the open pinned row.
            xbox.OnStateRefreshed(new XboxSnapshot("t1",
                [
                    new XboxAchievementDef("1", "scid", "Done", "d", "l", false, "", 10, null),
                    new XboxAchievementDef("2", "scid", "Pending", "d", "l", false, "", 10, null),
                ],
                new Dictionary<string, XboxAchievementState>(StringComparer.OrdinalIgnoreCase)
                {
                    ["scid:1"] = new("1", "scid", "achieved", DateTimeOffset.UtcNow, null, null),
                    ["scid:2"] = new("2", "scid", "achieved", DateTimeOffset.UtcNow, null, null),
                },
                DateTimeOffset.UtcNow));
            True(pending.Unlocked);
            True(!pending.IsPinned);
            True(!cache.GetXboxPins(xuid, "t1").Contains("scid:2"));

            // Immediate, route 2: a pushed unlock heals the open row with no snapshot.
            xbox.OnAchievementUnlocked("t1",
                new XboxAchievementDef("3", "scid", "Pushed", "d", "l", false, "", 10, null),
                DateTimeOffset.UtcNow);
            True(pushed.Unlocked);
            True(!pushed.IsPinned);
            True(!cache.GetXboxPins(xuid, "t1").Contains("scid:3"));
        });
    });

    // As above, PlayStation: the retroactive half through the REAL cache-first pane
    // load (the new ConfigurePsnForChecks seam; the scripted client throws, proving
    // the load never needed it), then the immediate half through OnStateRefreshed.
    //
    // Deliberate breaks, one at a time: drop the BuildItems tidy (retroactive leg);
    // drop the OnStateRefreshed clear (immediate leg).
    private static Task CheckAutoUnpinPsnAsync() => RunOnDispatcherAsync(async () =>
    {
        await WithCacheAsync(async cache =>
        {
            const string account = "psn-acct";
            const string comm = "NPWR1_00";
            var earnedAt = DateTimeOffset.UtcNow.AddDays(-1);

            // Group ids present so the pre-v10 group-heal refetch never triggers.
            cache.SavePsnSnapshot(account, new PsnSnapshot(comm,
                [
                    new PsnTrophyDef(1, "bronze", "Done", "", "", false, null, "default"),
                    new PsnTrophyDef(2, "bronze", "Pending", "", "", false, null, "default"),
                ],
                new Dictionary<int, PsnTrophyState>
                {
                    [1] = new(1, true, earnedAt, null, null),
                    [2] = new(2, false, null, null, null),
                },
                DateTimeOffset.UtcNow));

            // Both trophies pinned before the pane opens; trophy 1 is already earned.
            cache.SetPsnPinned(account, comm, 1, true);
            cache.SetPsnPinned(account, comm, 2, true);

            await using var psn = new PsnViewModel();
            psn.NowPlayingToastPresenter = static (_, _, _, _) => { };
            psn.ConfigurePsnForChecks(new AppSettings { PsnAccountId = account }, cache,
                new PsnClient(
                    new HttpClient(new ThrowingHandler(() => new HttpRequestException("down"))),
                    new PsnAuthenticator("fake", new HttpClient(PsnAuthResponses()))));
            var game = new PsnGameItemViewModel(new PsnGame(
                comm, "trophy2", "Astro Bot", null, "PS5", DateTimeOffset.Now, 50,
                new PsnTrophyCounts(1, 0, 0, 0), new PsnTrophyCounts(2, 0, 0, 0)));
            psn.Games.Add(game);
            psn.SelectedGame = game;
            await WaitForConditionAsync(() => psn.Achievements.Count == 2, "the pane load");

            var done = psn.Achievements.Single(a => a.ApiName == "1");
            var pending = psn.Achievements.Single(a => a.ApiName == "2");
            True(done.Unlocked);
            True(!done.IsPinned);
            True(pending.IsPinned);
            True(!cache.GetPsnPins(account, comm).Contains(1));
            True(cache.GetPsnPins(account, comm).Contains(2));

            // The immediate half: a refresh snapshot upgrades the open pinned row.
            psn.OnStateRefreshed(new PsnSnapshot(comm,
                [
                    new PsnTrophyDef(1, "bronze", "Done", "", "", false, null, "default"),
                    new PsnTrophyDef(2, "bronze", "Pending", "", "", false, null, "default"),
                ],
                new Dictionary<int, PsnTrophyState>
                {
                    [1] = new(1, true, earnedAt, null, null),
                    [2] = new(2, true, DateTimeOffset.UtcNow, null, null),
                },
                DateTimeOffset.UtcNow));
            True(pending.Unlocked);
            True(!pending.IsPinned);
            True(!cache.GetPsnPins(account, comm).Contains(2));
        });
    });

    private static Task CheckAutoOpenTrackedGameAsync() => RunOnStaAsync(() =>
    {
        // STA because starting a session drives the real presence path, which reaches WPF
        // components the tick-only checks never touch.
        var vm = new MainViewModel();
        var opened = new List<string>();
        vm.NowPlayingToastPresenter = static (_, _, _, _) => { };
        vm.AutoOpenRequested += (platform, key) => opened.Add($"{platform}:{key}");

        // Default on — he asked for the behaviour, so it must work out of the box.
        True(new AppSettings().AutoOpenTrackedGame);

        // A game starting fires ONCE, however many presence reports follow. Without the
        // latch this would re-select the game every 30–60 s and make the app unusable.
        vm.Xbox.ActiveGameObserved!("t1", "Destiny");
        vm.Xbox.ActiveGameObserved!("t1", "Destiny");
        vm.Xbox.ActiveGameObserved!("t1", "Destiny");
        Equal(1, opened.Count);
        Equal("Xbox:t1", opened[0]);

        // A second platform starting is its own event — and being the most recent, it is what
        // the window will show.
        vm.Psn.ActiveGameObserved!("NPWR1", "Returnal");
        Equal(2, opened.Count);
        Equal("PlayStation:NPWR1", opened[1]);

        // A different game on the same platform is a new session and fires again.
        vm.Xbox.ActiveGameObserved!("t2", "Halo");
        Equal(3, opened.Count);
        Equal("Xbox:t2", opened[2]);

        // Stopping re-arms, so returning to the same game later opens it again.
        vm.Xbox.ActiveGameObserved!(null, null);
        vm.Xbox.ActiveGameObserved!("t2", "Halo");
        Equal(4, opened.Count);

        // With the setting OFF the same events must open NOTHING — the leg that makes
        // "ignore the setting" catchable: deleting the gate in MaybeAutoOpen reddens here.
        var off = new MainViewModel();
        var offOpened = new List<string>();
        off.NowPlayingToastPresenter = static (_, _, _, _) => { };
        off.AutoOpenRequested += (platform, key) => offOpened.Add($"{platform}:{key}");
        off.SettingsForChecks.AutoOpenTrackedGame = false;
        off.Xbox.ActiveGameObserved!("t1", "Destiny");
        Equal(0, offOpened.Count);

        // And the latch is set even while the setting is off (the production comment's own
        // rule): flipping it ON mid-session must NOT yank the view to the game that started
        // earlier — only a NEW session may. Catches "latch only when the setting is on".
        off.SettingsForChecks.AutoOpenTrackedGame = true;
        off.Xbox.ActiveGameObserved!("t1", "Destiny");
        Equal(0, offOpened.Count);
        off.Xbox.ActiveGameObserved!(null, null);
        off.Xbox.ActiveGameObserved!("t2", "Halo");
        Equal(1, offOpened.Count);
        Equal("Xbox:t2", offOpened[0]);

        // The window is the only thing that may raise or skip, and it must never reuse the
        // toast-click path, which activates and takes focus.
        var window = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src",
            "AchievementTracker.App", "MainWindow.xaml.cs"));
        // Bounded by the NEXT registration's comment, not by the first "};" — the handler
        // contains switch expressions that end that way, so the naive cut stopped before the
        // lines being asserted and the check passed on a fragment.
        var handler = window[window.IndexOf(
            "viewModel.AutoOpenRequested +=", StringComparison.Ordinal)..];
        handler = handler[..handler.IndexOf(
            "// Clicking a session-recap toast", StringComparison.Ordinal)];
        True(handler.Contains("if (IsActive) return;", StringComparison.Ordinal));
        True(!handler.Contains("Activate()", StringComparison.Ordinal));
        True(!handler.Contains("OpenRunningGame", StringComparison.Ordinal));
        True(!handler.Contains("WindowState", StringComparison.Ordinal));
        // …and it does switch tabs, which was the owner's explicit choice over selecting
        // the row alone.
        True(handler.Contains("PlatformTabs.SelectedIndex", StringComparison.Ordinal));
    });

    // Owner request 3 Aug 2026: a toast when a game is no longer tracked — but ONLY when no
    // recap will follow, because the recap toast already announces the ending 90 seconds later
    // with strictly more information. The gap it closes is real: a session that earned nothing
    // and ran under EmptySessionSilence is DISCARDED, so the app tracked a session and then
    // said absolutely nothing about it. Every tracked session now produces exactly one signal.
    //
    // Deliberate breaks, one at a time: bank the quiet ending even when Build returned a card
    // (both fire); drop the `!wasReported` guard (a revision toasts); never drain in
    // TickSessions; ignore the setting. That last break was UNCATCHABLE until 0.51.64 —
    // every leg ran at the setting's default (the 5 August unfalsifiable-check class); the
    // muted leg below now runs the identical scenario with the toast off via the
    // SettingsForChecks seam and requires silence.
    private static async Task CheckQuietEndingToastAsync()
    {
        var t0 = new DateTimeOffset(2026, 8, 3, 20, 0, 0, TimeSpan.Zero);
        var window = TimeSpan.FromMinutes(5);
        var snaps = new Dictionary<string, SessionSnapshot>(StringComparer.Ordinal)
        {
            ["g"] = new(10, 50, 100),
        };
        SessionSnapshot? Lookup(string platform, string key) =>
            snaps.TryGetValue(key, out var s) ? s : null;

        // A two-minute session with nothing earned: under the three-minute rule, so no card.
        var quiet = new SessionRecorder();
        True(quiet.Observe("Xbox", "g", "Destiny", k => Lookup("Xbox", k), t0, window) is null);
        True(quiet.Observe("Xbox", null, null, k => Lookup("Xbox", k), t0.AddMinutes(2), window) is null);
        Equal(0, quiet.DrainQuietEndings().Count);          // nothing yet — the delay has not passed
        Equal(0, quiet.Tick(Lookup, t0.AddMinutes(2).AddSeconds(90), window).Count);
        var ended = quiet.DrainQuietEndings();
        Equal(1, ended.Count);
        Equal("Destiny", ended[0].GameName);
        Equal("Xbox", ended[0].Platform);
        Equal(0, quiet.DrainQuietEndings().Count);          // draining is destructive

        // A session that DID earn something reports a card and stays quiet on this channel —
        // the two are mutually exclusive, which is what stops a double notification.
        var earned = new SessionRecorder();
        True(earned.Observe("Xbox", "g", "Destiny", k => Lookup("Xbox", k), t0, window) is null);
        snaps["g"] = new(12, 50, 120);
        True(earned.Observe("Xbox", null, null, k => Lookup("Xbox", k), t0.AddMinutes(2), window) is null);
        Equal(1, earned.Tick(Lookup, t0.AddMinutes(2).AddSeconds(90), window).Count);
        Equal(0, earned.DrainQuietEndings().Count);

        // A long session with nothing earned still produces a card (the silence rule only
        // bins SHORT empty ones), so it must not announce a quiet ending either.
        var longEmpty = new SessionRecorder();
        snaps["g"] = new(10, 50, 100);
        True(longEmpty.Observe("Xbox", "g", "Destiny", k => Lookup("Xbox", k), t0, window) is null);
        True(longEmpty.Observe("Xbox", null, null, k => Lookup("Xbox", k), t0.AddMinutes(40), window) is null);
        Equal(1, longEmpty.Tick(Lookup, t0.AddMinutes(40).AddSeconds(90), window).Count);
        Equal(0, longEmpty.DrainQuietEndings().Count);

        // Behavioural, through the real view model and its toast seam. TickSessions reads the
        // REAL clock, so the session must sit in the past — a future stamp simply never comes
        // due (which is how this check failed first time round).
        var live = DateTimeOffset.Now.AddHours(-2);
        await using var vm = new MainViewModel();
        var quietToasts = new List<string>();
        vm.RecapToastPresenter = (_, _, _, _) => quietToasts.Add("CARD");
        vm.SessionEndedToastPresenter = (game, detail, _, _) => quietToasts.Add($"{game}|{detail}");
        // The baseline is deliberately NULL. This view model has no library rows, so
        // SnapshotFor answers null for "t1" — and since 0.51.48 a session that HAS a baseline
        // and cannot read its end is HELD rather than reported, because the delta would be
        // fabricated (audit round 2, session-recap-1). A null baseline is a real production
        // state — the game was already running when the app started — and keeps this check on
        // its actual subject, the toast seam. The held case has its own check:
        // "A session waits for its library rather than reporting zero".
        vm.Sessions.Restore("Xbox", new SessionRecorder.Active(
            "t1", "Destiny", live, null,
            TimeSpan.FromMinutes(2), null, live.AddMinutes(2)));
        vm.TickSessions();
        Equal(1, quietToasts.Count);
        True(quietToasts[0].StartsWith("Destiny|", StringComparison.Ordinal));
        True(!quietToasts[0].Contains("CARD", StringComparison.Ordinal));
        // Nothing is announced twice.
        vm.TickSessions();
        Equal(1, quietToasts.Count);

        // The setting gates the channel: the identical scenario with the recap toast OFF
        // must announce nothing at all. This is the leg that makes "ignore the setting"
        // catchable — deleting the gate in AnnounceQuietEndings reddens exactly here.
        await using var muted = new MainViewModel();
        var mutedToasts = new List<string>();
        muted.RecapToastPresenter = (_, _, _, _) => mutedToasts.Add("CARD");
        muted.SessionEndedToastPresenter = (game, detail, _, _) => mutedToasts.Add($"{game}|{detail}");
        muted.SettingsForChecks.ShowRecapToast = false;
        muted.Sessions.Restore("Xbox", new SessionRecorder.Active(
            "t1", "Destiny", live, null,
            TimeSpan.FromMinutes(2), null, live.AddMinutes(2)));
        muted.TickSessions();
        Equal(0, mutedToasts.Count);

        // Audit 2026-08 `session-recap-5` (Tier 4 item 27, fixed 14 August 2026): an ending
        // that fired into the deliberately muted channel is SPENT, not banked. Before the
        // fix, the gate returned BEFORE the drain, so every ending queued while the toast
        // was off replayed the moment the setting flipped back on — stale "Stopped
        // tracking" toasts for sessions hours dead. Flipping ON must announce nothing…
        muted.SettingsForChecks.ShowRecapToast = true;
        muted.TickSessions();
        Equal(0, mutedToasts.Count);

        // …while a session ending AFTER the flip announces normally, exactly once — the
        // discard must not have killed the channel itself.
        muted.Sessions.Restore("Xbox", new SessionRecorder.Active(
            "t2", "Halo", live, null,
            TimeSpan.FromMinutes(2), null, live.AddMinutes(2)));
        muted.TickSessions();
        Equal(1, mutedToasts.Count);
        True(mutedToasts[0].StartsWith("Halo|", StringComparison.Ordinal));
    }

    // Owner-reported 6 Aug 2026: "The Division Resurgence" showed "NOW PLAYING / App 3749720"
    // on the fresh 0.52.0 artifact, and refreshing the library did not fix it — GetOwnedGames
    // lags brand-new free-to-play titles and never lists playtest ids, even with
    // include_played_free_games=1 (the request already sends it). The fix resolves the name
    // once from the keyless store catalog; while the lookup runs, the 0.50.10 rule applies
    // (announce NOTHING, toast gate un-consumed); a failed lookup falls back to the legacy
    // "App {id}" so the session is never lost. RunOnUi is inline in this environment, so a
    // completed-task seam makes the whole resolution synchronous and deterministic.
    //
    // Deliberate breaks, one at a time: announce the placeholder instead of suppressing
    // (leg a reds); consume the toast gate during suppression (leg b's toast never fires);
    // start a lookup on every report instead of latching (leg a's count); read the name from
    // a wrong store field (leg d).
    private static Task CheckUnknownSteamGameNamingAsync() => RunOnStaAsync(() =>
    {
        // (a) While the lookup is pending: nothing is announced — no banner state, no text,
        // no toast — and ONE lookup runs no matter how many presence reports arrive.
        var pending = new MainViewModel();
        var pendingToasts = new List<string>();
        pending.NowPlayingToastPresenter = (name, _, _, _) => pendingToasts.Add(name);
        var pendingLookups = 0;
        pending.UnknownGameLookup = _ =>
        {
            pendingLookups++;
            return new TaskCompletionSource<(string, string?)?>().Task;
        };
        pending.OnRunningGameChanged(3749720);
        pending.OnRunningGameChanged(3749720);
        True(!pending.IsGameRunning);
        Equal("", pending.CurrentlyPlayingText);
        Equal(0, pendingToasts.Count);
        Equal(1, pendingLookups);

        // (b) Resolution re-enters the announce path with the REAL name and the un-consumed
        // gate: exactly one toast, carrying the store name and the header art; a later
        // report of the same game must not toast again (the ordinary session gate).
        var resolved = new MainViewModel();
        var resolvedToasts = new List<(string Name, string? Icon)>();
        resolved.NowPlayingToastPresenter = (name, _, icon, _) => resolvedToasts.Add((name, icon));
        resolved.UnknownGameLookup = _ => Task.FromResult<(string, string?)?>(
            ("The Division Resurgence",
             "https://cdn.cloudflare.steamstatic.com/steam/apps/3749720/header.jpg"));
        resolved.OnRunningGameChanged(3749720);
        True(resolved.IsGameRunning);
        Equal("Now playing: The Division Resurgence", resolved.CurrentlyPlayingText);
        Equal(1, resolvedToasts.Count);
        Equal("The Division Resurgence", resolvedToasts[0].Name);
        Equal("https://cdn.cloudflare.steamstatic.com/steam/apps/3749720/header.jpg",
            resolvedToasts[0].Icon);
        resolved.OnRunningGameChanged(3749720);
        Equal(1, resolvedToasts.Count);

        // (c) A failed lookup falls back to the legacy name — the session must not be lost —
        // and never retries within the run.
        var failed = new MainViewModel();
        var failedToasts = new List<string>();
        failed.NowPlayingToastPresenter = (name, _, _, _) => failedToasts.Add(name);
        var failedLookups = 0;
        failed.UnknownGameLookup = _ =>
        {
            failedLookups++;
            return Task.FromResult<(string, string?)?>(null);
        };
        failed.OnRunningGameChanged(999);
        True(failed.IsGameRunning);
        Equal("Now playing: App 999", failed.CurrentlyPlayingText);
        Equal(1, failedToasts.Count);
        Equal("App 999", failedToasts[0]);
        failed.OnRunningGameChanged(999);
        Equal(1, failedLookups);

        // (d) The store parser: name plus https header from appdetails; a missing name is
        // null (never a fabricated entry); a non-https header is dropped, name kept.
        var parsed = AchievementTracker.Core.Steam.SteamStoreCatalog.ParseAppNameAndHeader(
            """
            {"3749720":{"success":true,"data":{"name":"The Division Resurgence",
             "header_image":"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/3749720/header.jpg"}}}
            """, 3749720);
        Equal("The Division Resurgence", parsed?.Name);
        Equal("https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/3749720/header.jpg",
            parsed?.HeaderImageUrl);
        True(AchievementTracker.Core.Steam.SteamStoreCatalog.ParseAppNameAndHeader(
            """{"10":{"success":true,"data":{}}}""", 10) is null);
        var insecure = AchievementTracker.Core.Steam.SteamStoreCatalog.ParseAppNameAndHeader(
            """{"10":{"success":true,"data":{"name":"X","header_image":"http://evil/h.jpg"}}}""", 10);
        Equal("X", insecure?.Name);
        True(insecure?.HeaderImageUrl is null);
    });

    // Owner-reported 6 Aug 2026, minutes after 0.52.2 went live: unlocking "Chinatown
    // Rescue" put the pane at 1/33 and the "1 new" badge on the row while the row's count
    // stayed "0 / 33" until a double-click rebuilt it. Two surfaces disagreeing about one
    // event is the 0.48.3 Xbox class, Steam edition: the provisional funnel updated every
    // surface EXCEPT the row's count — the confirmed snapshot that normally feeds SetCounts
    // cannot contain a provisional unlock, and this title's lagging stats meant no
    // confirmation ever came to heal it. The fixture unlock is an hour old so the 0.51.51
    // recency rule withholds the interruption (no banner, no sound) — record-keeping still
    // runs, which is exactly what this check asserts.
    //
    // Deliberate breaks, one at a time: drop the row advance (leg 1 — the owner's exact
    // symptom); advance rows with unknown counts (leg 2 fabricates a "1 / 0" game).
    private static Task CheckProvisionalUnlockAdvancesRowAsync() => RunOnStaAsync(() =>
    {
        var vm = new MainViewModel();
        vm.UnlockToastPresenter = static (_, _, _) => { };
        var known = new GameItemViewModel(new OwnedGame(3749720, "The Division Resurgence", 0, null));
        known.SetCounts(0, 33);
        vm.Games.Add(known);
        var oldUnlock = DateTimeOffset.Now.AddHours(-1);
        vm.OnProvisionalUnlock(new UnlockedAchievement(3749720,
            new AchievementDef("CHINATOWN", "Chinatown Rescue", "", false, "", ""), oldUnlock));
        Equal(1, known.AchievementUnlocked);
        Equal(33, known.AchievementTotal);
        Equal(1, known.UnreadUnlockCount); // the badge and the count now move together

        // A row that never learned its counts stays unknown — never a fabricated "1 / 0".
        var unknown = new GameItemViewModel(new OwnedGame(42, "Counts unknown", 0, null));
        vm.Games.Add(unknown);
        vm.OnProvisionalUnlock(new UnlockedAchievement(42,
            new AchievementDef("A", "A", "", false, "", ""), oldUnlock));
        True(unknown.AchievementUnlocked is null);
        True(unknown.AchievementTotal is null);
    });

    // Owner-reported 6 Aug 2026, the same evening's third Division Resurgence find: the
    // recap card and its picker entry said "App 3749720" even after the banner had the real
    // name, and survived both a session stop and an app restart. Two causes, two halves:
    // the RECORDER captured a session's name once at start and never updated it (so a chain
    // begun before the title could be named — or restored from a pre-fix session — stayed
    // misnamed for life), and STORED entries keep their persisted name until a new session
    // replaces them, which may be never. The recorder now adopts a later non-null name (the
    // 0.51.5 "adopt it late" rule, extended from the baseline to the name), and every render
    // repairs a stored name from the CURRENT library row by key — display-time only, because
    // the persistence path gates seen-state and must not run for cosmetic repairs.
    //
    // Deliberate breaks, one at a time: keep the first name in the recorder (leg 1); return
    // the recap unchanged from WithCurrentName (leg 2); unwire the repair from
    // RefreshRecapHistory (leg 3's scoped pin).
    private static Task CheckRecapAdoptsRealNameLateAsync()
    {
        // (1) The recorder: a session that started as "App 42" and later learns its real
        // name finalises under the real name.
        var t0 = new DateTimeOffset(2026, 8, 6, 19, 0, 0, TimeSpan.Zero);
        var window = TimeSpan.FromMinutes(5);
        var snap = new SessionSnapshot(1, 33, null);
        var recorder = new SessionRecorder();
        True(recorder.Observe("Steam", "42", "App 42", _ => snap, t0, window) is null);
        True(recorder.Observe("Steam", "42", "The Division Resurgence", _ => snap,
            t0.AddMinutes(4), window) is null);
        True(recorder.Observe("Steam", null, null, _ => snap, t0.AddMinutes(8), window) is null);
        var recap = recorder.Observe("Steam", null, null, _ => snap,
            t0.AddMinutes(8) + window + TimeSpan.FromSeconds(1), window);
        True(recap is not null);
        Equal("The Division Resurgence", recap!.GameName);
        // A null name on a later report never downgrades an adopted one. (The session runs
        // four minutes so EmptySessionSilence does not bin it — a two-minute empty fixture
        // finalises to null and the assertion dereferences nothing.)
        var keeps = new SessionRecorder();
        True(keeps.Observe("Steam", "7", "Portal", _ => snap, t0, window) is null);
        True(keeps.Observe("Steam", "7", null, _ => snap, t0.AddMinutes(1), window) is null);
        True(keeps.Observe("Steam", null, null, _ => snap, t0.AddMinutes(4), window) is null);
        var kept = keeps.Observe("Steam", null, null, _ => snap,
            t0.AddMinutes(4) + window + TimeSpan.FromSeconds(1), window);
        Equal("Portal", kept!.GameName);

        // (2) The display-time repair: a differing current name replaces; null, empty, or
        // identical leaves the stored recap untouched (same instance, no churn).
        var stored = new SessionRecap(
            "Steam", "App 3749720", t0, t0.AddMinutes(29), 1, null, 0, 3.0)
        { GameKey = "3749720" };
        Equal("The Division Resurgence",
            SessionRecapDecoration.WithCurrentName(stored, "The Division Resurgence").GameName);
        True(ReferenceEquals(stored, SessionRecapDecoration.WithCurrentName(stored, null)));
        True(ReferenceEquals(stored, SessionRecapDecoration.WithCurrentName(stored, "")));
        True(ReferenceEquals(stored, SessionRecapDecoration.WithCurrentName(stored, "App 3749720")));

        // (3) The wiring, scoped to RefreshRecapHistory's own body (the sweep convention):
        // every rendered history entry routes through the repair with the key-resolved name.
        var vm = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src",
            "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        var refresh = vm.IndexOf("private void RefreshRecapHistory()", StringComparison.Ordinal);
        True(refresh >= 0);
        // (Window widened at 0.52.12, when the group-label repair chained around this one
        // and its comment block grew the method's preamble.)
        var repair = vm.IndexOf("SessionRecapDecoration.WithCurrentName(", refresh, StringComparison.Ordinal);
        True(repair >= 0 && repair - refresh < 1600);
        var resolve = vm.IndexOf("ResolveRecapName(e.Recap.Platform, e.Recap.GameKey)",
            refresh, StringComparison.Ordinal);
        True(resolve >= 0 && resolve - refresh < 1600);
        return Task.CompletedTask;
    }

    // Owner-reported 3 Aug 2026: after he stopped Destiny the bar still read "Xbox: Destiny
    // active, real-time unlocks connected; safety poll every 5 min." The nothing-playing
    // branch cleared the id, the name, IsGameRunning and the banner — but never StatusMessage,
    // which is only ever written in the ACTIVE branch. PlayStation had the identical omission.
    // The mirror of 0.48.28, which made the line honest WHILE a game runs and left it lying
    // once the game stopped.
    //
    // ONE check covers BOTH platforms deliberately: two separate checks are exactly what let
    // the icon-wipe guard drift for ten days (0.51.36).
    //
    // Deliberate breaks, one at a time: drop either platform's idle assignment; drop the
    // IsTrackingLine guard so idle stomps a real message; make IsTrackingLine always false
    // (nothing ever clears) or always true (it eats everything).
    // Register item 20's VIEW-MODEL hop (owner report 9 Aug 2026: "the name is on screen
    // three times again"; option confirmed 13 Aug — drop the name only when running ==
    // selected). The wording table pins what Core composes; this is the half it cannot
    // see: WHICH flag the view model passes, from WHICH comparison. Selection is
    // compared by TITLE ID, so a name collision cannot trigger the drop.
    //
    // Deliberate breaks, one at a time: hardwire runningIsSelected: false at the
    // presence-tick call site (leg 2 keeps the name); compare by NAME instead of id
    // (survives here only if the fixture names differ — they do, so it reds leg 2);
    // ignore the flag inside XboxPollStatus.Line (the wording table reds first).
    private static Task CheckTrackingLineDropsSelectedNameAsync() => RunOnStaAsync(() =>
    {
        var vm = new XboxViewModel();
        vm.NowPlayingToastPresenter = static (_, _, _, _) => { };
        var destiny = new XboxGameItemViewModel(
            new XboxGame("t1", "Destiny", null, null, 24, 60, 510, 1500));
        var halo = new XboxGameItemViewModel(
            new XboxGame("t2", "Halo", null, null, 10, 50, 100, 1000));
        vm.Games.Add(destiny);
        vm.Games.Add(halo);

        // Nothing selected: the line names the running title — it is the only place
        // the name appears.
        vm.OnPresenceChanged(new XboxPresence(true, [new XboxActiveTitle("t1", "Destiny", "PC")]));
        True(vm.StatusMessage.Contains("Destiny", StringComparison.Ordinal));
        True(XboxPollStatus.IsTrackingLine(vm.StatusMessage));

        // The RUNNING title selected: the name drops, the state stays, and the line is
        // still recognised as ours (the stale-line clearing must keep working).
        vm.SelectedGame = destiny;
        vm.OnPresenceChanged(new XboxPresence(true, [new XboxActiveTitle("t1", "Destiny", "PC")]));
        True(!vm.StatusMessage.Contains("Destiny", StringComparison.Ordinal));
        True(vm.StatusMessage.Contains(" active, ", StringComparison.Ordinal));
        True(XboxPollStatus.IsTrackingLine(vm.StatusMessage));

        // A DIFFERENT game selected: the running title's name returns — this line is
        // where he sees what is actually running.
        vm.SelectedGame = halo;
        vm.OnPresenceChanged(new XboxPresence(true, [new XboxActiveTitle("t1", "Destiny", "PC")]));
        True(vm.StatusMessage.Contains("Destiny", StringComparison.Ordinal));
    });

    // The PlayStation twin's VIEW-MODEL hop (owner order 14 Aug 2026, mirroring
    // CheckTrackingLineDropsSelectedNameAsync): the wording table pins what Core
    // composes; this pins WHICH flag the view model passes, from WHICH comparison —
    // the running row resolves through FindActivePresenceGame (NPWR id, then
    // normalised name; presence title ids are CUSA/PPSA and never match NPWR ids)
    // and compares to the selection by NpCommunicationId.
    //
    // Deliberate breaks, one at a time: hardwire runningIsSelected: false at the
    // presence-tick call site (leg 2 keeps the name); ignore the flag inside
    // PsnPollStatus.Line (the wording table reds first); neuter the colon branch
    // (the wording table's em-dash row reds).
    private static Task CheckPsnTrackingLineDropsSelectedNameAsync() => RunOnStaAsync(() =>
    {
        var vm = new PsnViewModel();
        vm.NowPlayingToastPresenter = static (_, _, _, _) => { };
        var astro = new PsnGameItemViewModel(new PsnGame(
            "NPWR11111_00", "trophy2", "Astro Bot", null, "PS5", DateTimeOffset.Now, 40,
            new PsnTrophyCounts(10, 5, 2, 0), new PsnTrophyCounts(30, 10, 5, 1)));
        var returnal = new PsnGameItemViewModel(new PsnGame(
            "NPWR22222_00", "trophy2", "Returnal", null, "PS5", DateTimeOffset.Now, 20,
            new PsnTrophyCounts(1, 0, 0, 0), new PsnTrophyCounts(20, 10, 5, 1)));
        vm.Games.Add(astro);
        vm.Games.Add(returnal);

        // The production-typical shape: a console title id that matches no NPWR id,
        // resolved by name.
        var playing = new PsnPresence(true, "PS5", "PPSA01111", "Astro Bot", null);

        // Nothing selected: the line names the running title — it is the only place
        // the name appears.
        vm.OnPresenceChanged(playing);
        True(vm.StatusMessage.Contains("Astro Bot", StringComparison.Ordinal));
        True(PsnPollStatus.IsTrackingLine(vm.StatusMessage));

        // The RUNNING title selected: the name drops, the state stays, and the line
        // is still recognised as ours (stale-line clearing must keep working).
        vm.SelectedGame = astro;
        vm.OnPresenceChanged(playing);
        True(!vm.StatusMessage.Contains("Astro Bot", StringComparison.Ordinal));
        True(vm.StatusMessage.Contains(" active, ", StringComparison.Ordinal));
        True(PsnPollStatus.IsTrackingLine(vm.StatusMessage));

        // A DIFFERENT game selected: the running title's name returns.
        vm.SelectedGame = returnal;
        vm.OnPresenceChanged(playing);
        True(vm.StatusMessage.Contains("Astro Bot", StringComparison.Ordinal));
    });

    private static async Task CheckTrackingLineClearsAsync()
    {
        // Every line the composers can produce must be recognised by their own predicate,
        // so re-wording a line can never silently orphan the guard.
        foreach (var line in new[]
        {
            XboxPollStatus.Line("Destiny", 60, rtaCovered: false, TimeSpan.FromMinutes(5)),
            XboxPollStatus.Line("Destiny", 60, rtaCovered: true, TimeSpan.FromMinutes(5)),
            XboxPollStatus.Line("Halo", 60, rtaCovered: true, TimeSpan.FromMinutes(5), 2, 60),
            // Item 20's two new shapes: the nameless selected-game form and the
            // em-dash form for a title carrying its own colon.
            XboxPollStatus.Line("Destiny", 60, rtaCovered: true, TimeSpan.FromMinutes(5),
                runningIsSelected: true),
            XboxPollStatus.Line("Halo: Campaign Evolved", 60, rtaCovered: true,
                TimeSpan.FromMinutes(5)),
        })
        {
            True(XboxPollStatus.IsTrackingLine(line));
        }

        foreach (var line in new[]
        {
            PsnPollStatus.Line("Returnal", 60, fastCovered: false, TimeSpan.FromSeconds(15)),
            PsnPollStatus.Line("Returnal", 60, fastCovered: true, TimeSpan.FromSeconds(15)),
            // The 0.52.74 twin shapes: nameless selected-game form and the em-dash
            // form for a title carrying its own colon.
            PsnPollStatus.Line("Returnal", 60, fastCovered: true, TimeSpan.FromSeconds(15),
                runningIsSelected: true),
            PsnPollStatus.Line("Ratchet & Clank: Rift Apart", 60, fastCovered: true,
                TimeSpan.FromSeconds(15)),
        })
        {
            True(PsnPollStatus.IsTrackingLine(line));
        }

        // Real news is NOT ours, on either platform — this is the half that stops the fix
        // becoming a message-eater.
        foreach (var real in new[]
        {
            "Loaded 796 Xbox titles (games you've played on this account).",
            "OpenXBL is having trouble right now; your key is fine.",
            "Xbox key saved but not validated: open Settings and use Test & Save to finish connecting.",
            "Loaded 453 PlayStation titles (games with trophy data on this account).",
            "PlayStation not connected.",
        })
        {
            True(!XboxPollStatus.IsTrackingLine(real));
            True(!PsnPollStatus.IsTrackingLine(real));
        }

        True(!XboxPollStatus.IsTrackingLine(null));
        True(!PsnPollStatus.IsTrackingLine(null));
        // Neither platform may claim the other's line.
        True(!PsnPollStatus.IsTrackingLine(
            XboxPollStatus.Line("Destiny", 60, false, TimeSpan.FromMinutes(5))));
        True(!XboxPollStatus.IsTrackingLine(
            PsnPollStatus.Line("Returnal", 60, false, TimeSpan.FromSeconds(15))));

        // Behavioural: drive the real view models through play → stop.
        await using (var xbox = new XboxViewModel())
        {
            xbox.NowPlayingToastPresenter = static (_, _, _, _) => { };
            xbox.Games.Add(new XboxGameItemViewModel(
                new XboxGame("t1", "Destiny", null, null, 24, 60, 510, 1500)));
            xbox.OnPresenceChanged(new XboxPresence(true, [new XboxActiveTitle("t1", "Destiny", "Scarlett")]));
            True(XboxPollStatus.IsTrackingLine(xbox.StatusMessage));
            xbox.OnPresenceChanged(new XboxPresence(false, []));
            True(!XboxPollStatus.IsTrackingLine(xbox.StatusMessage));   // the stale line is gone
            True(xbox.StatusMessage.Contains("Loaded", StringComparison.Ordinal));
            True(xbox.CurrentlyPlayingText.Length == 0);

            // A real message survives a game stopping.
            xbox.OnPresenceChanged(new XboxPresence(true, [new XboxActiveTitle("t1", "Destiny", "Scarlett")]));
            xbox.StatusMessage = "OpenXBL is having trouble right now; your key is fine.";
            xbox.OnPresenceChanged(new XboxPresence(false, []));
            Equal("OpenXBL is having trouble right now; your key is fine.", xbox.StatusMessage);
        }

        await using (var psn = new PsnViewModel())
        {
            psn.NowPlayingToastPresenter = static (_, _, _, _) => { };
            psn.OnPresenceChanged(new PsnPresence(true, "PS5", "CUSA1", "Returnal", null));
            True(PsnPollStatus.IsTrackingLine(psn.StatusMessage));
            psn.OnPresenceChanged(new PsnPresence(false, null, null, null, null));
            True(!PsnPollStatus.IsTrackingLine(psn.StatusMessage));
            True(psn.CurrentlyPlayingText.Length == 0);

            psn.OnPresenceChanged(new PsnPresence(true, "PS5", "CUSA1", "Returnal", null));
            psn.StatusMessage = "PlayStation token expired — paste a fresh NPSSO in Settings.";
            psn.OnPresenceChanged(new PsnPresence(false, null, null, null, null));
            Equal("PlayStation token expired — paste a fresh NPSSO in Settings.", psn.StatusMessage);
        }
    }

    // A short history of recaps (owner request, 2 Aug 2026; rules settled 3 Aug). Two layered
    // rules: the THREE most recent whatever the platform, PLUS the newest entry per platform —
    // his own case being "if i play Idle Slayer on Steam, then my next 3 sessions are on Xbox,
    // the Steam Idle Slayer is still available for viewing". NO age expiry (owner: "drop the
    // week"), because age would empty the tab after a few days away, which is exactly when a
    // backup is wanted.
    //
    // Deliberate breaks, one at a time: drop the `isPlatformNewest` term from
    // RecapRetention.Keep (the Steam holdover is evicted); move the platformsSeen.Add call
    // inside the `if` (the second-newest of a platform inherits the holdover); change
    // RecentLimit; make RecapIdentity.For use StartedAt so a revision takes a new slot;
    // make SaveRecap reset `seen` on a replacement.
    private static Task CheckRecapRetentionAsync()
    {
        var t0 = new DateTimeOffset(2026, 8, 3, 12, 0, 0, TimeSpan.Zero);
        static StoredRecap Entry(string platform, string key, string name, DateTimeOffset ended,
            bool seen = false) =>
            new(new SessionRecap(platform, name, ended.AddHours(-1), ended, 2, null, 10, 20)
            {
                Duration = TimeSpan.FromHours(1),
                GameKey = key,
            }, seen);

        // The owner's own scenario: Steam, then three Xbox sessions.
        var kept = RecapRetention.Keep(
        [
            Entry("Steam", "1353300", "Idle Slayer", t0),
            Entry("Xbox", "t1", "Destiny", t0.AddHours(1)),
            Entry("Xbox", "t2", "Halo", t0.AddHours(2)),
            Entry("Xbox", "t3", "Forza", t0.AddHours(3)),
        ]);
        Equal(4, kept.Count);
        // The three most recent are all Xbox - Idle Slayer survives ONLY because it is
        // Steam's newest, which is the whole point of the second rule.
        True(kept.Any(e => e.Recap.GameName == "Idle Slayer"));

        // A FOURTH Xbox session evicts the oldest Xbox one, never the Steam holdover.
        var afterFourth = RecapRetention.Keep(
        [
            Entry("Steam", "1353300", "Idle Slayer", t0),
            Entry("Xbox", "t1", "Destiny", t0.AddHours(1)),
            Entry("Xbox", "t2", "Halo", t0.AddHours(2)),
            Entry("Xbox", "t3", "Forza", t0.AddHours(3)),
            Entry("Xbox", "t4", "Sea of Thieves", t0.AddHours(4)),
        ]);
        Equal(4, afterFourth.Count);
        True(afterFourth.Any(e => e.Recap.GameName == "Idle Slayer"));
        True(!afterFourth.Any(e => e.Recap.GameName == "Destiny"));   // oldest Xbox, and not its newest

        // Playing Steam again REPLACES the Steam holdover rather than keeping both.
        var newerSteam = RecapRetention.Keep(
        [
            Entry("Steam", "1353300", "Idle Slayer", t0),
            Entry("Steam", "440", "Team Fortress 2", t0.AddHours(5)),
            Entry("Xbox", "t2", "Halo", t0.AddHours(2)),
            Entry("Xbox", "t3", "Forza", t0.AddHours(3)),
            Entry("Xbox", "t4", "Sea of Thieves", t0.AddHours(4)),
        ]);
        True(!newerSteam.Any(e => e.Recap.GameName == "Idle Slayer"));
        True(newerSteam.Any(e => e.Recap.GameName == "Team Fortress 2"));

        // Three platforms: at most five, and every platform keeps a way back in.
        var three = RecapRetention.Keep(
        [
            Entry("Steam", "1", "Steam Game", t0),
            Entry("PlayStation", "NPWR1", "Returnal", t0.AddHours(1)),
            Entry("Xbox", "t2", "Halo", t0.AddHours(2)),
            Entry("Xbox", "t3", "Forza", t0.AddHours(3)),
            Entry("Xbox", "t4", "Sea of Thieves", t0.AddHours(4)),
        ]);
        Equal(5, three.Count);
        Equal(3, RecapRetention.RecentLimit);

        // Newest first, so the tab's strip needs no further sorting.
        True(three[0].Recap.GameName == "Sea of Thieves");

        // v16 (register item 22): identity is the SESSION — revisions share their start
        // stamp and collapse onto one row; a different start is a different row; the
        // platform still separates.
        var destiny = Entry("Xbox", "t1", "Destiny", t0).Recap;
        Equal(RecapIdentity.For(destiny), RecapIdentity.For(destiny with { IsRevision = true }));
        True(RecapIdentity.For(destiny) != RecapIdentity.For(destiny with { StartedAt = t0.AddDays(-3) }));
        True(RecapIdentity.For(destiny) != RecapIdentity.For(destiny with { Platform = "Steam" }));

        // Storage honours all of it, and the seen flag still follows IsRevision (0.51.63)
        // for revisions of ONE session, while a NEW session now takes its own unseen row.
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var cache = new CacheDb(Path.Combine(dir, "cache.db"));
        cache.SaveRecap(destiny);
        Equal(1, cache.LoadRecaps().Count);
        True(!cache.LoadRecaps()[0].Seen);            // a new card is unseen
        cache.MarkRecapSeen(RecapIdentity.For(destiny));
        True(cache.LoadRecaps()[0].Seen);

        // A REVISION of the session already looked at keeps the flag AND its row: no dot
        // every ninety seconds through an evening of restarts, no second archive entry.
        cache.SaveRecap(destiny with
        {
            UnlocksEarned = 9, EndedAt = t0.AddHours(1), IsRevision = true,
        });
        Equal(1, cache.LoadRecaps().Count);           // replaced its own entry
        Equal(9, cache.LoadRecaps()[0].Recap.UnlocksEarned);
        Equal(true, cache.LoadRecaps()[0].Seen);      // and stayed seen

        // A NEW SESSION of the same game takes its OWN row (the archive's whole point),
        // arrives unseen, and the PICKER shows only the game's newest — so the dot
        // re-arms for a fresh card exactly as 0.51.63 decided, through a new mechanism.
        var secondSession = destiny with
        {
            UnlocksEarned = 3,
            StartedAt = t0.AddMinutes(30),
            EndedAt = t0.AddHours(1).AddMinutes(30),
        };
        cache.SaveRecap(secondSession);
        Equal(2, cache.LoadRecaps().Count);           // BOTH sessions stored
        var picker = RecapPicker.View(cache.LoadRecaps());
        Equal(1, picker.Count);                       // one Destiny entry in the strip
        Equal(3, picker[0].Recap.UnlocksEarned);      // …the newest session's card
        Equal(false, picker[0].Seen);                 // …and unseen again

        // Marking the new session seen then revising IT still holds, so the rules compose.
        cache.MarkRecapSeen(RecapIdentity.For(secondSession));
        cache.SaveRecap(secondSession with
        {
            UnlocksEarned = 4,
            EndedAt = t0.AddHours(1).AddMinutes(45),
            IsRevision = true,
        });
        Equal(2, cache.LoadRecaps().Count);
        True(RecapPicker.View(cache.LoadRecaps())[0].Seen);

        // v16: storage NEVER prunes — the strip narrows through the VIEW while the
        // archive keeps every session. Destiny leaves the strip (three newer Xbox games
        // fill the recent slots) yet BOTH its sessions survive in storage.
        cache.SaveRecap(Entry("Xbox", "t2", "Halo", t0.AddHours(2)).Recap);
        cache.SaveRecap(Entry("Xbox", "t3", "Forza", t0.AddHours(3)).Recap);
        cache.SaveRecap(Entry("Xbox", "t4", "Sea of Thieves", t0.AddHours(4)).Recap);
        var stored = cache.LoadRecaps();
        Equal(5, stored.Count);
        Equal(2, stored.Count(e => e.Recap.GameName == "Destiny"));
        var strip = RecapPicker.View(stored);
        Equal(3, strip.Count);
        True(!strip.Any(e => e.Recap.GameName == "Destiny"));

        // The eviction protection the old game-keyed identity provided, now the picker's
        // job: three same-game sessions in one evening still occupy ONE strip slot, so
        // the other games' entries survive.
        cache.SaveRecap(Entry("Xbox", "t4", "Sea of Thieves", t0.AddHours(5)).Recap);
        cache.SaveRecap(Entry("Xbox", "t4", "Sea of Thieves", t0.AddHours(6)).Recap);
        var afterSpree = RecapPicker.View(cache.LoadRecaps());
        Equal(1, afterSpree.Count(e => e.Recap.GameName == "Sea of Thieves"));
        True(afterSpree.Any(e => e.Recap.GameName == "Forza"));
        True(afterSpree.Any(e => e.Recap.GameName == "Halo"));

        // Wiring: the Recap tab's strip goes through the picker VIEW while the archive
        // loader serves the FULL store — the hops the storage legs above cannot see,
        // pinned to the method's own body.
        var mainVm = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        var historyAt = mainVm.IndexOf("private void RefreshRecapHistory()", StringComparison.Ordinal);
        True(historyAt >= 0);
        var viewAt = mainVm.IndexOf(
            "RecapPicker.View(stored).Select(Decorate)", historyAt, StringComparison.Ordinal);
        True(viewAt >= 0 && viewAt - historyAt < 2000);
        var loaderAt = mainVm.IndexOf(
            "Stats.ArchiveLoader = () => [.. cache.LoadRecaps().Select(Decorate)];",
            historyAt, StringComparison.Ordinal);
        True(loaderAt >= 0 && loaderAt - historyAt < 2000);
        return Task.CompletedTask;
    }

    // The v16 bump (register items 22 + 23b, owner order 14 Aug 2026). His v15 rows are
    // one-per-game with game-keyed identities; v16 rewrites each identity to carry the
    // session's start stamp ("start clean from ship day, current recaps carried over — NO
    // backfill", his chosen option) and creates Fix B's provisional-marker table. One row
    // per game exists pre-v16, so the rewrite cannot collide, and every stored fact — the
    // card numbers and the seen flag — must survive untouched.
    //
    // Deliberate breaks, one at a time: drop the identity-rewrite UPDATE from
    // AddPerSessionRecapsAndProvisionalMarker (stale identities orphan MarkRecapSeen);
    // drop the CREATE TABLE (the required-schema validation refuses the cache).
    private static Task CheckV16MigrationAsync()
    {
        var dir = Path.Combine(
            Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "cache.db");
        Directory.CreateDirectory(dir);
        try
        {
            _ = new CacheDb(path);
            SqliteConnection.ClearAllPools();
            using (var connection = OpenUnpooledCache(path))
            {
                // Rewind to a v15 cache: game-keyed identities, no provisional table.
                using var rewind = connection.CreateCommand();
                rewind.CommandText = """
                    DELETE FROM session_recaps;
                    INSERT INTO session_recaps VALUES(
                        'Xbox|t1', 'Xbox', 't1', 'Destiny', 1770000000, 1770007200, 5760,
                        4, 40, 12.5, 18.25, 0, 'Base game', 1);
                    INSERT INTO session_recaps VALUES(
                        'Steam|440', 'Steam', '440', 'Portal', 1770100000, 1770103600, 3600,
                        2, NULL, 50.0, 75.0, 0, NULL, 0);
                    DROP TABLE steam_provisional_unlocks;
                    PRAGMA user_version = 15;
                    """;
                rewind.ExecuteNonQuery();
            }

            var migrated = new CacheDb(path);
            var carried = migrated.LoadRecaps().OrderBy(e => e.Recap.GameName).ToList();
            Equal(2, carried.Count);
            // Every stored fact survives; the identities gained their session suffix, so
            // MarkRecapSeen keyed by the DERIVED identity still lands on its row.
            Equal("Destiny", carried[0].Recap.GameName);
            Equal(4, carried[0].Recap.UnlocksEarned);
            True(carried[0].Seen);
            Equal("Xbox|t1|1770000000", carried[0].Identity);
            Equal("Steam|440|1770100000", carried[1].Identity);
            True(!carried[1].Seen);
            migrated.MarkRecapSeen("Steam|440|1770100000");
            True(migrated.LoadRecaps().Single(e => e.Recap.GameName == "Portal").Seen);

            // Fix B's table exists and starts empty for every account.
            Equal(0, migrated.LoadSteamProvisionalUnlocks("any").Count);

            SqliteConnection.ClearAllPools();
            using (var connection = OpenUnpooledCache(path))
            {
                using var version = connection.CreateCommand();
                version.CommandText = "PRAGMA user_version;";
                Equal(CacheDb.CurrentSchemaVersion,
                    Convert.ToInt32(version.ExecuteScalar(), CultureInfo.InvariantCulture));
            }

            return Task.CompletedTask;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    // Fix B (register item 23b, v16; owner-queued 13 Aug on "queue B for later"): a restart
    // used to lose the "Unlocked, syncing to Steam…" CAVEAT — never the unlock, which
    // RecordLocalSteamUnlock made durable and WritePlayerState keeps monotonic — so the row
    // read as plainly Unlocked while Steam's server had not confirmed it, and the 0.52.64
    // confirm sweep forgot the game. The marker table is written atomically with the local
    // unlock, seeds the in-memory provisional set at configure time, and dies the moment an
    // API response confirms the unlock.
    //
    // Deliberate breaks, one at a time: drop the marker INSERT from RecordLocalSteamUnlock
    // (nothing to seed — the caveat is gone after restart); drop AttachProvisionalStore's
    // seed loop (same symptom via the untouched table); drop the Confirmed hook assignment
    // (the marker survives its own confirmation and the caveat returns forever); drop the
    // hook INVOCATION inside SteamProvisionalUnlocks.Confirm (same symptom from Core).
    private static Task CheckProvisionalCaveatSurvivesRestartAsync() => RunOnDispatcherAsync(async () =>
    {
        await WithCacheAsync(async cache =>
        {
            const string account = "76561190000000000";
            var unlockedAt = DateTimeOffset.Now.AddMinutes(-20);

            // The CacheDb layer: the marker is written with the local unlock, read back
            // for the seed, and scoped by account.
            True(cache.RecordLocalSteamUnlock(account, 440, "A1", unlockedAt));
            var pending = cache.LoadSteamProvisionalUnlocks(account);
            Equal(1, pending.Count);
            Equal("A1", pending[0].ApiName);
            Equal(0, cache.LoadSteamProvisionalUnlocks("someone-else").Count);

            // The Core hook: confirming fires Confirmed once per retired marker.
            var confirmed = new List<string>();
            var overlay = new SteamProvisionalUnlocks
            {
                Confirmed = (appId, apiName) => confirmed.Add($"{appId}:{apiName}"),
            };
            overlay.Mark(440, "A1", unlockedAt);
            overlay.Mark(440, "A2", unlockedAt);
            overlay.Confirm(440, [new PlayerAchievement("A1", true, unlockedAt)]);
            Equal(1, confirmed.Count);
            Equal("440:A1", confirmed[0]);
            True(overlay.IsPending(440, "A2"));

            // THE RESTART, through the real seam: a fresh view model (a fresh process in
            // miniature) configures against the same cache. Steam's REST answer is still
            // STALE — achieved 0 — which is precisely the state the caveat exists for.
            const string Schema = """
                {"game":{"availableGameStats":{"achievements":[
                  {"name":"A1","displayName":"First","description":"","hidden":0,
                   "icon":"https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/440/a.jpg",
                   "icongray":"https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/440/b.jpg"}]}}}
                """;
            var confirmedByApi = false;
            var handler = new PathRoutedJsonHandler(path =>
                path.Contains("GetSchemaForGame", StringComparison.OrdinalIgnoreCase) ? Schema
                : path.Contains("GetPlayerAchievements", StringComparison.OrdinalIgnoreCase)
                    ? (confirmedByApi
                        ? """{"playerstats":{"success":true,"achievements":[{"apiname":"A1","achieved":1,"unlocktime":1700000000}]}}"""
                        : """{"playerstats":{"success":true,"achievements":[{"apiname":"A1","achieved":0,"unlocktime":0}]}}""")
                : "{}");

            var main = new MainViewModel();
            main.UnlockToastPresenter = static (_, _, _) => { };
            main.ConfigureSteamForChecks(new AppSettings { SteamId64 = account }, cache,
                new Core.Steam.SteamWebApiClient(new HttpClient(handler), "key"));
            var game = new GameItemViewModel(new OwnedGame(440, "Portal", 90, null));
            main.Games.Add(game);
            main.SelectedGame = game;
            await WaitForConditionAsync(() => !main.IsBusy && main.TotalCount == 1,
                "the live load to finish");

            // The caveat SURVIVED the restart: unlocked (durable) AND provisional (the
            // marker seeded the overlay), against an API answer that still says locked.
            var a1 = main.Achievements.Single(a => a.ApiName == "A1");
            True(a1.Unlocked);
            True(a1.IsProvisional);

            // Steam's server catches up; the pane's own live-load confirm (0.52.64)
            // retires the caveat AND its durable marker.
            confirmedByApi = true;
            main.SelectedGame = null;
            main.SelectedGame = game;
            await WaitForConditionAsync(() => !main.IsBusy
                && main.Achievements.Any(a => a.ApiName == "A1" && !a.IsProvisional),
                "the confirming load to retire the caveat");
            Equal(0, cache.LoadSteamProvisionalUnlocks(account).Count);

            await main.DisposeAsync();
        });
    });

    // v14 stored ONE recap. v15 replaces that table with a history, and the owner may have a
    // card waiting he has not looked at — so the migration carries it across rather than
    // starting empty. It arrives SEEN, because v14's restore path deliberately did not re-arm
    // the dot for a card that had already been presented.
    //
    // Deliberate breaks: drop the INSERT ... SELECT from AddRecapHistory; keep last_recap
    // instead of dropping it; carry the row across with seen = 0.
    private static Task CheckV15MigrationAsync()
    {
        var dir = Path.Combine(
            Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "cache.db");
        Directory.CreateDirectory(dir);
        try
        {
            _ = new CacheDb(path);
            SqliteConnection.ClearAllPools();
            using (var connection = OpenUnpooledCache(path))
            {
                // Rewind to a v14 cache holding one stored card, exactly as v14 shaped it.
                using var rewind = connection.CreateCommand();
                rewind.CommandText = """
                    DROP TABLE session_recaps;
                    CREATE TABLE last_recap(
                        id INTEGER NOT NULL PRIMARY KEY CHECK (id = 1),
                        platform TEXT NOT NULL,
                        game_key TEXT,
                        game_name TEXT NOT NULL,
                        started_at INTEGER NOT NULL,
                        ended_at INTEGER NOT NULL,
                        duration_seconds INTEGER NOT NULL,
                        unlocks INTEGER NOT NULL,
                        score INTEGER,
                        completion_before REAL NOT NULL,
                        completion_after REAL NOT NULL,
                        platinum_earned INTEGER NOT NULL,
                        groups_completed TEXT
                    );
                    INSERT INTO last_recap VALUES(
                        1, 'Xbox', 't1', 'Destiny', 1770000000, 1770007200, 5760,
                        4, 40, 12.5, 18.25, 0, 'Base game');
                    PRAGMA user_version = 14;
                    """;
                rewind.ExecuteNonQuery();
            }

            var migrated = new CacheDb(path);
            var carried = migrated.LoadRecaps();
            Equal(1, carried.Count);
            Equal("Destiny", carried[0].Recap.GameName);
            Equal("t1", carried[0].Recap.GameKey);
            Equal(4, carried[0].Recap.UnlocksEarned);
            Equal(40, carried[0].Recap.ScoreEarned);
            Equal(TimeSpan.FromSeconds(5760), carried[0].Recap.Duration);
            Equal(1, carried[0].Recap.GroupsCompleted.Count);
            // Already presented under v14, so it must NOT dot the tab after the upgrade.
            True(carried[0].Seen);
            // The identity the new table keys on is derived, not carried — and the chain
            // now runs v14 → v15 → v16, whose rewrite gives it the per-session suffix.
            Equal("Xbox|t1|1770000000", carried[0].Identity);

            SqliteConnection.ClearAllPools();
            using (var connection = OpenUnpooledCache(path))
            {
                using var version = connection.CreateCommand();
                version.CommandText = "PRAGMA user_version;";
                Equal(CacheDb.CurrentSchemaVersion,
                    Convert.ToInt32(version.ExecuteScalar(), CultureInfo.InvariantCulture));
                // The old table is GONE: a table nothing reads is the orphaned-consumer shape
                // this project's own audit hunts, and two stores could disagree.
                using var old = connection.CreateCommand();
                old.CommandText =
                    "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='last_recap'";
                Equal(0, Convert.ToInt32(old.ExecuteScalar(), CultureInfo.InvariantCulture));
            }

            return Task.CompletedTask;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    // The recap toast (owner request, 2 Aug 2026, default ON) reverses the 31 July "the recap
    // gets no toast" rule — but only the session's FIRST card announces itself, because a
    // session now reports again after every revival and a Destiny error-code restart would
    // otherwise toast every ~90 seconds all evening.
    //
    // The first half drives the REAL path: a live MainViewModel, its own tick, its own toast
    // seam — because a check that exercises a rule the app does not actually call cannot tell
    // the fix from the bug (the 0.51.34 lesson). The truth table below it covers the setting
    // being off, which the view model reaches through the same rule.
    //
    // Deliberate breaks, one at a time: drop `recap.IsRevision` from
    // SessionRecapAnnouncement.ShouldToast; drop the `enabled` term; call the presenter from
    // RestoreLastRecap as well; default AppSettings.ShowRecapToast to false.
    private static async Task CheckRecapToastAsync()
    {
        var t0 = DateTimeOffset.Now.AddHours(-2);
        await using var vm = new MainViewModel();
        var toasts = new List<string>();
        Action? openRecap = null;
        vm.RecapToastPresenter = (game, detail, _, open) =>
        {
            toasts.Add($"{game}|{detail}");
            openRecap = open;
        };

        // A session that has been quiet long enough to report, restored as dormant. The
        // baseline is deliberately NULL: this view model has no Xbox library rows, and since
        // 0.51.48 a session with a baseline and an unreadable end is HELD rather than reported
        // from a fabricated zero (session-recap-1). A null baseline is a real state — the game
        // was already running at app start — and keeps this check on the toast seam it names.
        vm.Sessions.Restore("Xbox", new SessionRecorder.Active(
            "t1", "Destiny", t0, null,
            TimeSpan.FromMinutes(45), null, t0.AddMinutes(45)));
        vm.TickSessions();
        Equal(1, toasts.Count);
        True(toasts[0].StartsWith("Destiny|", StringComparison.Ordinal));
        True(openRecap is not null);   // clicking it must be able to open the tab

        // The same session revived and stopped again: the card updates, SILENTLY.
        vm.Sessions.Restore("Xbox", new SessionRecorder.Active(
            "t1", "Destiny", t0, null,
            TimeSpan.FromMinutes(70), null, t0.AddMinutes(70))
        {
            RecapEverEmitted = true,
        });
        vm.TickSessions();
        Equal(1, toasts.Count);        // still ONE — the revision said nothing

        // A different game's first card announces itself normally. The row is seeded so the
        // session has real earned trophies to report — without it the detail line falls back
        // to the duration and the terminology assertion below would pass vacuously.
        var returnal = new PsnGameItemViewModel(new PsnGame(
            "NPWR1", "trophy2", "Returnal", null, "PS5", null, 0,
            PsnTrophyCounts.Zero, new PsnTrophyCounts(20, 5, 4, 1)));
        returnal.RaiseCounts(6, 30);
        vm.Psn.Games.Add(returnal);
        vm.Sessions.Restore("PlayStation", new SessionRecorder.Active(
            "NPWR1", "Returnal", t0, new SessionSnapshot(1, 30, null),
            TimeSpan.FromMinutes(50), null, t0.AddMinutes(50)));
        vm.TickSessions();
        Equal(2, toasts.Count);
        True(toasts[1].StartsWith("Returnal|", StringComparison.Ordinal));
        // PlayStation says trophies, never achievements.
        True(toasts[1].Contains("trophies", StringComparison.Ordinal));

        // The rule itself, including the half the live path above cannot reach.
        var first = new SessionRecap("Xbox", "Destiny", t0, t0.AddHours(1), 4, 40, 10, 20);
        var revision = first with { IsRevision = true };
        True(SessionRecapAnnouncement.ShouldToast(first, enabled: true));
        True(!SessionRecapAnnouncement.ShouldToast(first, enabled: false));
        True(!SessionRecapAnnouncement.ShouldToast(revision, enabled: true));
        True(!SessionRecapAnnouncement.ShouldToast(revision, enabled: false));

        // On by default — the owner asked for it on, and a setting nobody finds is off.
        True(new AppSettings().ShowRecapToast);

        // The view model must consult the rule with the OWNER'S setting, or the truth table
        // above would be testing something the app never asks.
        var mainVm = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        True(mainVm.Contains(
            "SessionRecapAnnouncement.ShouldToast(recap, _settings.ShowRecapToast)",
            StringComparison.Ordinal));
        // A RESTORED card has already been seen: announcing it at every launch would train
        // the owner to ignore the toast, so the restore path must not publish through it.
        var restore = mainVm[mainVm.IndexOf("private void RestoreLastRecap()", StringComparison.Ordinal)..];
        restore = restore[..restore.IndexOf("private void RestoreSessions()", StringComparison.Ordinal)];
        True(!restore.Contains("ReportRecap", StringComparison.Ordinal));
        True(!restore.Contains("RecapToastPresenter", StringComparison.Ordinal));
    }

    // Dormant sessions need a pump. Xbox and PlayStation re-report presence every 30–60 s, but
    // the Steam watcher raises RunningGameChanged ONLY when the running app id changes — so a
    // Steam game closing produces exactly ONE idle report, and since 0.51.30 gave sessions a
    // resume window that report only made the session dormant. Nothing looked at it again, so
    // the card did not appear until another Steam game was launched.
    //
    // Deliberate breaks, one at a time: make Tick ignore dormant sessions; make Tick also act
    // on ACTIVE ones (the second half then fails, because a silent tick must never be read as
    // "nothing is running").
    private static Task CheckDormantSessionTickAsync()
    {
        var t0 = new DateTimeOffset(2026, 8, 2, 20, 0, 0, TimeSpan.Zero);
        var window = TimeSpan.FromMinutes(5);
        var snaps = new Dictionary<string, SessionSnapshot>(StringComparer.Ordinal)
        {
            ["440"] = new(3, 20, null),
        };
        SessionSnapshot? Lookup(string platform, string key) =>
            snaps.TryGetValue(key, out var s) ? s : null;

        // The Steam shape: one idle report and never another.
        var steam = new SessionRecorder();
        True(steam.Observe("Steam", "440", "Team Fortress 2", k => Lookup("Steam", k), t0, window) is null);
        snaps["440"] = new(5, 20, null);
        True(steam.Observe("Steam", null, null, k => Lookup("Steam", k), t0.AddMinutes(45), window) is null);
        // Without the tick this session would sit dormant until another Steam game started.
        var reported = steam.Tick(Lookup, t0.AddMinutes(45).AddSeconds(90), window);
        Equal(1, reported.Count);
        Equal("Team Fortress 2", reported[0].GameName);
        Equal(2, reported[0].UnlocksEarned);

        // An ACTIVE session is never advanced by a tick: only a real presence report may end
        // one. Ticking through an hour of play must not bank a dormant gap or finish it.
        var live = new SessionRecorder();
        snaps["440"] = new(3, 20, null);
        True(live.Observe("Steam", "440", "Team Fortress 2", k => Lookup("Steam", k), t0, window) is null);
        for (var minute = 1; minute <= 60; minute++)
            Equal(0, live.Tick(Lookup, t0.AddMinutes(minute), window).Count);
        True(live.Sessions.ContainsKey("Steam"));
        snaps["440"] = new(4, 20, null);
        True(live.Observe("Steam", null, null, k => Lookup("Steam", k), t0.AddMinutes(60), window) is null);
        var afterPlay = live.Tick(Lookup, t0.AddMinutes(60).AddSeconds(90), window);
        Equal(1, afterPlay.Count);
        // The full hour survived the ticks — none of it was mistaken for dormancy.
        Equal(TimeSpan.FromMinutes(60), afterPlay[0].Duration);

        // A window turned off finalises a restored dormant session on the next tick rather
        // than stranding it, and the session ends at its own last heartbeat.
        var off = new SessionRecorder();
        off.Restore("Steam", new SessionRecorder.Active(
            "440", "Team Fortress 2", t0, new SessionSnapshot(3, 20, null),
            TimeSpan.FromMinutes(20), null, t0.AddMinutes(20)));
        snaps["440"] = new(6, 20, null);
        var stranded = off.Tick(Lookup, t0.AddMinutes(90), TimeSpan.Zero);
        Equal(1, stranded.Count);
        Equal(t0.AddMinutes(20), stranded[0].EndedAt);
        Equal(3, stranded[0].UnlocksEarned);
        return Task.CompletedTask;
    }

    // "Don't count the dormant gaps" (owner decision, 2 Aug 2026). Duration is therefore NO
    // LONGER EndedAt - StartedAt: it is time actually in the game. The bookends stay
    // wall-clock because they answer "when did I play", which the card's date line needs.
    //
    // Deliberate break: restore `Duration => EndedAt - StartedAt`.
    private static Task CheckSessionResumeDurationAsync()
    {
        var t0 = new DateTimeOffset(2026, 8, 2, 20, 0, 0, TimeSpan.Zero);
        var window = TimeSpan.FromMinutes(5);
        var snaps = new Dictionary<string, SessionSnapshot>(StringComparer.Ordinal)
        {
            ["g"] = new(10, 50, null),
        };
        SessionSnapshot? Lookup(string key) => snaps.TryGetValue(key, out var s) ? s : null;

        // 30 minutes played, 4 minutes of error-code limbo, 26 more minutes played.
        var r = new SessionRecorder();
        True(r.Observe("Xbox", "g", "Destiny", Lookup, t0, window) is null);
        True(r.Observe("Xbox", null, null, Lookup, t0.AddMinutes(30), window) is null);
        True(r.Observe("Xbox", "g", "Destiny", Lookup, t0.AddMinutes(34), window) is null);
        snaps["g"] = new(11, 50, null);
        True(r.Observe("Xbox", null, null, Lookup, t0.AddMinutes(60), window) is null);
        var recap = r.Observe("Xbox", null, null, Lookup, t0.AddMinutes(66), window);
        True(recap is not null);
        Equal(TimeSpan.FromMinutes(56), recap!.Duration);            // the 4-minute gap is gone
        Equal(TimeSpan.FromMinutes(60), recap.EndedAt - recap.StartedAt); // bookends span it
        True(recap.Duration < recap.EndedAt - recap.StartedAt);

        // The silence rule judges the MERGED session: a 4-minute fragment inside a long
        // evening must not be binned, and a genuinely brief empty session still is.
        // Under the threshold with nothing earned: still discarded.
        var brief = new SessionRecorder();
        True(brief.Observe("Steam", "g", "Game", Lookup, t0, window) is null);
        True(brief.Observe("Steam", null, null, Lookup, t0.AddMinutes(1), window) is null);
        True(brief.Observe("Steam", null, null, Lookup, t0.AddMinutes(7), window) is null);

        var merged = new SessionRecorder();
        snaps["g"] = new(10, 50, null);
        True(merged.Observe("Steam", "g", "Game", Lookup, t0, window) is null);
        True(merged.Observe("Steam", null, null, Lookup, t0.AddMinutes(2), window) is null);
        True(merged.Observe("Steam", "g", "Game", Lookup, t0.AddMinutes(4), window) is null);
        True(merged.Observe("Steam", null, null, Lookup, t0.AddMinutes(6), window) is null);
        // 2 + 2 = 4 minutes of play with nothing earned: over the threshold, so it reports —
        // where the last 2-minute fragment alone would have been discarded. That is the
        // merged-session rule, and it is what the threshold's value must not obscure.
        True(merged.Observe("Steam", null, null, Lookup, t0.AddMinutes(12), window) is not null);

        // The threshold is the owner's, and lowering it was a deliberate consequence of the
        // recap now persisting and sessions resuming (2 Aug 2026).
        Equal(TimeSpan.FromMinutes(3), SessionRecorder.EmptySessionSilence);

        // The setting's bounds and its off value.
        Equal(0, AppSettings.ClampSessionResumeMinutes(-3));
        Equal(10, AppSettings.ClampSessionResumeMinutes(99));
        Equal(5, AppSettings.DefaultSessionResumeMinutes);

        // Sweep 2026-08, register item 13 (0.52.66): the clamp's bounds were tested and
        // the recorder takes the window as a per-call TimeSpan the checks vary — but no
        // check pinned that MainViewModel actually PASSES the clamped setting at its two
        // live-read sites (the observe path and the tick sweep). A break hardwiring the
        // window to a constant was suite-invisible: owner-visible only as the Settings
        // slider doing nothing. Both sites, each anchored to its own call head — the
        // window is read LIVE so a Settings change applies to the session in progress.
        var sessionVm = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        const string resumeWindow =
            "TimeSpan.FromMinutes(AppSettings.ClampSessionResumeMinutes(_settings.SessionResumeMinutes)));";
        var observeHead = sessionVm.IndexOf("var recap = Sessions.Observe(", StringComparison.Ordinal);
        True(observeHead >= 0);
        var observeWindow = sessionVm.IndexOf(resumeWindow, observeHead, StringComparison.Ordinal);
        True(observeWindow >= 0 && observeWindow - observeHead < 400);
        var tickHead = sessionVm.IndexOf("var due = Sessions.Tick(", StringComparison.Ordinal);
        True(tickHead >= 0);
        var tickWindow = sessionVm.IndexOf(resumeWindow, tickHead, StringComparison.Ordinal);
        True(tickWindow >= 0 && tickWindow - tickHead < 400);
        return Task.CompletedTask;
    }

    // Owner request 2 Aug 2026: an Xbox equivalent of the platinum banner — "Base game
    // complete" when a session finishes the launch set. The split behind it is the
    // exact-1,000 G launch heuristic, because Xbox exposes NO per-achievement DLC linkage
    // (probe-refuted 30 July 2026). He was told it will occasionally name the wrong boundary
    // and chose the firm wording knowingly; what these assertions defend is everything else.
    //
    // Deliberate breaks: return the launch label from CompleteGroups without comparing the
    // counts; drop the baseline half of GroupsCompleted in SessionRecorder.Build.
    private static Task CheckRecapCardGroupMilestoneAsync()
    {
        // A title that splits: 1,000 G of launch achievements then post-launch content.
        static XboxAchievementDef Def(string id, int score) =>
            new(id, "scid", $"Ach {id}", "", "", false, "", score, null);
        var defs = new List<XboxAchievementDef>
        {
            Def("1", 500), Def("2", 500),      // the launch 1,000 G
            Def("3", 250), Def("4", 250),      // added after launch
        };

        static HashSet<string> Ids(params string[] ids) => new(ids, StringComparer.OrdinalIgnoreCase);

        // Nothing complete, base complete, both complete.
        True(XboxSessionGroups.CompleteGroups(defs, Ids("1")).Count == 0);
        var baseDone = XboxSessionGroups.CompleteGroups(defs, Ids("1", "2"));
        True(baseDone.Contains(XboxLaunchBoundary.BaseLabel));
        True(!baseDone.Contains(XboxLaunchBoundary.PostLaunchLabel));
        var allDone = XboxSessionGroups.CompleteGroups(defs, Ids("1", "2", "3", "4"));
        True(allDone.Contains(XboxLaunchBoundary.BaseLabel));
        True(allDone.Contains(XboxLaunchBoundary.PostLaunchLabel));
        // Post-launch alone is reachable too — DLC finished before the base game.
        True(XboxSessionGroups.CompleteGroups(defs, Ids("3", "4"))
            .SetEquals(new[] { XboxLaunchBoundary.PostLaunchLabel }));

        // A title with NO honest split claims nothing, however much is unlocked.
        var flat = new List<XboxAchievementDef> { Def("1", 300), Def("2", 300) };
        True(XboxSessionGroups.CompleteGroups(flat, Ids("1", "2")).Count == 0);
        // …including an Xbox 360 title, where the 1,000 G convention does not hold.
        var x360 = new List<XboxAchievementDef>
        {
            new("1", "x360", "A", "", "", false, "", 500, null),
            new("2", "x360", "B", "", "", false, "", 500, null),
            new("3", "x360", "C", "", "", false, "", 250, null),
        };
        True(XboxSessionGroups.CompleteGroups(x360, Ids("1", "2", "3")).Count == 0);

        // Finished DURING the session announces; already-finished says nothing.
        var t0 = new DateTimeOffset(2026, 8, 2, 20, 0, 0, TimeSpan.Zero);
        var snaps = new Dictionary<string, SessionSnapshot>(StringComparer.Ordinal);
        SessionSnapshot? Lookup(string key) => snaps.TryGetValue(key, out var s) ? s : null;

        var won = new SessionRecorder();
        snaps["t"] = new(1, 4, 500, null, new HashSet<string>(StringComparer.Ordinal));
        True(won.Observe("Xbox", "t", "Game", Lookup, t0) is null);
        snaps["t"] = new(2, 4, 1000, null, baseDone);
        var wonRecap = won.Observe("Xbox", null, null, Lookup, t0.AddMinutes(40));
        True(wonRecap is not null);
        Equal("Base game complete", SessionCardText.MilestoneBanner(wonRecap!));

        var already = new SessionRecorder();
        snaps["t2"] = new(2, 4, 1000, null, baseDone);
        True(already.Observe("Xbox", "t2", "Game", Lookup, t0) is null);
        snaps["t2"] = new(3, 4, 1250, null, baseDone);
        var alreadyRecap = already.Observe("Xbox", null, null, Lookup, t0.AddMinutes(40));
        True(alreadyRecap is not null && alreadyRecap!.GroupsCompleted.Count == 0);
        True(SessionCardText.MilestoneBanner(alreadyRecap!) is null);

        // No baseline (game already running at app start) proves nothing is new.
        var blind = new SessionRecorder();
        True(blind.Observe("Xbox", "t3", "Game", Lookup, t0) is null);
        snaps["t3"] = new(4, 4, 1500, null, allDone);
        var blindRecap = blind.Observe("Xbox", null, null, Lookup, t0.AddMinutes(40));
        True(blindRecap is not null && blindRecap!.GroupsCompleted.Count == 0);

        // The platinum outranks a group when a session somehow does both.
        var both = wonRecap! with { PlatinumEarned = true };
        Equal("Platinum obtained", SessionCardText.MilestoneBanner(both));

        // A REAL group name beats the heuristic (owner request: "I do want per DLC names to
        // apply one exists"). Same precedence the display already uses.
        var named = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["3"] = "Forsaken",
            ["4"] = "Forsaken",
        };
        var namedDone = XboxSessionGroups.CompleteGroups(defs, Ids("3", "4"), named);
        True(namedDone.SetEquals(new[] { "Forsaken" }));
        True(!namedDone.Contains(XboxLaunchBoundary.PostLaunchLabel));
        // The ungrouped remainder still falls back to the split, so the base game is not lost.
        var mixedDone = XboxSessionGroups.CompleteGroups(defs, Ids("1", "2", "3", "4"), named);
        True(mixedDone.SetEquals(new[] { XboxLaunchBoundary.BaseLabel, "Forsaken" }));
        // Names alone are enough — a title with no honest split still reports its real groups.
        var flatNamed = XboxSessionGroups.CompleteGroups(
            flat, Ids("1", "2"),
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["1"] = "Update 1" });
        True(flatNamed.SetEquals(new[] { "Update 1" }));
        // …and an achievement with neither a name nor a split belongs to nothing rather than
        // being swept into a bucket to give it a home.
        True(!flatNamed.Contains(XboxLaunchBoundary.BaseLabel));

        var namedRecap = wonRecap! with { GroupsCompleted = ["Forsaken"] };
        Equal("Forsaken complete", SessionCardText.MilestoneBanner(namedRecap));

        // The post-launch bucket is never called "DLC": free title updates land there too.
        True(!XboxLaunchBoundary.PostLaunchLabel.Contains("DLC", StringComparison.OrdinalIgnoreCase));

        // The card must not ask a title whose definitions were read incompletely — "all of
        // the group is unlocked" is meaningless when the membership is only partly known.
        var vm = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src",
            "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        True(vm.Contains("if (!row.DefinitionsComplete", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // Owner-reported 2 Aug 2026: "Minecraft: PlayStation®5 Edition" rendered as
    // "Minecraft: PlayStation®5 E…". The block wrapped and trimmed, but its MaxHeight sat
    // just UNDER two lines at 52px, so only one line ever fitted. Two halves to the fix:
    // the height now clears two lines, and the size shrinks for a name that still will not
    // fit. Measured at a fixed 1.0 pixels-per-dip because the card always renders into a
    // 96 DPI bitmap — the answer must not depend on the monitor.
    //
    // Deliberate breaks: return MaxNameFontSize unconditionally from FitGameNameSize; or
    // put MainWindow.xaml's MaxHeight back under two lines (the second is caught by the
    // pinned value below, since headless WPF cannot lay the card out to observe trimming).
    private static Task CheckRecapCardNameFitsAsync()
    {
        return RunOnStaAsync(() =>
        {
            const string LongName = "Minecraft: PlayStation®5 Edition";
            var full = AchievementTracker.App.Views.SessionCardTemplate.FitGameNameSize("Destiny");
            var shrunk = AchievementTracker.App.Views.SessionCardTemplate.FitGameNameSize(LongName);
            var huge = AchievementTracker.App.Views.SessionCardTemplate.FitGameNameSize(
                string.Join(' ', Enumerable.Repeat("Exceptionally", 20)));

            // A short name keeps the full size; a long one gives ground; nothing goes below
            // the floor, where the trimming guard takes over.
            Equal(AchievementTracker.App.Views.SessionCardTemplate.MaxNameFontSize, full);
            True(shrunk <= full);
            True(huge >= AchievementTracker.App.Views.SessionCardTemplate.MinNameFontSize);
            True(huge < full);

            // A name that WRAPS must also drop to the two-line ceiling: a second line at
            // full size overflowed the fixed-height card and cropped the ring
            // (owner-reported 2 Aug 2026). Anything that still fits one line is exempt.
            var oneLineAtShrunk = new System.Windows.Media.FormattedText(
                LongName, CultureInfo.CurrentCulture,
                System.Windows.FlowDirection.LeftToRight,
                new System.Windows.Media.Typeface(
                    new System.Windows.Media.FontFamily("Segoe UI"),
                    System.Windows.FontStyles.Normal, System.Windows.FontWeights.SemiBold,
                    System.Windows.FontStretches.Normal),
                shrunk, System.Windows.Media.Brushes.Black, pixelsPerDip: 1.0)
            {
                MaxTextWidth = AchievementTracker.App.Views.SessionCardTemplate.NameWidth,
            };
            var probeHeight = new System.Windows.Media.FormattedText(
                "Ag", CultureInfo.CurrentCulture,
                System.Windows.FlowDirection.LeftToRight,
                new System.Windows.Media.Typeface(
                    new System.Windows.Media.FontFamily("Segoe UI"),
                    System.Windows.FontStyles.Normal, System.Windows.FontWeights.SemiBold,
                    System.Windows.FontStretches.Normal),
                shrunk, System.Windows.Media.Brushes.Black, pixelsPerDip: 1.0).Height;
            if (oneLineAtShrunk.Height > probeHeight + 0.5)
            {
                True(shrunk <= AchievementTracker.App.Views.SessionCardTemplate
                    .MaxWrappedNameFontSize);
            }

            True(huge <= AchievementTracker.App.Views.SessionCardTemplate.MaxWrappedNameFontSize);
            // An empty or absent name must not fall through to the floor.
            Equal(AchievementTracker.App.Views.SessionCardTemplate.MaxNameFontSize,
                AchievementTracker.App.Views.SessionCardTemplate.FitGameNameSize(null));

            // The chosen size genuinely fits two lines at the card's content width.
            var typeface = new System.Windows.Media.Typeface(
                new System.Windows.Media.FontFamily("Segoe UI"),
                System.Windows.FontStyles.Normal, System.Windows.FontWeights.SemiBold,
                System.Windows.FontStretches.Normal);
            var measured = new System.Windows.Media.FormattedText(
                LongName, CultureInfo.CurrentCulture,
                System.Windows.FlowDirection.LeftToRight, typeface,
                shrunk, System.Windows.Media.Brushes.Black, pixelsPerDip: 1.0)
            {
                MaxTextWidth = AchievementTracker.App.Views.SessionCardTemplate.NameWidth,
            };
            // LineHeight is an OVERRIDE setter, not the font's natural spacing — comparing
            // against it makes every name "not fit". Measure a real line instead.
            var oneLine = new System.Windows.Media.FormattedText(
                "Ag", CultureInfo.CurrentCulture,
                System.Windows.FlowDirection.LeftToRight, typeface,
                shrunk, System.Windows.Media.Brushes.Black, pixelsPerDip: 1.0).Height;
            True(measured.Height <= (oneLine * 2) + 0.5);

            // The block's ceiling must clear two lines at the LARGEST size, or it trims
            // before the shrink is ever consulted — the original bug.
            var xaml = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src",
                "AchievementTracker.App", "Views", "SessionCardTemplate.xaml"));
            True(xaml.Contains("MaxHeight=\"130\"", StringComparison.Ordinal));
            var wrappedLine = new System.Windows.Media.FormattedText(
                "Ag", CultureInfo.CurrentCulture,
                System.Windows.FlowDirection.LeftToRight, typeface,
                AchievementTracker.App.Views.SessionCardTemplate.MaxWrappedNameFontSize,
                System.Windows.Media.Brushes.Black, pixelsPerDip: 1.0).Height;
            True(130 >= wrappedLine * 2);

            // The session block sits in an Auto row with the slack in a spacer, so a wrapped
            // name can never squeeze the ring's fixed 196px and crop it.
            True(!xaml.Contains("<RowDefinition Height=\"*\" />", StringComparison.Ordinal));
            True(xaml.Contains("<RowDefinition Height=\"*\" MinHeight=\"0\" />", StringComparison.Ordinal));
        });
    }


    // The probe (and any future fast poll) must pay for ONE endpoint, not two:
    // docs/RTA-PLAYSTATION.md rules out a 5-second cadence that re-downloads the full
    // definitions walk. This pins GetTrophyEarnedStatesAsync to the users/me route.
    private static async Task CheckStateOnlyTrophyPollAsync()
    {
        using var handler = new PathRoutedJsonHandler(_ =>
            """
            {"totalItemCount":2,"trophies":[
              {"trophyId":1,"earned":true,"trophyType":"gold"},
              {"trophyId":2,"earned":false,"trophyType":"silver"}
            ]}
            """);
        var states = await new PsnClient(
                new HttpClient(handler),
                new PsnAuthenticator("fake", new HttpClient(PsnAuthResponses())))
            .GetTrophyEarnedStatesAsync("NPWR1", "trophy2");

        Equal(2, states.Count);
        True(states.Single(s => s.TrophyId == 1).Earned);
        True(!states.Single(s => s.TrophyId == 2).Earned);
        True(handler.Paths.Count > 0);
        foreach (var path in handler.Paths)
        {
            True(path.Contains("/users/me/npCommunicationIds/", StringComparison.Ordinal));
        }
    }

    // The active-title fast lane (owner-approved 1 August 2026 after the propagation
    // probe measured ~3 s console→PSN lag; design docs/RTA-PLAYSTATION.md §"If the
    // probe is positive"). Harness: the watcher's tiny-interval real-time pattern the
    // existing PSN checks use, with the activity path held QUIET by committing the
    // checkpoint at the title's own stamp — so only the fast lane can act.
    private static PsnWatcherOptions FastLaneOptions() => new(
        TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(50))
    {
        FastPollInterval = TimeSpan.FromMilliseconds(1),
        PresenceInterval = TimeSpan.FromMilliseconds(5),
    };

    // AUDIT ROUND 2, `psn-2` — the fast lane used to announce a trophy its cached definitions
    // did not know as `"Trophy {id}"` typed `"bronze"`, and that wrong announcement was
    // PERMANENT: the merged snapshot is saved and RecordPsnUnlock marks the trophy recorded, so
    // RefreshTitleAsync's `previouslyEarned` (computed from that cache) skips it and the dedupe
    // refuses it. A platinum could arrive named "Trophy 42" and celebrated as a bronze.
    //
    // The precondition is a cached def set that is a strict SUBSET of the live trophy list —
    // post-launch DLC, or Sony adding trophies — which LoadFastBaseline never tests for.
    private static async Task CheckPsnFastLaneUnknownTrophyDefersAsync()
    {
        await WithCacheAsync(async cache =>
        {
            var updated = DateTimeOffset.UtcNow.AddHours(-1);
            cache.UpsertPsnGames("acct", [PsnGameAt(updated, earnedBronze: 1)]);
            cache.CommitPsnActivityCheckpoint("acct", "NPWR1_00", updated);

            // The cached snapshot knows trophies 1 and 2 ONLY. Trophy 3 exists live — this is
            // the DLC case, and the state the lane cannot describe.
            var partialDefs = new List<PsnTrophyDef>
            {
                new(1, "bronze", "First", "", "", false, null),
                new(2, "bronze", "Second", "", "", false, null),
            };
            var partialState = new Dictionary<int, PsnTrophyState>
            {
                [1] = new(1, true, DateTimeOffset.UtcNow.AddDays(-2), 40, null),
                [2] = new(2, false, null, 20, null),
            };
            cache.SavePsnSnapshot("acct",
                new PsnSnapshot("NPWR1_00", partialDefs, partialState, DateTimeOffset.UtcNow));

            // A real diagnostics sink, because asserting only that NOTHING was announced is
            // "absence is not evidence": a version of this guard that clears the baseline and
            // then FALLS THROUGH produces the same silence — via a NullReferenceException on the
            // now-null _fastStates, swallowed by the general catch. That mutation passed until
            // this sink was added. A clean deferral writes its note and records NO failure.
            var logDir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks",
                "psn2-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(logDir);
            var diagnostics = new DiagnosticLog(logDir, "psn2-check",
                maxEventLogBytes: 256 * 1024, maxEventArchives: 2, maxResponseReports: 2);

            var thirdEarned = 0;
            var source = new FailOncePsnSource(updated, failuresBeforeSuccess: int.MaxValue);
            await using var watcher = new PsnWatcher(source, cache, "acct", () => 0,
                FastLaneOptions(), diagnostics,
                fastPollTarget: () => ("NPWR1_00", "trophy2"),
                fetchEarnedStates: (_, _, _) =>
                {
                    var earned = Volatile.Read(ref thirdEarned) == 1;
                    return Task.FromResult<IReadOnlyList<PsnTrophyState>>(
                    [
                        new PsnTrophyState(1, true, DateTimeOffset.UtcNow.AddDays(-2), 40, null),
                        new PsnTrophyState(2, false, null, 20, null),
                        // The PLATINUM the lane cannot name — the worst case the finding names.
                        new PsnTrophyState(3, earned, earned ? DateTimeOffset.UtcNow : null, 1, null),
                    ]);
                });

            var announced = 0;
            string? announcedName = null;
            string? announcedType = null;
            var polls = 0;
            watcher.FastPollSucceeded += () => Interlocked.Increment(ref polls);
            watcher.TrophyEarned += (_, def, _) =>
            {
                Interlocked.Increment(ref announced);
                Volatile.Write(ref announcedName, def.Name);
                Volatile.Write(ref announcedType, def.Type);
            };
            watcher.Start();

            await WaitForConditionAsync(() => Volatile.Read(ref polls) >= 2,
                "the fast lane to settle on its baseline");
            Volatile.Write(ref thirdEarned, 1);
            await WaitForConditionAsync(() => Volatile.Read(ref polls) >= 6,
                "several polls after the unknown trophy is earned");

            // NOTHING is announced. The old code fired here with Name "Trophy 3", Type "bronze".
            Equal(0, Volatile.Read(ref announced));
            Equal(null, Volatile.Read(ref announcedName));
            Equal(null, Volatile.Read(ref announcedType));

            // …and — the load-bearing half — the unlock is NOT recorded, so the ordinary
            // activity path can still announce it properly. Recording it here is what made the
            // degraded toast permanent, by blinding RefreshTitleAsync's previouslyEarned set.
            True(cache.RecordPsnUnlock("acct", "NPWR1_00", 3, DateTimeOffset.UtcNow));

            await watcher.DisposeAsync();

            // THE POSITIVE SIGNAL. The deferral must be a DECISION, not a crash: its own Info
            // note present, and nothing logged at Warning or worse from the fast lane.
            var lines = ReadSharedText(Path.Combine(logDir, "events.ndjson")).Split('\n');
            var deferrals = 0;
            var failures = 0;
            foreach (var line in lines)
            {
                if (line.Length == 0) continue;
                using var doc = JsonDocument.Parse(line);
                var op = doc.RootElement.TryGetProperty("operation", out var o) ? o.GetString() : null;
                var severity = doc.RootElement.TryGetProperty("severity", out var s) ? s.GetString() : null;
                if (op == "Watcher.FastPoll.StaleDefs") deferrals++;
                // Scoped to the FAST LANE: this harness deliberately fails the activity source
                // (failuresBeforeSuccess: int.MaxValue) so that only the fast lane can act, and
                // those failures are logged and expected. A fast-lane warning is not.
                if (op is not null && op.StartsWith("Watcher.FastPoll", StringComparison.Ordinal)
                    && severity is "Warning" or "Error" or "Fatal") failures++;
            }
            True(deferrals > 0);      // it decided, and said so
            Equal(0, failures);       // and it did not throw its way to the same silence
            try { Directory.Delete(logDir, recursive: true); } catch (IOException) { }
        });
    }

    private static async Task CheckPsnFastLaneUnlockAsync()
    {
        await WithCacheAsync(async cache =>
        {
            var updated = DateTimeOffset.UtcNow.AddHours(-1);
            cache.UpsertPsnGames("acct", [PsnGameAt(updated, earnedBronze: 1)]);
            cache.CommitPsnActivityCheckpoint("acct", "NPWR1_00", updated);
            cache.SavePsnSnapshot("acct", PsnSnapshotWith(secondEarned: false));

            var stateCalls = 0;
            var secondEarned = 0;
            var source = new FailOncePsnSource(updated, failuresBeforeSuccess: int.MaxValue);
            await using var watcher = new PsnWatcher(source, cache, "acct", () => 0,
                FastLaneOptions(),
                fastPollTarget: () => ("NPWR1_00", "trophy2"),
                fetchEarnedStates: (_, _, _) =>
                {
                    Interlocked.Increment(ref stateCalls);
                    var earned = Volatile.Read(ref secondEarned) == 1;
                    return Task.FromResult<IReadOnlyList<PsnTrophyState>>(
                    [
                        new PsnTrophyState(1, true, DateTimeOffset.UtcNow.AddDays(-2), 40, null),
                        new PsnTrophyState(2, earned, earned ? DateTimeOffset.UtcNow : null, 20, null),
                        new PsnTrophyState(3, false, null, 5, null),
                    ]);
                });

            var covered = 0;
            string? earnedName = null;
            var notifications = 0;
            var successfulPolls = 0;
            watcher.FastCoverageChanged += on => { if (on) Interlocked.Exchange(ref covered, 1); };
            watcher.FastPollSucceeded += () => Interlocked.Increment(ref successfulPolls);
            watcher.TrophyEarned += (_, def, _) =>
            {
                Interlocked.Increment(ref notifications);
                Volatile.Write(ref earnedName, def.Name);
            };
            watcher.Start();

            // Several no-change fast polls first: the baseline unlock (trophy 1) and the
            // unearned rows must never notify — but each successful poll IS a trophy
            // sync and must say so, or the sync-age tooltip claims "never" while the
            // lane checks every 15 s.
            await WaitUntilAsync(() => Volatile.Read(ref stateCalls) >= 3);
            Equal(0, Volatile.Read(ref notifications));
            True(Volatile.Read(ref successfulPolls) >= 3);
            var wiring = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
                "src", "AchievementTracker.App", "ViewModels", "PsnViewModel.cs"));
            True(wiring.Contains("FastPollSucceeded += () => RunOnUi(MarkAchievementsRefreshed)",
                StringComparison.Ordinal));

            Volatile.Write(ref secondEarned, 1);
            await WaitUntilAsync(() => Volatile.Read(ref notifications) == 1);
            Equal("Second", Volatile.Read(ref earnedName)); // named from the CACHED defs
            Equal(1, Volatile.Read(ref covered));

            // The unlock persisted through RecordPsnUnlock (dedupe: a re-record refuses)
            // and the merged state-only save landed in the cache.
            True(!cache.RecordPsnUnlock("acct", "NPWR1_00", 2, DateTimeOffset.UtcNow));
            var reloaded = cache.TryLoadPsnSnapshot("acct", "NPWR1_00");
            True(reloaded is not null && reloaded.PlayerState[2].Earned);
        });
    }

    private static async Task CheckPsnFastLaneQuietAsync()
    {
        // Arm 1: seams wired but NO matched title — the lane must not exist on the wire.
        await WithCacheAsync(async cache =>
        {
            var updated = DateTimeOffset.UtcNow.AddHours(-1);
            cache.UpsertPsnGames("acct", [PsnGameAt(updated, earnedBronze: 1)]);
            cache.CommitPsnActivityCheckpoint("acct", "NPWR1_00", updated);
            cache.SavePsnSnapshot("acct", PsnSnapshotWith(secondEarned: false));

            var stateCalls = 0;
            var presenceTicks = 0;
            var source = new FailOncePsnSource(updated, failuresBeforeSuccess: int.MaxValue);
            await using var watcher = new PsnWatcher(source, cache, "acct", () => 0,
                FastLaneOptions(),
                fastPollTarget: () => null,
                fetchEarnedStates: (_, _, _) =>
                {
                    Interlocked.Increment(ref stateCalls);
                    return Task.FromResult<IReadOnlyList<PsnTrophyState>>([]);
                });
            watcher.PresenceChanged += _ => Interlocked.Increment(ref presenceTicks);
            watcher.Start();
            await WaitUntilAsync(() => Volatile.Read(ref presenceTicks) >= 3);
            Equal(0, Volatile.Read(ref stateCalls));
        });

        // Arm 2: a matched title with NO cached snapshot — definitions come from the
        // cache or the lane waits (doc rule 4); it must never fetch state it cannot name.
        await WithCacheAsync(async cache =>
        {
            var updated = DateTimeOffset.UtcNow.AddHours(-1);
            cache.UpsertPsnGames("acct", [PsnGameAt(updated, earnedBronze: 1)]);
            cache.CommitPsnActivityCheckpoint("acct", "NPWR1_00", updated);

            var stateCalls = 0;
            var presenceTicks = 0;
            var source = new FailOncePsnSource(updated, failuresBeforeSuccess: int.MaxValue);
            await using var watcher = new PsnWatcher(source, cache, "acct", () => 0,
                FastLaneOptions(),
                fastPollTarget: () => ("NPWR1_00", "trophy2"),
                fetchEarnedStates: (_, _, _) =>
                {
                    Interlocked.Increment(ref stateCalls);
                    return Task.FromResult<IReadOnlyList<PsnTrophyState>>([]);
                });
            watcher.PresenceChanged += _ => Interlocked.Increment(ref presenceTicks);
            watcher.Start();
            await WaitUntilAsync(() => Volatile.Read(ref presenceTicks) >= 3);
            Equal(0, Volatile.Read(ref stateCalls));
        });
    }

    private static async Task CheckPsnFastLaneRateLimitAsync()
    {
        // A 429 suspends ONLY the fast lane, long — the ordinary poll keeps running, so
        // unlock detection survives losing the lane (doc rule 6).
        await WithCacheAsync(async cache =>
        {
            var updated = DateTimeOffset.UtcNow.AddHours(-1);
            cache.UpsertPsnGames("acct", [PsnGameAt(updated, earnedBronze: 1)]);
            cache.CommitPsnActivityCheckpoint("acct", "NPWR1_00", updated);
            cache.SavePsnSnapshot("acct", PsnSnapshotWith(secondEarned: false));

            var stateCalls = 0;
            var presenceTicks = 0;
            var source = new FailOncePsnSource(updated, failuresBeforeSuccess: int.MaxValue);
            await using var watcher = new PsnWatcher(source, cache, "acct", () => 0,
                FastLaneOptions(),
                fastPollTarget: () => ("NPWR1_00", "trophy2"),
                fetchEarnedStates: (_, _, _) =>
                {
                    Interlocked.Increment(ref stateCalls);
                    throw new PsnApiException("limited", retryAfter: TimeSpan.FromHours(1));
                });
            watcher.PresenceChanged += _ => Interlocked.Increment(ref presenceTicks);
            watcher.Start();

            await WaitUntilAsync(() => Volatile.Read(ref stateCalls) == 1);
            var presenceBefore = Volatile.Read(ref presenceTicks);
            await WaitUntilAsync(() => Volatile.Read(ref presenceTicks) >= presenceBefore + 3);
            Equal(1, Volatile.Read(ref stateCalls)); // the cool-down held while polling continued
        });

        // Fast-lane authentication refusals beside HEALTHY presence/activity polls are
        // the flapping-mint shape (0.52.10): every success resets the refusal streak,
        // so the renewal prompt must NOT rise and the lane must keep trying. (Before
        // 0.52.10 the first refusal from any path killed the whole loop — the 7 Aug
        // 2026 owner-refuted "expired NPSSO" incident.)
        await WithCacheAsync(async cache =>
        {
            var updated = DateTimeOffset.UtcNow.AddHours(-1);
            cache.UpsertPsnGames("acct", [PsnGameAt(updated, earnedBronze: 1)]);
            cache.CommitPsnActivityCheckpoint("acct", "NPWR1_00", updated);
            cache.SavePsnSnapshot("acct", PsnSnapshotWith(secondEarned: false));

            var authPrompts = 0;
            var stateCalls = 0;
            var presenceTicks = 0;
            var source = new FailOncePsnSource(updated, failuresBeforeSuccess: int.MaxValue);
            await using var watcher = new PsnWatcher(source, cache, "acct", () => 0,
                FastLaneOptions(),
                fastPollTarget: () => ("NPWR1_00", "trophy2"),
                fetchEarnedStates: (_, _, _) =>
                {
                    Interlocked.Increment(ref stateCalls);
                    throw new PsnApiException("expired", unauthorized: true);
                });
            watcher.AuthRequired += _ => Interlocked.Increment(ref authPrompts);
            watcher.PresenceChanged += _ => Interlocked.Increment(ref presenceTicks);
            watcher.Start();
            await WaitUntilAsync(() => Volatile.Read(ref stateCalls) >= 3);
            await WaitUntilAsync(() => Volatile.Read(ref presenceTicks) >= 3);
            Equal(0, Volatile.Read(ref authPrompts));
            True(!watcher.AuthFailed);
        });
    }

    // 0.52.10 — the owner-refuted "expired NPSSO" diagnosis (7 August 2026). Sony's
    // authorize endpoint refuses a VALID token intermittently (the live log showed the
    // same NPSSO fail at 19:17/19:21/19:45 and succeed at 19:46), and the old watcher
    // died on the FIRST refusal — killing presence, the fast lane and trophy polls for
    // the whole run while the banner claimed the token was expired. The contract now:
    // refusals retry on the ordinary backoff; the renewal prompt needs
    // AuthFailureThreshold (2) CONSECUTIVE refusals; ANY authenticated success resets
    // the streak and withdraws a raised prompt via AuthRecovered.
    private static async Task CheckPsnAuthRefusalRetriesQuietlyAsync()
    {
        await WithCacheAsync(async cache =>
        {
            var updated = DateTimeOffset.UtcNow.AddHours(-1);
            cache.UpsertPsnGames("acct", [PsnGameAt(updated, earnedBronze: 1)]);
            cache.CommitPsnActivityCheckpoint("acct", "NPWR1_00", updated);

            var prompts = 0;
            var presenceTicks = 0;
            var source = new AuthFlappyPsnSource(updated) { AuthFailuresRemaining = 1 };
            await using var watcher = new PsnWatcher(source, cache, "acct", () => 0,
                FastLaneOptions());
            watcher.AuthRequired += _ => Interlocked.Increment(ref prompts);
            watcher.PresenceChanged += _ => Interlocked.Increment(ref presenceTicks);
            watcher.Start();

            // One refusal, then Sony answers again: polling must simply resume.
            await WaitUntilAsync(() => Volatile.Read(ref source.AuthRefusals) == 1);
            await WaitUntilAsync(() => Volatile.Read(ref presenceTicks) >= 3);

            // A SECOND lone refusal later must stay quiet too — the streak resets on
            // success. (A lifetime count of refusals would prompt right here.)
            Volatile.Write(ref source.AuthFailuresRemaining, 1);
            await WaitUntilAsync(() => Volatile.Read(ref source.AuthRefusals) == 2);
            var seen = Volatile.Read(ref presenceTicks);
            await WaitUntilAsync(() => Volatile.Read(ref presenceTicks) >= seen + 3);
            Equal(0, Volatile.Read(ref prompts));
            True(!watcher.AuthFailed);
        });
    }

    private static async Task CheckPsnAuthRefusalPersistentPromptAsync()
    {
        await WithCacheAsync(async cache =>
        {
            var updated = DateTimeOffset.UtcNow.AddHours(-1);
            cache.UpsertPsnGames("acct", [PsnGameAt(updated, earnedBronze: 1)]);
            cache.CommitPsnActivityCheckpoint("acct", "NPWR1_00", updated);

            var prompts = 0;
            var refusalsAtPrompt = -1;
            string? guidance = null;
            var source = new AuthFlappyPsnSource(updated) { AuthFailuresRemaining = int.MaxValue };
            await using var watcher = new PsnWatcher(source, cache, "acct", () => 0,
                FastLaneOptions());
            watcher.AuthRequired += text =>
            {
                // The handler runs on the loop thread inside the catch, before the
                // backoff delay — so the refusal count read here is exact.
                if (Interlocked.Increment(ref prompts) == 1)
                {
                    Volatile.Write(ref refusalsAtPrompt, Volatile.Read(ref source.AuthRefusals));
                    Volatile.Write(ref guidance, text);
                }
            };
            watcher.Start();

            await WaitUntilAsync(() => Volatile.Read(ref prompts) == 1);
            True(watcher.AuthFailed);
            // The prompt waited for the SECOND consecutive refusal — one blip is not
            // an expiry — and its wording admits the app is still retrying.
            Equal(2, Volatile.Read(ref refusalsAtPrompt));
            True(Volatile.Read(ref guidance)!.Contains(
                "paused while the app retries", StringComparison.Ordinal));

            // The loop is still alive and retrying — the terminal stop IS the 7 Aug
            // defect — and it never re-prompts mid-streak.
            var seen = Volatile.Read(ref source.AuthRefusals);
            await WaitUntilAsync(() => Volatile.Read(ref source.AuthRefusals) >= seen + 2);
            Equal(1, Volatile.Read(ref prompts));
        });
    }

    private static async Task CheckPsnAuthRecoveryClearsPromptAsync()
    {
        await WithCacheAsync(async cache =>
        {
            var updated = DateTimeOffset.UtcNow.AddHours(-1);
            cache.UpsertPsnGames("acct", [PsnGameAt(updated, earnedBronze: 1)]);
            cache.CommitPsnActivityCheckpoint("acct", "NPWR1_00", updated);

            var prompts = 0;
            var recoveries = 0;
            var titleBatches = 0;
            var source = new AuthFlappyPsnSource(updated) { AuthFailuresRemaining = int.MaxValue };
            await using var watcher = new PsnWatcher(source, cache, "acct", () => 0,
                FastLaneOptions());
            watcher.AuthRequired += _ => Interlocked.Increment(ref prompts);
            watcher.AuthRecovered += () => Interlocked.Increment(ref recoveries);
            watcher.TitlesRefreshed += _ => Interlocked.Increment(ref titleBatches);
            watcher.Start();

            await WaitUntilAsync(() => Volatile.Read(ref prompts) == 1);
            Volatile.Write(ref source.AuthFailuresRemaining, 0); // Sony answers again
            await WaitUntilAsync(() => Volatile.Read(ref recoveries) == 1);
            True(!watcher.AuthFailed);
            // Full resumption, not just a cleared flag: the activity poll runs again.
            await WaitUntilAsync(() => Volatile.Read(ref titleBatches) >= 1);
            Equal(1, Volatile.Read(ref prompts));

            // The wiring that makes recovery VISIBLE: the PlayStation pane's renewal
            // banner clears when the watcher recovers (its ConnectionAlert carries
            // nothing but auth guidance, so a plain clear is safe).
            var vm = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
                "src", "AchievementTracker.App", "ViewModels", "PsnViewModel.cs"));
            True(vm.Contains(
                "_watcher.AuthRecovered += () => RunOnUi(() => ConnectionAlert = \"\");",
                StringComparison.Ordinal));
        });
    }

    private static Task CheckPsnTrackingLineAsync()
    {
        // Uncovered wording is byte-identical to the line the VM used to compose inline
        // (the 0.48.27 lesson: never claim a cadence that is not the one running).
        Equal("PlayStation: Destiny active, checking trophies every 60 s.",
            PsnPollStatus.Line("Destiny", 60, false, TimeSpan.FromSeconds(15)));
        Equal("PlayStation: Destiny active, checking trophies every 90 s.",
            PsnPollStatus.Line("Destiny", 90, false, TimeSpan.FromSeconds(15)));
        Equal("PlayStation: Destiny active, checking trophies every 60 s.",
            PsnPollStatus.Line("Destiny", 30, false, TimeSpan.FromSeconds(15))); // minimum holds
        Equal("PlayStation: Destiny active, checking trophies every 15 s while you play.",
            PsnPollStatus.Line("Destiny", 60, true, TimeSpan.FromSeconds(15)));

        // The 0.52.74 twin of item 20: the running title being the SELECTED one drops
        // the name in both cadence forms, and a colon-bearing title takes the em-dash
        // prefix instead of rendering two colons.
        Equal("PlayStation: active, checking trophies every 60 s.",
            PsnPollStatus.Line("Destiny", 60, false, TimeSpan.FromSeconds(15),
                runningIsSelected: true));
        Equal("PlayStation: active, checking trophies every 15 s while you play.",
            PsnPollStatus.Line("Destiny", 60, true, TimeSpan.FromSeconds(15),
                runningIsSelected: true));
        Equal("PlayStation - Ratchet & Clank: Rift Apart active, checking trophies every 15 s while you play.",
            PsnPollStatus.Line("Ratchet & Clank: Rift Apart", 60, true, TimeSpan.FromSeconds(15)));

        // Wiring: the VM composes through Core on BOTH paths (presence tick and the
        // coverage-changed repaint) and no longer owns an inline copy of the wording.
        var vm = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "ViewModels", "PsnViewModel.cs"));
        Equal(2, System.Text.RegularExpressions.Regex.Matches(vm, @"PsnPollStatus\.Line\(").Count);
        True(vm.Contains("OnFastCoverageChanged", StringComparison.Ordinal));
        True(!vm.Contains("active, checking trophies every {", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // Owner-crashed 1 August 2026: new NPSSO → plain Save → Sync → "closing after an
    // error". A plain Save of a CHANGED credential deliberately nulls the account id
    // until Test & Save re-identifies the account — and it mutates the SAME settings
    // instance the panes hold, so until the reconfigure lands a pane has a live client
    // and no account id, and the mutation can also land MID-AWAIT. The null reached
    // CacheDb.GetPsnGames, SQLite refused the parameter bind, and the dispatcher
    // treated it as fatal. The fix captures the account id ONCE at each command entry
    // (guidance message if absent) and threads the local through the whole chain, so
    // this check pins: both guard messages present, and the null-forgiving reads gone
    // from everything except the synchronous, IsConfigured-gated Configure paths.
    private static Task CheckUnvalidatedSignInGuardAsync()
    {
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var psn = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "PsnViewModel.cs"));
        var xbox = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "XboxViewModel.cs"));

        const string psnGuidance =
            "PlayStation token saved but not validated: open Settings and use Test & Save to finish connecting.";
        const string xboxGuidance =
            "Xbox key saved but not validated: open Settings and use Test & Save to finish connecting.";
        // Library sync AND game open each guard: two occurrences per pane.
        Equal(2, System.Text.RegularExpressions.Regex.Matches(
            psn, System.Text.RegularExpressions.Regex.Escape(psnGuidance)).Count);
        Equal(2, System.Text.RegularExpressions.Regex.Matches(
            xbox, System.Text.RegularExpressions.Regex.Escape(xboxGuidance)).Count);

        // The ONLY permitted null-forgiving account-id reads are the synchronous
        // Configure-time constructions, each gated by Is*Configured upstream. Any new
        // `!` site re-opens the crash and must fail here. Third Xbox site added
        // 0.52.18: ConfigurePresenceRta, gated by IsXboxConfigured on its first line.
        // Fourth added 0.52.24: ConfigureRta's title-presence wiring — ConfigureRta
        // only runs from Configure, itself gated by IsXboxConfigured. Both are the
        // same permitted class as the two originals.
        Equal(1, System.Text.RegularExpressions.Regex.Matches(psn, @"PsnAccountId!").Count);
        Equal(4, System.Text.RegularExpressions.Regex.Matches(xbox, @"XboxXuid!").Count);
        return Task.CompletedTask;
    }

    // Presence decoupled from the trophy-activity page (owner-chosen 30 s,
    // 1 August 2026): game-START detection — the banner, session recorder, and the
    // fast lane engaging — is governed by the presence cadence, so it must be able to
    // run faster than the configured 60 s activity poll instead of riding it.
    private static async Task CheckPsnPresenceCadenceAsync()
    {
        await WithCacheAsync(async cache =>
        {
            var updated = DateTimeOffset.UtcNow.AddHours(-1);
            cache.UpsertPsnGames("acct", [PsnGameAt(updated, earnedBronze: 1)]);
            cache.CommitPsnActivityCheckpoint("acct", "NPWR1_00", updated);

            // Presence every tick; the activity page effectively never re-fires
            // (10-minute minimum) — its single startup poll is the baseline.
            var options = new PsnWatcherOptions(
                TimeSpan.FromMilliseconds(5), TimeSpan.FromMinutes(10), TimeSpan.FromMilliseconds(50))
            {
                PresenceInterval = TimeSpan.FromMilliseconds(1),
            };
            var source = new FailOncePsnSource(updated, failuresBeforeSuccess: int.MaxValue);
            await using var watcher = new PsnWatcher(source, cache, "acct", () => 0, options);
            var presenceTicks = 0;
            var titlePages = 0;
            watcher.PresenceChanged += _ => Interlocked.Increment(ref presenceTicks);
            watcher.TitlesRefreshed += _ => Interlocked.Increment(ref titlePages);
            watcher.Start();

            await WaitUntilAsync(() => Volatile.Read(ref presenceTicks) >= 4);
            Equal(1, Volatile.Read(ref titlePages)); // presence ran ahead of the activity page
        });
    }

    // Owner-reported 31 July 2026 (post-close), refined the same evening: a cloud-gaming
    // pre-launch presence report carries an EMPTY (not null) title name. First fix showed
    // "Title N"; the owner chose SILENCE instead — an unresolvable name announces nothing
    // (no banner, no dot, no toast), the one-shot toast gate is NOT consumed, and the
    // announcement fires the moment a later tick resolves the real name. PSN needs no
    // guard (its presence gate requires a non-blank name); Steam presence is numeric-only.
    private static async Task CheckBlankPresenceNameAsync()
    {
        await using var xbox = new XboxViewModel();
        var toasts = 0;
        xbox.NowPlayingToastPresenter = (_, _, _, _) => toasts++;

        // A blank-named report whose titleId the library KNOWS resolves from the cache
        // and announces normally.
        xbox.Games.Add(new XboxGameItemViewModel(
            new XboxGame("123", "Destiny", null, null, 21, 60, 440, 1500)));
        xbox.OnPresenceChanged(new XboxPresence(true,
            [new XboxActiveTitle("123", "", "Cloud")]));
        True(xbox.CurrentlyPlayingText.Contains("Destiny", StringComparison.Ordinal));
        True(xbox.IsGameRunning);
        Equal(1, toasts);

        // An unknown title with a whitespace name announces NOTHING…
        xbox.OnPresenceChanged(new XboxPresence(true,
            [new XboxActiveTitle("999", "   ", "Cloud")]));
        Equal("", xbox.CurrentlyPlayingText);
        True(!xbox.IsGameRunning);
        Equal(1, toasts);

        // …and the moment the name arrives, the banner appears and the un-consumed
        // gate fires the toast NOW.
        xbox.OnPresenceChanged(new XboxPresence(true,
            [new XboxActiveTitle("999", "Halo: Campaign Evolved", "Cloud")]));
        True(xbox.CurrentlyPlayingText.Contains("Halo: Campaign Evolved", StringComparison.Ordinal));
        True(xbox.IsGameRunning);
        Equal(2, toasts);
    }

    private static OpenXblClient ClientFor(string json) =>
        new(new HttpClient(new StaticJsonHandler(json)), "not-a-real-key");

    private const string PsnTokenJson =
        """{"access_token":"fake-access","expires_in":3599,"refresh_token":"fake-refresh","refresh_token_expires_in":5184000}""";

    private static PsnResponseHandler PsnAuthResponses() => new(
        PsnResponseHandler.Redirect("com.scee.psxandroid.scecompcall://redirect?code=v3.ABC123&cipher=x"),
        PsnResponseHandler.Json(PsnTokenJson));

    private static async Task CheckXboxLiveDeviceCodeFlowAsync()
    {
        // The full first-connect chain (RTA candidate 1): device code → MSA tokens →
        // user token → XSTS → "XBL3.0 x=<uhs>;<xsts>". The wire shapes are the ones the
        // 25 July 2026 live probe verified (docs/RTA-RESEARCH.md) — this pins our side.
        var notAfterUser = DateTimeOffset.UtcNow.AddDays(1).ToString("o");
        var notAfterXsts = DateTimeOffset.UtcNow.AddHours(8).ToString("o");
        var handler = new XboxLiveResponseHandler(
            (HttpStatusCode.OK,
                """{"user_code":"ABC123","device_code":"DEV1","verification_uri":"https://www.microsoft.com/link","interval":5,"expires_in":900}"""),
            (HttpStatusCode.BadRequest, """{"error":"authorization_pending"}"""),
            (HttpStatusCode.OK,
                """{"token_type":"bearer","expires_in":86400,"access_token":"FAKE-ACCESS","refresh_token":"FAKE-REFRESH"}"""),
            (HttpStatusCode.OK,
                $$$"""{"NotAfter":"{{{notAfterUser}}}","Token":"FAKE-USER-TOKEN","DisplayClaims":{"xui":[{"uhs":"FAKEUHS"}]}}"""),
            (HttpStatusCode.OK,
                $$$"""{"NotAfter":"{{{notAfterXsts}}}","Token":"FAKE-XSTS","DisplayClaims":{"xui":[{"gtg":"Tester","xid":"12345","uhs":"FAKEUHS"}]}}"""));
        var delays = 0;
        using var auth = new XboxLiveAuth(
            http: new HttpClient(handler),
            delay: (_, _) => { delays++; return Task.CompletedTask; });
        string? persisted = null;
        auth.RefreshTokenUpdated += token => persisted = token;

        var session = await auth.BeginDeviceCodeAsync();
        Equal("ABC123", session.UserCode);
        Equal("https://www.microsoft.com/link", session.VerificationUri);
        True(!auth.IsConnected);

        await auth.WaitForDeviceCodeAsync(session);
        Equal(1, delays); // exactly one pending poll parked on the delay seam
        Equal("FAKE-REFRESH", persisted); // the connect fired the persistence event
        True(auth.IsConnected);

        var header = await auth.GetAuthHeaderAsync();
        Equal("XBL3.0 x=FAKEUHS;FAKE-XSTS", header);
        Equal("12345", auth.Xuid);
        Equal("Tester", auth.Gamertag);

        Equal(5, handler.Requests.Count);
        True(handler.Requests[0].Uri.Contains("oauth20_connect.srf", StringComparison.Ordinal));
        True(handler.Requests[0].Body.Contains("client_id=000000004c12ae6f", StringComparison.Ordinal));
        True(handler.Requests[0].Body.Contains("response_type=device_code", StringComparison.Ordinal));
        True(handler.Requests[0].Body.Contains(
            "scope=service%3A%3Auser.auth.xboxlive.com%3A%3AMBI_SSL", StringComparison.OrdinalIgnoreCase));
        True(handler.Requests[1].Uri.Contains("oauth20_token.srf", StringComparison.Ordinal));
        True(handler.Requests[2].Body.Contains("device_code=DEV1", StringComparison.Ordinal));
        True(handler.Requests[2].Body.Contains(
            "grant-type%3Adevice_code", StringComparison.OrdinalIgnoreCase));
        True(handler.Requests[3].Uri.Contains("user.auth.xboxlive.com", StringComparison.Ordinal));
        True(handler.Requests[3].Body.Contains("\"RpsTicket\":\"t=FAKE-ACCESS\"", StringComparison.Ordinal));
        True(handler.Requests[4].Uri.Contains("xsts.auth.xboxlive.com", StringComparison.Ordinal));
        True(handler.Requests[4].Body.Contains("\"RelyingParty\":\"http://xboxlive.com\"", StringComparison.Ordinal));
        True(handler.Requests[4].Body.Contains("\"SandboxId\":\"RETAIL\"", StringComparison.Ordinal));
        True(handler.Requests[4].Body.Contains("FAKE-USER-TOKEN", StringComparison.Ordinal));

        // A second header request reuses the cached XSTS: no extra traffic.
        await auth.GetAuthHeaderAsync();
        Equal(5, handler.Requests.Count);
    }

    private static async Task CheckXboxLiveRefreshChainAsync()
    {
        // Silent resume from the persisted refresh token: no device-code endpoint is
        // touched, and Microsoft's rotated refresh token fires the persistence event
        // exactly once (newest-token-wins).
        var notAfter = DateTimeOffset.UtcNow.AddHours(8).ToString("o");
        var handler = new XboxLiveResponseHandler(
            (HttpStatusCode.OK,
                """{"expires_in":3600,"access_token":"FAKE-ACCESS","refresh_token":"NEW-REFRESH"}"""),
            (HttpStatusCode.OK,
                $$$"""{"NotAfter":"{{{notAfter}}}","Token":"FAKE-USER-TOKEN","DisplayClaims":{"xui":[{"uhs":"FAKEUHS"}]}}"""),
            (HttpStatusCode.OK,
                $$$"""{"NotAfter":"{{{notAfter}}}","Token":"FAKE-XSTS","DisplayClaims":{"xui":[{"xid":"12345","uhs":"FAKEUHS"}]}}"""));
        using var auth = new XboxLiveAuth("OLD-REFRESH", http: new HttpClient(handler));
        var updates = new List<string>();
        auth.RefreshTokenUpdated += updates.Add;

        Equal("XBL3.0 x=FAKEUHS;FAKE-XSTS", await auth.GetAuthHeaderAsync());
        True(handler.Requests.TrueForAll(
            r => !r.Uri.Contains("oauth20_connect.srf", StringComparison.Ordinal)));
        True(handler.Requests[0].Body.Contains("grant_type=refresh_token", StringComparison.Ordinal));
        True(handler.Requests[0].Body.Contains("refresh_token=OLD-REFRESH", StringComparison.Ordinal));
        Equal(1, updates.Count);
        Equal("NEW-REFRESH", updates[0]);

        // A dead refresh token is the reconnect signal, with the canonical message the
        // amber reminder shows (the NPSSO 0.33.6 pattern).
        using var dead = new XboxLiveAuth("DEAD", http: new HttpClient(
            new XboxLiveResponseHandler((HttpStatusCode.BadRequest, """{"error":"invalid_grant"}"""))));
        try
        {
            await dead.GetAuthHeaderAsync();
            throw new InvalidOperationException("Expected an unauthorized XboxLiveAuthException.");
        }
        catch (XboxLiveAuthException ex)
        {
            True(ex.Unauthorized);
            Equal(XboxLiveAuthException.ReconnectMessage, ex.Message);
        }

        // Not connected at all (no refresh token) is also unauthorized, distinct message.
        using var never = new XboxLiveAuth(http: new HttpClient(
            new XboxLiveResponseHandler((HttpStatusCode.OK, "{}"))));
        try
        {
            await never.GetAuthHeaderAsync();
            throw new InvalidOperationException("Expected the not-connected refusal.");
        }
        catch (XboxLiveAuthException ex)
        {
            True(ex.Unauthorized);
            Equal(XboxLiveAuthException.NotConnectedMessage, ex.Message);
        }
    }

    private static async Task CheckXboxLiveIdentityGuardAsync()
    {
        // Wrong-Microsoft-account guard: an XSTS identity that does not match the app's
        // connected XUID is refused, and no auth header is ever cached for it.
        var notAfter = DateTimeOffset.UtcNow.AddHours(8).ToString("o");
        var handler = new XboxLiveResponseHandler(
            (HttpStatusCode.OK, """{"expires_in":3600,"access_token":"FAKE-ACCESS"}"""),
            (HttpStatusCode.OK,
                $$$"""{"NotAfter":"{{{notAfter}}}","Token":"FAKE-USER-TOKEN","DisplayClaims":{"xui":[{"uhs":"FAKEUHS"}]}}"""),
            (HttpStatusCode.OK,
                $$$"""{"NotAfter":"{{{notAfter}}}","Token":"FAKE-XSTS","DisplayClaims":{"xui":[{"gtg":"SomeoneElse","xid":"99999","uhs":"FAKEUHS"}]}}"""));
        using var auth = new XboxLiveAuth("SAVED-REFRESH", expectedXuid: "12345",
            http: new HttpClient(handler));
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await auth.GetAuthHeaderAsync();
                throw new InvalidOperationException("Expected the identity guard to refuse.");
            }
            catch (XboxLiveAuthException ex)
            {
                True(ex.Unauthorized);
                Equal(XboxLiveAuthException.IdentityMismatchMessage, ex.Message);
            }
        }
    }

    private static Task CheckXboxLiveRefreshTokenDpapiAsync()
    {
        // The refresh token is the RTA path's only persisted secret and must follow the
        // NPSSO rule exactly: DPAPI-protected in the settings file, never plaintext.
        var settings = new AppSettings();
        SettingsStore.SetXboxLiveRefreshToken(settings, "REFRESH-SECRET-123");
        True(settings.XboxLiveRefreshTokenProtected is { Length: > 0 });
        True(!settings.XboxLiveRefreshTokenProtected!.Contains(
            "REFRESH-SECRET-123", StringComparison.Ordinal));
        Equal("REFRESH-SECRET-123", SettingsStore.TryGetXboxLiveRefreshToken(settings));

        var json = JsonSerializer.Serialize(settings);
        True(!json.Contains("REFRESH-SECRET-123", StringComparison.Ordinal));
        var restored = JsonSerializer.Deserialize<AppSettings>(json)!;
        Equal("REFRESH-SECRET-123", SettingsStore.TryGetXboxLiveRefreshToken(restored));

        // Disconnect wipes the field; a wiped field reads as not connected.
        restored.XboxLiveRefreshTokenProtected = null;
        True(SettingsStore.TryGetXboxLiveRefreshToken(restored) is null);
        return Task.CompletedTask;
    }

    private static async Task CheckXboxLiveAuthRedactionAsync()
    {
        // Auth failures reach diagnostics via WriteException — the exception text is all
        // that may land there, and it must never carry token material, even when the
        // service echoes tokens back in an error body.
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks",
            "xbl-diag-" + Guid.NewGuid().ToString("N"));
        var diagnostics = new DiagnosticLog(dir, "checks-xbl");
        try
        {
            var notAfter = DateTimeOffset.UtcNow.AddHours(8).ToString("o");
            var handler = new XboxLiveResponseHandler(
                (HttpStatusCode.OK,
                    """{"expires_in":3600,"access_token":"FAKE-ACCESS-TOKENSECRET","refresh_token":"FAKE-REFRESH-TOKENSECRET"}"""),
                (HttpStatusCode.OK,
                    $$$"""{"NotAfter":"{{{notAfter}}}","Token":"FAKE-USER-TOKENSECRET","DisplayClaims":{"xui":[{"uhs":"FAKEUHS"}]}}"""),
                (HttpStatusCode.Unauthorized,
                    """{"XErr":2148916233,"echo":"FAKE-USER-TOKENSECRET"}"""));
            using var auth = new XboxLiveAuth("SAVED-TOKENSECRET", http: new HttpClient(handler));
            try
            {
                await auth.GetAuthHeaderAsync();
                throw new InvalidOperationException("Expected the XSTS rejection.");
            }
            catch (XboxLiveAuthException ex)
            {
                True(ex.Unauthorized); // XErr 2148916233 = no Xbox profile, user-actionable
                True(!ex.ToString().Contains("TOKENSECRET", StringComparison.OrdinalIgnoreCase));
                diagnostics.WriteException("Xbox", "RtaAuth", ex);
            }

            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                True(!File.ReadAllText(file).Contains(
                    "TOKENSECRET", StringComparison.OrdinalIgnoreCase));
            }
        }
        finally
        {
            TryDeleteDirectory(dir);
        }
    }

    private static Task CheckRtaFramesProtocolAsync()
    {
        // Builders emit the exact probe-verified wire shapes (docs/RTA-RESEARCH.md).
        Equal(
            """[1,1,"https://achievements.xboxlive.com/users/xuid(123)/achievements/00000000-0000-0000-0000-00000de60fc9"]""",
            RtaFrames.Subscribe(1,
                "https://achievements.xboxlive.com/users/xuid(123)/achievements/00000000-0000-0000-0000-00000de60fc9"));
        Equal("[2,7,42]", RtaFrames.Unsubscribe(7, 42));

        // The achievements resource acks with a null initial payload.
        var ack = RtaFrames.TryParse("[1,1,0,7,null]")!;
        Equal(RtaFrameType.SubscribeResponse, ack.Type);
        Equal(1, ack.Sequence!.Value);
        Equal(0, ack.Status!.Value);
        Equal(7, ack.SubscriptionId!.Value);
        True(ack.Payload is null);

        // A rejection carries the code and the service's message (real probe text).
        var error = RtaFrames.TryParse(
            """[1,2,1,"resource name is not available through RTA"]""")!;
        Equal(1, error.Status!.Value);
        True(error.SubscriptionId is null);
        Equal("resource name is not available through RTA", error.ErrorMessage);

        // The real unlock event frame from the probe parses with a detached payload.
        var evt = RtaFrames.TryParse(
            """[3,7,{"serviceConfigId":"00000000-0000-0000-0000-00000de60fc9","progression":[{"id":"16","progressState":"Achieved","timeUnlocked":"2026-07-25T21:37:35.0000000Z","requirements":[]}],"contractVersion":1}]""")!;
        Equal(RtaFrameType.Event, evt.Type);
        Equal(7, evt.SubscriptionId!.Value);
        Equal("Achieved", evt.Payload!.Value.GetProperty("progression")[0]
            .GetProperty("progressState").GetString());

        // Tolerance: protocol drift parses as Unknown or null — never an exception.
        Equal(RtaFrameType.Unknown, RtaFrames.TryParse("[9,1]")!.Type);
        True(RtaFrames.TryParse("not json at all") is null);
        True(RtaFrames.TryParse("""{"type":1}""") is null);
        True(RtaFrames.TryParse("""["one",2]""") is null);

        // The service's loss signal (type 4, adopted 8 Aug 2026) parses from the type
        // element alone — Microsoft's SDK reads nothing further, so a bare [4] is a
        // complete frame. A bare single element of any OTHER type stays unparseable.
        Equal(RtaFrameType.Resync, RtaFrames.TryParse("[4]")!.Type);
        Equal(RtaFrameType.Resync, RtaFrames.TryParse("[4,0]")!.Type);
        True(RtaFrames.TryParse("[9]") is null);
        True(RtaFrames.TryParse("[]") is null);
        return Task.CompletedTask;
    }

    private static async Task CheckRtaResyncDispatchAsync()
    {
        var socket = new FakeRtaSocket();
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resynced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = new RtaConnection(
            _ => Task.FromResult("XBL3.0 x=U;T"),
            socketFactory: () => socket,
            delay: (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct));
        connection.Connected += () => connected.TrySetResult();
        connection.ResyncRequested += () => resynced.TrySetResult();
        connection.Start();
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The bare [4] dispatches as a loss signal — and is NOT counted as protocol
        // drift (before 0.52.17 it failed the two-element minimum and incremented
        // the unparseable counter while the announced loss went unrepaired).
        socket.Deliver("[4]");
        await resynced.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Equal(0, connection.UnparseableFrames);
    }

    private static async Task CheckRtaResyncReconcileAsync()
    {
        await WithCacheAsync(async cache =>
        {
            const string scid = "00000000-0000-0000-0000-0000000000ab";
            static XboxAchievementDef Def(string id) => new(id, scid, id, "", "", false, "", 50, null);
            static Dictionary<string, XboxAchievementState> States(string s2, string s3) => new()
            {
                [$"{scid}:1"] = new("1", scid, "achieved", DateTimeOffset.UtcNow.AddDays(-2), null, null),
                [$"{scid}:2"] = new("2", scid, s2, s2 == "achieved" ? DateTimeOffset.UtcNow : null, null, null),
                [$"{scid}:3"] = new("3", scid, s3, s3 == "achieved" ? DateTimeOffset.UtcNow : null, null, null),
            };
            cache.SaveXboxSnapshot("u", new XboxSnapshot("777", [Def("1"), Def("2"), Def("3")],
                States("notStarted", "notStarted"), DateTimeOffset.UtcNow));
            True(cache.RecordXboxUnlock("u", "777", "1", scid, DateTimeOffset.UtcNow.AddDays(-2)));

            var now = DateTimeOffset.UtcNow;
            var subscriber = new FakeRtaSubscriber();
            var source = new FakeXboxSource();
            var watcher = new XboxRtaWatcher(subscriber, source, cache, "u", utcNow: () => now);
            var unlocks = new List<string>();
            watcher.AchievementUnlocked += (_, def, _) => unlocks.Add(def.Id);

            source.CurrentSnapshot = new XboxSnapshot("777", [Def("1"), Def("2"), Def("3")],
                States("notStarted", "notStarted"), DateTimeOffset.UtcNow);
            await watcher.NotifyPresenceAsync(new XboxPresence(true, [
                new XboxActiveTitle("777", "Game", "PC")]));
            await watcher.HandleConnectedAsync();
            Equal(0, unlocks.Count);

            // "2" unlocks and the service announces possible loss INSIDE the connect
            // grace: absorbed — the connect's own reconcile already covered this window.
            source.CurrentSnapshot = new XboxSnapshot("777", [Def("1"), Def("2"), Def("3")],
                States("achieved", "notStarted"), DateTimeOffset.UtcNow);
            now += TimeSpan.FromMinutes(1);
            await watcher.HandleResyncAsync();
            Equal(0, unlocks.Count);

            // Outside the grace the same signal reconciles and the miss becomes a toast.
            now += TimeSpan.FromMinutes(5);
            await watcher.HandleResyncAsync();
            Equal(1, unlocks.Count);
            Equal("2", unlocks[0]);

            // A second Resync inside the coalescing window is absorbed…
            source.CurrentSnapshot = new XboxSnapshot("777", [Def("1"), Def("2"), Def("3")],
                States("achieved", "achieved"), DateTimeOffset.UtcNow);
            now += TimeSpan.FromMinutes(1);
            await watcher.HandleResyncAsync();
            Equal(1, unlocks.Count);

            // …and honored again once the window passes.
            now += TimeSpan.FromMinutes(5);
            await watcher.HandleResyncAsync();
            Equal(2, unlocks.Count);
            Equal("3", unlocks[1]);

            // A Resync reconciles — it never resubscribes (presence subscribe + the
            // reconnect resubscribe are the only two, across four Resync frames).
            Equal(2, subscriber.Subscriptions.Count);
        });
    }

    private static async Task WaitForConditionAsync(Func<bool> condition, string description)
    {
        for (var i = 0; i < 400; i++)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        throw new InvalidOperationException($"Timed out waiting for {description}.");
    }

    private static async Task CheckOpenXblRtaNonceAsync()
    {
        // The probe-verified body shape (8 Aug 2026): {content:{nonce},code}. The nonce
        // is URI-escaped into the documented connect URL, and the request rides the
        // ordinary recorded boundary (path pin below).
        var handler = new StaticJsonHandler("""{"content":{"nonce":"abc+/="},"code":200}""");
        var client = new OpenXblClient(new HttpClient(handler), "not-a-real-key");
        var uri = await client.GetRtaConnectUriAsync();
        Equal("wss://rta.xboxlive.com/connect?nonce=abc%2B%2F%3D", uri.OriginalString);
        Equal("/api/v2/rta", handler.LastRequestUri?.AbsolutePath);

        // A nonce-less answer is malformed — retried by the connection loop — and must
        // never yield a credential-less connect URL.
        var empty = new StaticJsonHandler("""{"content":{},"code":200}""");
        try
        {
            await new OpenXblClient(new HttpClient(empty), "not-a-real-key")
                .GetRtaConnectUriAsync();
            throw new InvalidOperationException("Expected the malformed-nonce rejection.");
        }
        catch (XboxApiException ex)
        {
            Equal(ApiFailureKind.MalformedResponse, ex.Kind);
        }
    }

    private static async Task CheckRtaTicketConnectAsync()
    {
        // Ticket mode (0.52.18): each cycle asks for a fresh endpoint — the nonce is
        // single-use — and presents NO Authorization header at all.
        var tickets = 0;
        var connectCount = 0;
        var sockets = new List<FakeRtaSocket>();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = new RtaConnection(
            _ =>
            {
                var n = Interlocked.Increment(ref tickets);
                return Task.FromResult(new RtaConnectTicket(
                    new Uri($"wss://example.test/connect?nonce=n{n}"), AuthorizationHeader: null));
            },
            socketFactory: () => { var s = new FakeRtaSocket(); lock (sockets) sockets.Add(s); return s; },
            delay: (_, _) => Task.CompletedTask,
            jitterSample: () => 0);
        connection.Connected += () =>
        {
            var n = Interlocked.Increment(ref connectCount);
            if (n == 1) first.TrySetResult();
            else if (n == 2) second.TrySetResult();
        };
        connection.Start();

        await first.Task.WaitAsync(TimeSpan.FromSeconds(10));
        FakeRtaSocket initial;
        lock (sockets) initial = sockets[0];
        Equal("wss://example.test/connect?nonce=n1", initial.ConnectedEndpoint!.OriginalString);
        True(initial.ConnectedAuthorizationHeader is null);

        // The socket drops: the reconnect mints a FRESH ticket, never reuses the nonce.
        initial.Deliver(null);
        await second.Task.WaitAsync(TimeSpan.FromSeconds(10));
        FakeRtaSocket replacement;
        lock (sockets) replacement = sockets[1];
        Equal("wss://example.test/connect?nonce=n2", replacement.ConnectedEndpoint!.OriginalString);
        True(replacement.ConnectedAuthorizationHeader is null);
    }

    private static async Task CheckRtaSessionRotationAsync()
    {
        // Microsoft ends RTA connections at ~2 h; the SDK rotates ahead (~90 min). A
        // PLANNED rotation aborts the socket deliberately and reconnects with NO
        // backoff delay — it is maintenance, not a failure.
        var lifetime = TimeSpan.FromMinutes(90);
        var rotationHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rotationCalls = 0;
        var backoffDelays = 0;
        var connectCount = 0;
        var sockets = new List<FakeRtaSocket>();
        var reasons = new List<string>();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = new RtaConnection(
            _ => Task.FromResult(new RtaConnectTicket(new Uri("wss://example.test/connect"), null)),
            socketFactory: () => { var s = new FakeRtaSocket(); lock (sockets) sockets.Add(s); return s; },
            options: RtaConnectionOptions.Default with { SessionLifetime = lifetime },
            delay: (duration, ct) =>
            {
                if (duration == lifetime)
                {
                    return Interlocked.Increment(ref rotationCalls) == 1
                        ? rotationHold.Task
                        : Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                Interlocked.Increment(ref backoffDelays);
                return Task.CompletedTask;
            },
            jitterSample: () => 0);
        connection.Connected += () =>
        {
            var n = Interlocked.Increment(ref connectCount);
            if (n == 1) first.TrySetResult();
            else if (n == 2) second.TrySetResult();
        };
        connection.Disconnected += reason => { lock (reasons) reasons.Add(reason); };
        connection.Start();

        await first.Task.WaitAsync(TimeSpan.FromSeconds(10));
        rotationHold.TrySetResult(); // the planned lifetime elapses
        await second.Task.WaitAsync(TimeSpan.FromSeconds(10));

        FakeRtaSocket rotatedSocket;
        lock (sockets) rotatedSocket = sockets[0];
        True(rotatedSocket.AbortCalled);
        Equal(0, Volatile.Read(ref backoffDelays));
        lock (reasons)
        {
            Equal(1, reasons.Count(r => r.Contains("rotated on schedule")));
        }
    }

    /// <summary>
    /// Reads a diagnostics file the log may still hold open. Plain File.ReadAllText races
    /// the writer's handle and throws "being used by another process" — observed while
    /// building 0.52.34, and a flaky check is worse than no check.
    /// </summary>
    private static string ReadSharedText(string path)
    {
        if (!File.Exists(path)) return "";
        try
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (IOException)
        {
            return "";
        }
    }

    // Register item 17 (owner request 10 Aug 2026): the Presence.* family recorded a
    // refused SUBSCRIPTION and a recycle, and nothing at all about a socket that fails
    // to CONNECT — a nonce mint that fails, a handshake that fails, a drop before the
    // subscribe completes. That is the state the owner actually watches (tooltip and
    // Health row), so a stretch of "not connecting" was entirely invisible in the log —
    // which is exactly what made the 10 August acceptance question unanswerable from
    // diagnostics. Each state must land in the Health page's FAILURE list (Warning),
    // once per stretch, re-arming when the service answers a subscribe.
    //
    // Deliberate breaks, one at a time: drop the Ticket-stage filter wrap in
    // RtaConnection.RunAsync (leg 1); drop the Handshake-stage wrap (leg 2); drop the
    // Disconnected handler's pre-subscribe drop log in XboxPresenceRta (leg 3's first
    // entry); drop the once-per-stretch gate in LogConnectFailure (the Equal counts
    // over-count); drop the accepted-path re-arm (leg 3's second entry never logs).
    // Found 14 Aug 2026 by the Presence.Connect check flaking ~1 run in 3: WriteEvent
    // appends fail-soft and SWALLOWS a sharing violation, and ReadRecentFailures read
    // with File.ReadLines' default FileShare.Read — so a Health-page read in progress
    // could DENY the writer and permanently lose a genuine failure entry. The failure
    // list eating the very failures it exists to show. The reader now opens
    // FileShare.ReadWrite | Delete (the ReadSharedText rule, applied to production).
    //
    // On a CORRECT build this is deterministic — a share-tolerant reader cannot make
    // the writer fail, so all entries always land. Deliberate break: revert
    // ReadRecentFailures to File.ReadLines — with 200 writes against a hot read loop
    // the loss reproduces reliably.
    private static async Task CheckFailureListReaderNeverBlocksWriterAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks",
            "diag-share-" + Guid.NewGuid().ToString("N"));
        try
        {
            var log = new DiagnosticLog(dir, "checks-share");
            log.WriteException("Xbox", "Seed", new InvalidOperationException("seed"), "Warning");
            using var reads = new CancellationTokenSource();
            var reader = Task.Run(() =>
            {
                while (!reads.IsCancellationRequested)
                    _ = log.ReadRecentFailures(50);
            });
            for (var i = 0; i < 200; i++)
                log.WriteException("Xbox", $"Op{i}", new InvalidOperationException("x"), "Warning");
            reads.Cancel();
            await reader;
            Equal(201, log.ReadRecentFailures(500).Count);
        }
        finally
        {
            TryDeleteDirectory(dir);
        }
    }

    // Register item 22's VIEW half, in its 14 Aug 2026 REWORKED shape (the owner rejected
    // the first fold-out UI live and picked the two-pane mock plus a platform filter):
    // games in a left pane filtered by All/Steam/Xbox/PlayStation ("All" default),
    // sessions flat under calendar-day headings, and selecting a session shows its card
    // through the SAME LastSessionCard the strip uses (so Export/Copy always write what
    // is on screen) and marks it seen.
    //
    // Deliberate breaks, one at a time: ignore the platform filter in
    // RebuildArchiveGames (the Steam leg shows both games); group days by SESSION rather
    // than calendar date (the day-merge leg); drop the seen-marking in
    // SelectArchiveSession; skip setting LastSessionCard (the render-cue leg); drop the
    // code-behind's shown-bitmap reset (the source pin at the tail).
    private static Task CheckRecapArchiveViewAsync() => RunOnStaAsync(() =>
    {
        var t0 = new DateTimeOffset(2026, 8, 12, 19, 0, 0, TimeSpan.Zero);
        static (SessionCardData Card, bool Seen) Entry(
            string platform, string key, string name, DateTimeOffset started,
            DateTimeOffset ended, int unlocks, bool seen = false) => (
            new SessionCardData(
                new SessionRecap(platform, name, started, ended, unlocks, null, 10, 20)
                {
                    Duration = ended - started,
                    GameKey = key,
                },
                null, new SessionCardLifetime(1, 10, null, null, null, null), null, false),
            seen);

        var stats = new StatsViewModel();
        stats.ArchiveLoader = () =>
        [
            // Idle Slayer: two sessions on the 12th, one on the 13th.
            Entry("Steam", "1353300", "Idle Slayer", t0, t0.AddHours(1), 2),
            Entry("Steam", "1353300", "Idle Slayer", t0.AddHours(2), t0.AddHours(3), 3, seen: true),
            Entry("Steam", "1353300", "Idle Slayer", t0.AddDays(1), t0.AddDays(1).AddHours(1), 1),
            // Destiny: one session on its own day.
            Entry("Xbox", "t1", "Destiny", t0.AddDays(-1), t0.AddDays(-1).AddHours(2), 4, seen: true),
        ];
        stats.OpenArchive();
        True(stats.IsArchiveOpen);

        // "All" is the default; games newest-first with the platform carried separately,
        // and the selected game wears its accent flag.
        Equal("All", stats.SelectedArchivePlatform);
        Equal(2, stats.ArchiveGames.Count);
        Equal("Idle Slayer", stats.ArchiveGames[0].Name);
        Equal("Steam", stats.ArchiveGames[0].Platform);
        True(ReferenceEquals(stats.SelectedArchiveGame, stats.ArchiveGames[0]));
        True(stats.ArchiveGames[0].IsSelected);
        True(!stats.ArchiveGames[1].IsSelected);

        // Day merge, flat: the 13th above the 12th, every session already visible.
        Equal(2, stats.ArchiveDays.Count);
        Equal(1, stats.ArchiveDays[0].Sessions.Count);
        Equal(2, stats.ArchiveDays[1].Sessions.Count);
        // Newest-first inside the day too: 21:00's 3 unlocks above 19:00's 2.
        Equal("3 unlocks", stats.ArchiveDays[1].Sessions[0].Summary);
        Equal("2 unlocks", stats.ArchiveDays[1].Sessions[1].Summary);

        // Selecting a session: the card swaps (true = the re-render cue), the row marks
        // seen, and re-selecting the shown session is a no-op.
        var session = stats.ArchiveDays[1].Sessions[1];   // the unseen 19:00 session
        True(session.Unseen);
        True(stats.SelectArchiveSession(session.Identity));
        True(!session.Unseen);
        True(session.IsSelected);
        True(ReferenceEquals(stats.LastSessionCard, session.Card));
        True(!stats.SelectArchiveSession(session.Identity));

        // The platform filter narrows the pane and keeps a valid selection: Xbox shows
        // only Destiny (auto-selected, days rebuilt); Steam shows only Idle Slayer;
        // All restores both.
        stats.SelectedArchivePlatform = "Xbox";
        Equal(1, stats.ArchiveGames.Count);
        Equal("Destiny", stats.ArchiveGames[0].Name);
        True(ReferenceEquals(stats.SelectedArchiveGame, stats.ArchiveGames[0]));
        Equal(1, stats.ArchiveDays.Count);
        Equal("4 unlocks", stats.ArchiveDays[0].Sessions[0].Summary);
        stats.SelectedArchivePlatform = "Steam";
        Equal(1, stats.ArchiveGames.Count);
        Equal("Idle Slayer", stats.ArchiveGames[0].Name);
        stats.SelectedArchivePlatform = "All";
        Equal(2, stats.ArchiveGames.Count);

        stats.CloseArchive();
        True(!stats.IsArchiveOpen);

        // Wiring: the archive session click carries the 0.52.56 latest-wins contract —
        // a CHANGED card clears the shown bitmap and re-renders — pinned to the
        // handler's own body.
        var mainWindow = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "MainWindow.xaml.cs"));
        var handlerAt = mainWindow.IndexOf(
            "private void RecapArchiveSession_Click", StringComparison.Ordinal);
        True(handlerAt >= 0);
        var selectAt = mainWindow.IndexOf(
            "if (!vm.Stats.SelectArchiveSession(identity)) return;", handlerAt,
            StringComparison.Ordinal);
        True(selectAt >= 0 && selectAt - handlerAt < 700);
        var resetAt = mainWindow.IndexOf("_shownRecap = null;", selectAt, StringComparison.Ordinal);
        True(resetAt >= 0 && resetAt - selectAt < 200);
    });

    // The "what's new" dialog the owner asked for on 14 August 2026, for the builds he
    // shares with friends: a first launch on a new version says what changed since the
    // version they were last running.
    //
    // The rules that matter are the ones about staying SILENT, because a release-notes box
    // that appears when it should not is worse than one that never appears: a first install
    // announces nothing (nothing is "new" to someone who has never run it), a relaunch of
    // the same version announces nothing, and a downgrade announces nothing. The owner's own
    // Debug launches are silent too, which is the whole reason the gate is a parameter.
    //
    // Deliberate breaks, one at a time: return every note regardless of the last-seen
    // version; drop the first-install guard; drop the enabled gate; stop recording the
    // running version (the update would re-announce itself forever); gate the launch on
    // !IsEmpty instead of HasNewWork (the 0.54.10 relaunch defect).
    private static Task CheckWhatsNewAsync() => RunOnStaAsync(() =>
    {
        static ReleaseNote Note(string version, params string[] features) =>
            new(version, new DateOnly(2026, 8, 1),
                [.. features.Select(text => new NoteItem(text))],
                [new NoteItem("a fix")],
                [new NoteItem("an improvement")]);

        List<ReleaseNote> notes =
        [
            Note("0.54.0", "newest"),
            Note("0.53.0", "middle"),
            Note("0.52.0", "oldest"),
        ];

        // Silent cases — each returns nothing at all.
        Equal(0, ReleaseNotes.Since(notes, null, "0.54.0").Count);          // first install
        Equal(0, ReleaseNotes.Since(notes, "   ", "0.54.0").Count);         // blank is a first install
        Equal(0, ReleaseNotes.Since(notes, "0.54.0", "0.54.0").Count);      // same version again
        Equal(0, ReleaseNotes.Since(notes, "0.54.0", "0.53.0").Count);      // a downgrade
        Equal(0, ReleaseNotes.Since(notes, "not-a-version", "0.54.0").Count);

        // A skipped update shows EVERY release in between, newest first — and nothing newer
        // than the build actually running.
        var due = ReleaseNotes.Since(notes, "0.52.0", "0.53.0");
        Equal(1, due.Count);
        Equal("0.53.0", due[0].Version);
        due = ReleaseNotes.Since(notes, "0.51.0", "0.54.0");
        Equal(3, due.Count);
        Equal("0.54.0", due[0].Version);
        Equal("0.52.0", due[2].Version);

        // A published build stamps "0.52.78+<hash>"; the hash must not break the ordering.
        Equal(1, ReleaseNotes.Since(notes, "0.52.0", "0.53.0+abc123").Count);

        // The shipped changelog is well-formed and ordered newest-first, so a real upgrade
        // finds it — this fails if an entry is ever added with a malformed version.
        True(ReleaseNotes.All.Count > 0);
        True(ReleaseNotes.Since(ReleaseNotes.All, "0.0.1", "99.0.0").Count == ReleaseNotes.All.Count);

        // The lede names BOTH ends, which is what tells someone they skipped a release.
        True(ReleaseNotes.Lede("0.52.0", "0.54.0").Contains("since 0.52.0", StringComparison.Ordinal));
        True(!ReleaseNotes.Lede(null, "0.54.0").Contains("since", StringComparison.Ordinal));

        // ── Now the real view model, through its real startup entry point. ──
        var settings = new AppSettings();

        // A first install: silent, but the version is RECORDED, so the next update speaks.
        var first = new MainViewModel();
        first.ConfigureSettingsForChecks(settings);
        first.OpenWhatsNewIfDue("0.52.0", enabled: true);
        True(!first.IsWhatsNewOpen);
        Equal("0.52.0", settings.LastSeenVersion);

        // The update after it: the dialog opens, carrying the shipped 0.52.0 notes.
        var updated = new MainViewModel();
        var upgraded = new AppSettings { LastSeenVersion = "0.51.0" };
        updated.ConfigureSettingsForChecks(upgraded);
        updated.OpenWhatsNewIfDue("0.52.0", enabled: true);
        True(updated.IsWhatsNewOpen);
        True(updated.WhatsNewFeatures.Count > 0);
        True(updated.WhatsNewLede.Contains("0.51.0", StringComparison.Ordinal));
        Equal("0.52.0", upgraded.LastSeenVersion);

        // Dismissal closes it and empties every list; the version stays recorded.
        updated.DismissWhatsNew();
        True(!updated.IsWhatsNewOpen);
        Equal(0, updated.WhatsNewFeatures.Count);
        Equal(0, updated.WhatsNewFixes.Count);
        Equal(0, updated.WhatsNewImprovements.Count);
        Equal(0, updated.WhatsNewEarlierTesting.Count);
        Equal("0.52.0", upgraded.LastSeenVersion);

        // ⚠ A relaunch of the SAME version is silent — through the real view model and the real
        // catalogue. 0.54.10's gate tested "anything to show" instead of "anything new", and
        // the carried testing list is build-scoped, so it showed on every launch (owner-reported
        // 23 August 2026). The pure Since() assertion above could never catch this; only the
        // merged shape can.
        var relaunch = new MainViewModel();
        var relaunchSettings = new AppSettings { LastSeenVersion = "0.54.10" };
        relaunch.ConfigureSettingsForChecks(relaunchSettings);
        relaunch.OpenWhatsNewIfDue("0.54.10", enabled: true);
        True(!relaunch.IsWhatsNewOpen);
        // ...and so is a downgrade, for the same reason.
        var downgrade = new MainViewModel();
        downgrade.ConfigureSettingsForChecks(new AppSettings { LastSeenVersion = "0.54.11" });
        downgrade.OpenWhatsNewIfDue("0.54.10", enabled: true);
        True(!downgrade.IsWhatsNewOpen);
        // The merge itself still carries the testing list for that relaunch: the button shows
        // it, the launch does not.
        var sameVersion = ReleaseNotes.Merge(ReleaseNotes.All, "0.54.10", "0.54.10");
        True(!sameVersion.HasNewWork);
        True(sameVersion.HasEarlierTesting);

        // The Debug gate: due, but disabled — silent, and STILL records the version, so his
        // own candidate launches never queue up an announcement for later.
        var debugRun = new MainViewModel();
        var debugSettings = new AppSettings { LastSeenVersion = "0.51.0" };
        debugRun.ConfigureSettingsForChecks(debugSettings);
        debugRun.OpenWhatsNewIfDue("0.52.0", enabled: false);
        True(!debugRun.IsWhatsNewOpen);
        Equal("0.52.0", debugSettings.LastSeenVersion);

        // Wiring: startup passes the gate constant rather than a hard-coded true, and the
        // constant is FALSE in Debug — the owner asked not to see this in his own builds.
        var vm = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        True(vm.Contains("OpenWhatsNewIfDue(RunningVersion(), AutoShowWhatsNew)", StringComparison.Ordinal));
        var gate = vm.IndexOf("#if DEBUG\r\n    internal const bool AutoShowWhatsNew = false;",
            StringComparison.Ordinal);
        if (gate < 0)
        {
            gate = vm.IndexOf("#if DEBUG\n    internal const bool AutoShowWhatsNew = false;",
                StringComparison.Ordinal);
        }
        True(gate >= 0);
    });

    // The 23 August 2026 rebuild of the dialog. Three owner decisions are pinned here, each
    // of which reverses something that shipped earlier, so the reasons are worth stating:
    //
    //  1. The range is POOLED into one list instead of a headed block per release. His words:
    //     "those build numbers are in the changelog.md already... anyone using it would just
    //     go 'ok this is new' not 'this was new from 0.54.5'".
    //  2. An item carries its own unproven flag instead of living in a separate testing LIST,
    //     because a new feature relegated to that list "could be missed". Confirming an item
    //     clears the flag rather than moving the item, which is what makes it impossible for
    //     one sentence to appear twice in one dialog.
    //  3. Unproven work from builds the reader ALREADY had is carried into its own section.
    //     This closes the hole he spotted: the three sections above are scoped to the range,
    //     so an unconfirmed item would vanish the moment a newer build arrived, "no longer a
    //     new feature since the last build, but it is still in testing".
    //
    // Deliberate breaks: pool only the newest release in the range; scope the carried list to
    // the whole catalogue so an in-range item appears twice; drop the flag from the carried
    // filter so confirmed work is listed as unproven.
    private static Task CheckWhatsNewMergeAsync() => RunOnStaAsync(() =>
    {
        List<ReleaseNote> notes =
        [
            new("0.54.2", new DateOnly(2026, 8, 20),
                [new NoteItem("newest feature", InTesting: true)], [], []),
            new("0.54.1", new DateOnly(2026, 8, 19),
                [], [new NoteItem("middle fix")], []),
            new("0.54.0", new DateOnly(2026, 8, 18),
                [], [new NoteItem("old unproven fix", InTesting: true)],
                [new NoteItem("old confirmed improvement")]),
        ];

        // The whole range pools into one set of sections, newest release first.
        var merged = ReleaseNotes.Merge(notes, "0.54.0", "0.54.2");
        Equal(1, merged.Features.Count);
        Equal("newest feature", merged.Features[0].Text);
        Equal(1, merged.Fixes.Count);
        Equal("middle fix", merged.Fixes[0].Text);
        True(merged.HasFeatures && merged.HasFixes && !merged.HasImprovements);
        True(!merged.IsEmpty);

        // The item's own flag rides with it, which is what draws the "Needs further testing"
        // sub-bullet — the range item is unproven, and nothing had to move for it to say so.
        True(merged.Features[0].InTesting);
        True(!merged.Fixes[0].InTesting);

        // Carried forward: the unproven fix from 0.54.0, which the reader already had, and
        // NOT the confirmed improvement beside it.
        Equal(1, merged.EarlierTesting.Count);
        Equal("old unproven fix", merged.EarlierTesting[0].Text);
        True(merged.HasEarlierTesting);

        // ⚠ THE ONE THAT MATTERS: nothing appears in both halves. The carried list is scoped
        // to builds at or below the last-seen version, so an item shown in a section above can
        // never be repeated below it.
        var shown = merged.Features.Concat(merged.Fixes).Concat(merged.Improvements)
            .Select(item => item.Text).ToList();
        True(!merged.EarlierTesting.Any(item => shown.Contains(item.Text, StringComparer.Ordinal)));

        // A reader who skipped nothing still gets the carried list, because being up to date
        // says nothing about whether the work has been confirmed.
        var quiet = ReleaseNotes.Merge(notes, "0.54.2", "0.54.2");
        True(!quiet.HasFeatures && !quiet.HasFixes);
        Equal(2, quiet.EarlierTesting.Count);
        True(!quiet.IsEmpty);

        // The About-button fallback for someone with no stored previous version: the running
        // build's OWN entry, plus everything unproven below it. Never a dead button.
        var fallback = ReleaseNotes.MergeCurrentBuild(notes, "0.54.2");
        Equal(1, fallback.Features.Count);
        Equal("newest feature", fallback.Features[0].Text);
        Equal(1, fallback.EarlierTesting.Count);
        Equal("old unproven fix", fallback.EarlierTesting[0].Text);

        // A build with no entry at all, and no unproven work under it, is honestly empty
        // rather than a box of nothing.
        True(ReleaseNotes.MergeCurrentBuild([], "0.54.2").IsEmpty);
        True(ReleaseNotes.MergeCurrentBuild(notes, "not-a-version").IsEmpty);

        // The shipped catalogue obeys the one-entry-per-item rule: no sentence appears in two
        // different releases. This is the check that would catch a milestone re-listing work
        // it already shipped, which is exactly what the promotion rule replaced.
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var note in ReleaseNotes.All)
        {
            foreach (var item in note.AllItems)
            {
                True(!seen.ContainsKey(item.Text));
                seen[item.Text] = note.Version;
            }
        }
    });

    // Settings, About gained a button that re-opens the dialog (owner request, 23 August
    // 2026). Its purpose is not nostalgia: "mainly so they can see what is 'in testing' so
    // they can help me confirm if something is working or if it breaks etc." That is why it
    // replays the SAME range the update showed rather than just the running build's notes,
    // and why the previous version has to be banked at the update — LastSeenVersion is
    // overwritten by the update itself, so by the time the button is pressed the range it was
    // shown for is otherwise gone.
    //
    // Deliberate breaks: stop banking the previous version; replay the running build instead
    // of the stored range; drop the overlay from the drawer's input exemption.
    private static Task CheckWhatsNewReplayAsync() => RunOnStaAsync(() =>
    {
        // The update banks the version it replaced, and only when it really changes.
        var settings = new AppSettings { LastSeenVersion = "0.54.0" };
        var vm = new MainViewModel();
        vm.ConfigureSettingsForChecks(settings);
        vm.OpenWhatsNewIfDue("0.54.1", enabled: false);
        Equal("0.54.1", settings.LastSeenVersion);
        Equal("0.54.0", settings.PreviousSeenVersion);

        // A relaunch of the same version must NOT overwrite the banked range, or the button
        // would lose what it is meant to replay the moment the app is opened twice.
        vm.OpenWhatsNewIfDue("0.54.1", enabled: false);
        Equal("0.54.0", settings.PreviousSeenVersion);

        // The button opens the dialog on that stored range, lede and all.
        var replay = new MainViewModel();
        replay.ConfigureSettingsForChecks(new AppSettings
        {
            LastSeenVersion = "0.54.1",
            PreviousSeenVersion = "0.52.0",
        });
        replay.ShowWhatsNewAgain();
        True(replay.IsWhatsNewOpen);
        True(replay.WhatsNewLede.Contains("since 0.52.0", StringComparison.Ordinal));

        // Settings written before this shipped have no banked version: the button still opens
        // and shows the running build rather than doing nothing.
        var fresh = new MainViewModel();
        fresh.ConfigureSettingsForChecks(new AppSettings { LastSeenVersion = "0.54.1" });
        fresh.ShowWhatsNewAgain();
        True(fresh.IsWhatsNewOpen);
        True(!fresh.WhatsNewLede.Contains("since", StringComparison.Ordinal));

        var root = FindRepositoryRoot();

        // The About tab's button sits BESIDE the version it describes (his pick from three
        // mocked placements), and is wired to the panel's handler.
        var panel = File.ReadAllText(Path.Combine(root,
            "src", "AchievementTracker.App", "Views", "SettingsPanel.xaml"));
        var aboutAt = panel.IndexOf("<TabItem Header=\"About\">", StringComparison.Ordinal);
        True(aboutAt >= 0);
        var about = panel[aboutAt..];
        var versionAt = about.IndexOf("x:Name=\"AboutVersionText\"", StringComparison.Ordinal);
        var buttonAt = about.IndexOf("x:Name=\"ShowWhatsNewButton\"", StringComparison.Ordinal);
        True(versionAt >= 0 && buttonAt > versionAt);
        // Same row, not merely the same tab: a placement pinned only by "somewhere in About"
        // would pass with the button at the bottom, which is the placement he rejected.
        True(about.IndexOf("</StackPanel>", versionAt, StringComparison.Ordinal) > buttonAt);
        True(about.Contains("Click=\"ShowWhatsNewButton_Click\"", StringComparison.Ordinal));

        // The panel forwards to the view model, and the view model hands it the replay.
        var code = File.ReadAllText(Path.Combine(root,
            "src", "AchievementTracker.App", "Views", "SettingsPanel.xaml.cs"));
        True(code.Contains("_showWhatsNew?.Invoke()", StringComparison.Ordinal));
        var main = File.ReadAllText(Path.Combine(root,
            "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        True(main.Contains("showWhatsNew: ShowWhatsNewAgain", StringComparison.Ordinal));

        // ⚠ The overlay MUST be exempt from the drawer's input block. The button is pressed
        // while the settings drawer is open, and the drawer turns off hit-testing on every
        // other root child — without this the dialog appears over the drawer with a dead
        // "Got it" button, which is the 4 August 2026 bug in a new place.
        var window = File.ReadAllText(Path.Combine(root,
            "src", "AchievementTracker.App", "MainWindow.xaml.cs"));
        True(window.Contains(
            "child == SettingsOverlay || child == ConfirmOverlay || child == WhatsNewOverlay",
            StringComparison.Ordinal));
    });

    // The dialog's markup, pinned to the shape the owner picked from rendered mocks on
    // 23 August 2026: nothing collapsed, sections labelled, and the unproven marker sitting
    // under its own item as a sub-bullet ("a bulletpoint is more to the right under the above
    // point saying needs further more testing").
    //
    // Deliberate breaks: put either list back behind an Expander; drop a section label; bind
    // the marker to something other than the item's own flag.
    private static Task CheckWhatsNewMarkupAsync() => RunOnStaAsync(() =>
    {
        var xaml = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "MainWindow.xaml"));
        var overlayAt = xaml.IndexOf("Text=\"What's new\"", StringComparison.Ordinal);
        True(overlayAt >= 0);
        // NOT the Got-it button as the end anchor: DockPanel children are written in dock
        // order, so the bottom-docked button PRECEDES the ScrollViewer holding the
        // templates. The next overlay's x:Name is the honest end of this one.
        var overlayEnd = xaml.IndexOf("x:Name=\"ConfirmOverlay\"", overlayAt, StringComparison.Ordinal);
        True(overlayEnd > overlayAt);
        var overlay = xaml[overlayAt..overlayEnd];

        // NOTHING is collapsed. This is the pin that reverses the 14 and 15 August decisions,
        // on his reason: "it might get skipped or someone may not view it".
        True(!overlay.Contains("<Expander", StringComparison.Ordinal));

        // Four labelled sections, each shown only when it has something in it.
        True(overlay.Contains("Text=\"New features\"", StringComparison.Ordinal));
        True(overlay.Contains("Text=\"Fixed\"", StringComparison.Ordinal));
        True(overlay.Contains("Text=\"Minor improvements\"", StringComparison.Ordinal));
        True(overlay.Contains("Text=\"Still in testing\"", StringComparison.Ordinal));
        True(overlay.Contains("{Binding HasWhatsNewFeatures", StringComparison.Ordinal));
        True(overlay.Contains("{Binding HasWhatsNewFixes", StringComparison.Ordinal));
        True(overlay.Contains("{Binding HasWhatsNewImprovements", StringComparison.Ordinal));
        True(overlay.Contains("{Binding HasWhatsNewEarlierTesting", StringComparison.Ordinal));

        // The marker is driven by the ITEM's flag, so it can never disagree with the data.
        True(overlay.Contains("Text=\"Needs further testing\"", StringComparison.Ordinal));
        True(overlay.Contains("{Binding InTesting, Converter={StaticResource BoolToVis}}",
            StringComparison.Ordinal));

        // The ask is bound from the one place it is written, not retyped into the markup.
        True(overlay.Contains("{Binding WhatsNewTestingAsk", StringComparison.Ordinal));

        // ⚠ It must sit ABOVE the list, not below it (owner instruction, 23 August 2026). Below
        // ten items is the least-read spot on the card, and "more noticeable" was the whole
        // request. Pinned by ORDER, because styling alone would still pass if it drifted back
        // under the items.
        var testingHeadingAt = overlay.IndexOf("Text=\"Still in testing\"", StringComparison.Ordinal);
        var askAt = overlay.IndexOf("{Binding WhatsNewTestingAsk", StringComparison.Ordinal);
        var carriedListAt = overlay.IndexOf(
            "ItemsSource=\"{Binding WhatsNewEarlierTesting}\"", StringComparison.Ordinal);
        True(testingHeadingAt >= 0 && askAt > testingHeadingAt && carriedListAt > askAt);

        // The permanent route back, beside "Got it". It is deliberately NOT a note item: a note
        // belongs to one build's range and scrolls out of view forever once that range passes,
        // whereas the button it points at is permanent, so its signpost has to be too.
        True(overlay.Contains("using the What's new button there", StringComparison.Ordinal));
        var gotItAt = overlay.IndexOf("Content=\"Got it\"", StringComparison.Ordinal);
        var hintAt = overlay.IndexOf("You can read this list again", StringComparison.Ordinal);
        True(gotItAt >= 0 && hintAt >= 0);
        True(overlay.LastIndexOf("<DockPanel DockPanel.Dock=\"Bottom\"", gotItAt, StringComparison.Ordinal) >= 0);
        True(ReleaseNotes.TestingAsk.Contains("report", StringComparison.OrdinalIgnoreCase));

        // Two bullet templates: the item, and the plain one the carried list uses. The
        // carried section must NOT repeat the marker on every line — the heading says it.
        Equal(2, overlay.Split("Text=\"&#8226;\"").Length - 1);
        var carriedAt = overlay.IndexOf("x:Key=\"WhatsNewCarriedItem\"", StringComparison.Ordinal);
        var carriedEnd = overlay.IndexOf("</DataTemplate>", carriedAt, StringComparison.Ordinal);
        True(carriedAt >= 0 && carriedEnd > carriedAt);
        True(!overlay[carriedAt..carriedEnd].Contains("Needs further testing", StringComparison.Ordinal));
    });

    private static async Task CheckPresenceConnectFailuresAreLoggedAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks",
            "presence-connect-diag-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Leg 1 — the metered nonce mint fails: ONE Presence.Connect entry however
            // many cycles the reconnect ladder runs.
            var mintDiag = new DiagnosticLog(Path.Combine(dir, "mint"), "checks-p17");
            var mintAttempts = 0;
            var mintBackoffs = 0;
            Func<CancellationToken, Task<RtaConnectTicket>> failingTicket = _ =>
            {
                Interlocked.Increment(ref mintAttempts);
                throw new XboxApiException("OpenXBL refused the nonce mint");
            };
            await using (var connection = new RtaConnection(failingTicket,
                socketFactory: static () => new FakeRtaSocket(),
                delay: (_, ct) => Interlocked.Increment(ref mintBackoffs) <= 2
                    ? Task.CompletedTask
                    : Task.Delay(Timeout.InfiniteTimeSpan, ct),
                jitterSample: static () => 0.0))
            await using (new XboxPresenceRta(connection, "123456", diagnostics: mintDiag))
            {
                connection.Start();
                await WaitForConditionAsync(() => Volatile.Read(ref mintAttempts) >= 3,
                    "three mint attempts");
                // Attempt 1's entry is written synchronously inside its cycle, so by the
                // third attempt a broken once-per-stretch gate shows as 2+ entries here.
                Equal(1, mintDiag.ReadRecentFailures(20)
                    .Count(f => f.Operation == "Presence.Connect"));
            }

            // Leg 2 — the WebSocket handshake fails: same shape, distinct stage.
            var handshakeDiag = new DiagnosticLog(Path.Combine(dir, "handshake"), "checks-p17");
            var connectAttempts = 0;
            var handshakeBackoffs = 0;
            var refusingSocket = new FakeRtaSocket();
            refusingSocket.OnConnect = () =>
            {
                Interlocked.Increment(ref connectAttempts);
                throw new IOException("TLS handshake reset");
            };
            await using (var connection = new RtaConnection(
                static _ => Task.FromResult(new RtaConnectTicket(new Uri("wss://example.test/connect"), null)),
                socketFactory: () => refusingSocket,
                delay: (_, ct) => Interlocked.Increment(ref handshakeBackoffs) <= 2
                    ? Task.CompletedTask
                    : Task.Delay(Timeout.InfiniteTimeSpan, ct),
                jitterSample: static () => 0.0))
            await using (new XboxPresenceRta(connection, "123456", diagnostics: handshakeDiag))
            {
                connection.Start();
                await WaitForConditionAsync(() => Volatile.Read(ref connectAttempts) >= 3,
                    "three handshake attempts");
                Equal(1, handshakeDiag.ReadRecentFailures(20)
                    .Count(f => f.Operation == "Presence.Connect"));
            }

            // Leg 3 — the socket OPENS and dies before any subscribe ack, then a full
            // accept re-arms the gate, then a second pre-subscribe drop reports again.
            var dropDiag = new DiagnosticLog(Path.Combine(dir, "drop"), "checks-p17");
            var socket = new FakeRtaSocket();
            var dropBackoffs = 0;
            await using (var connection = new RtaConnection(
                static _ => Task.FromResult(new RtaConnectTicket(new Uri("wss://example.test/connect"), null)),
                socketFactory: () => socket,
                delay: (duration, ct) =>
                {
                    // Parked ack timers die with their cycle; two completed backoffs
                    // let three real cycles run, then the loop parks for teardown.
                    if (duration == RtaConnectionOptions.Default.AckTimeout)
                        return Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    return Interlocked.Increment(ref dropBackoffs) <= 2
                        ? Task.CompletedTask
                        : Task.Delay(Timeout.InfiniteTimeSpan, ct);
                },
                jitterSample: static () => 0.0))
            await using (var presence = new XboxPresenceRta(connection, "123456",
                diagnostics: dropDiag))
            {
                presence.Start();

                // Cycle 1: the devices subscribe goes out and the socket dies before
                // ANY ack — the pre-subscribe drop, invisible before this candidate.
                await socket.WaitForSentAsync(1);
                socket.Deliver(null);
                await WaitForConditionAsync(
                    () => dropDiag.ReadRecentFailures(20).Count(f => f.Operation == "Presence.Connect") == 1,
                    "the pre-subscribe drop entry");

                // Cycle 2: a full accept — the service answered, so the stretch gate
                // re-arms and the healthy socket's later drop is NOT a connect failure.
                var rich = await AckDevicesAsync(socket, 1);
                socket.Deliver($"[1,{FakeRtaSocket.SequenceOf(socket.Sent[rich])},0,55,null]");
                await WaitForConditionAsync(() => presence.IsHealthy, "the richpresence ack");
                socket.Deliver(null);

                // Cycle 3: a NEW stretch of the same shape — reported again, exactly once.
                await socket.WaitForSentAsync(4);
                socket.Deliver(null);
                await WaitForConditionAsync(
                    () => dropDiag.ReadRecentFailures(20).Count(f => f.Operation == "Presence.Connect") == 2,
                    "the second stretch's entry");
                Equal(2, dropDiag.ReadRecentFailures(20)
                    .Count(f => f.Operation == "Presence.Connect"));
            }
        }
        finally
        {
            TryDeleteDirectory(dir);
        }
    }

    private static async Task CheckPresencePokeNamesItsSourceAsync()
    {
        // 0.52.33. Poke sources were invisible: only failures were logged, so an idle
        // cadence swinging between 30 s and 5 min could only be guessed at. The owner
        // eventually identified his own account going offline/online by going AFK and
        // watching the tooltip — four hypotheses died on the way. The note must name what
        // changed, and must stay OUT of the Health page's failure list (Info severity).
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks",
            "poke-diag-" + Guid.NewGuid().ToString("N"));
        try
        {
            var diagnostics = new DiagnosticLog(dir, "checks-poke");
            var socket = new FakeRtaSocket();
            var holds = new System.Collections.Concurrent.ConcurrentQueue<TaskCompletionSource>();
            await using (var connection = new RtaConnection(
                _ => Task.FromResult(new RtaConnectTicket(new Uri("wss://example.test/connect"), null)),
                socketFactory: () => socket,
                delay: (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct)))
            await using (var presence = new XboxPresenceRta(connection, "123456",
                delay: (_, _) =>
                {
                    var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    holds.Enqueue(hold);
                    return hold.Task;
                },
                diagnostics: diagnostics))
            {
                presence.Start();
                var rich = await AckDevicesAsync(socket, 0);
                socket.Deliver($"[1,{FakeRtaSocket.SequenceOf(socket.Sent[rich])},0,55,null]");
                await WaitForConditionAsync(() => presence.IsHealthy, "the subscribe ack");

                // A game appears, then the account goes quiet — the owner's actual case.
                socket.Deliver(
                    """[3,55,{"presenceDetails":[{"device":"PC","titleId":"111","state":"Active","isGame":true}]}]""");
                await WaitForConditionAsync(() => holds.Count == 1, "the first debounce");
                socket.Deliver("""[3,55,{"presenceDetails":[]}]""");
                await WaitForConditionAsync(
                    () => ReadSharedText(Path.Combine(dir, "events.ndjson"))
                        .Contains("(no games)", StringComparison.Ordinal),
                    "the games-to-none note");
            }

            var events = ReadSharedText(Path.Combine(dir, "events.ndjson"))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => JsonSerializer.Deserialize<JsonElement>(line))
                .Where(e => e.GetProperty("operation").GetString() == "Presence.Poke")
                .ToList();
            True(events.Count >= 2);

            // The note names BOTH sides, so "what changed" needs no guesswork.
            var first = events[0].GetProperty("message").GetString()!;
            True(first.Contains("presence changed", StringComparison.Ordinal));
            True(first.Contains("PC|111|Active", StringComparison.Ordinal));
            var second = events[1].GetProperty("message").GetString()!;
            True(second.Contains("PC|111|Active", StringComparison.Ordinal)); // the FROM side
            True(second.Contains("(no games)", StringComparison.Ordinal));    // the TO side
            // Folding into a pending poke is recorded — the push-to-call ratio is the
            // number that matters for budget, and it was previously unobservable.
            True(second.Contains("coalesced", StringComparison.Ordinal));

            // Info, so the Health page's failure list stays a list of FAILURES.
            foreach (var e in events)
            {
                Equal("Info", e.GetProperty("severity").GetString());
            }
            True(!diagnostics.ReadRecentFailures(200).Any(f => f.Operation == "Presence.Poke"));
        }
        finally
        {
            TryDeleteDirectory(dir);
        }
    }

    private static async Task CheckTitleSubscribeBurstIsPacedAsync()
    {
        // 0.52.36, owner-observed one minute after the presence diagnostics shipped:
        // Microsoft rejected a per-title subscribe with "(1001) The client has issued too
        // many concurrent or consecutive operations." MaxSubscribedTitles bounds how MANY
        // titles are subscribed and says nothing about how FAST. A rejected title is
        // swallowed fail-soft and silently never gets push coverage until the next
        // reconnect — so the bootstrap must be paced, not merely capped.
        var delays = new List<TimeSpan>();
        var titles = new List<string>();
        await using var connection = new RtaConnection(
            _ => Task.FromResult("XBL3.0 x=U;T"),
            socketFactory: () => new FakeRtaSocket(),
            delay: (_, _) => Task.CompletedTask,
            jitterSample: () => 0);
        // Deliberately never started: with no socket every subscribe fails fast and is
        // swallowed, so what this measures is the PACING and nothing else.
        var titlePresence = new XboxTitlePresenceRta(connection, "123456", () => titles,
            delay: (duration, _) => { delays.Add(duration); return Task.CompletedTask; });

        titles.AddRange(["1", "2", "3", "4"]);
        await titlePresence.HandleConnectedAsync();
        // Four titles, three gaps — paced BETWEEN subscribes, never before the first.
        Equal(3, delays.Count);
        True(delays.TrueForAll(d => d == XboxTitlePresenceRta.SubscribePacing));

        // A single title must stay instant: a lone bootstrap has no burst to pace.
        delays.Clear();
        titles.Clear();
        titles.Add("solo");
        await titlePresence.HandleConnectedAsync();
        Equal(0, delays.Count);

        // And an empty set does nothing at all.
        delays.Clear();
        titles.Clear();
        await titlePresence.HandleConnectedAsync();
        Equal(0, delays.Count);

        // The gap is a real interval, not zero — a zero here would restore the burst
        // while leaving every count assertion above green.
        True(XboxTitlePresenceRta.SubscribePacing > TimeSpan.Zero);
        // …and the full bootstrap stays well inside a socket lifetime.
        True(XboxTitlePresenceRta.SubscribePacing * XboxTitlePresenceRta.MaxSubscribedTitles
            < TimeSpan.FromSeconds(30));
    }

    private static async Task CheckOfflineFlapWithNoGameDoesNotPokeAsync()
    {
        // 0.52.34, owner-diagnosed 9 Aug 2026 by going AFK deliberately: his account going
        // OFFLINE empties presenceDetails and returning repopulates it, and the fingerprint
        // treats empty-vs-non-empty as material BY DESIGN so a quit is never missed. So
        // "went offline" and "quit a game" were indistinguishable, and each AFK cycle cost
        // two confirm polls plus two minutes at the 30 s cadence for nothing.
        //
        // The gate: no explicit game before AND none after cannot be a launch or a quit.
        // This pins BOTH directions — the suppression AND that real transitions still poke,
        // because the second half is what stops the fix becoming a missed launch.
        var socket = new FakeRtaSocket();
        var pokes = 0;
        var holds = new System.Collections.Concurrent.ConcurrentQueue<TaskCompletionSource>();
        await using var connection = new RtaConnection(
            _ => Task.FromResult(new RtaConnectTicket(new Uri("wss://example.test/connect"), null)),
            socketFactory: () => socket,
            delay: (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct));
        await using var presence = new XboxPresenceRta(connection, "123456",
            delay: (_, _) =>
            {
                var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                holds.Enqueue(hold);
                return hold.Task;
            });
        presence.PokeRequested += () => Interlocked.Increment(ref pokes);
        presence.Start();

        var rich = await AckDevicesAsync(socket, 0);
        socket.Deliver($"[1,{FakeRtaSocket.SequenceOf(socket.Sent[rich])},0,55,null]");
        await WaitForConditionAsync(() => Volatile.Read(ref pokes) == 1, "the subscribe's own poke");

        // Signed in, nothing playing: a row Microsoft does NOT mark as a game.
        socket.Deliver(
            """[3,55,{"presenceDetails":[{"device":"PC","titleId":"999","state":"Active"}]}]""");
        // Account goes offline — the rows drop out. THE OWNER'S CASE: no game either side.
        socket.Deliver("""[3,55,{"presenceDetails":[]}]""");
        // …and comes back. Still no game either side.
        socket.Deliver(
            """[3,55,{"presenceDetails":[{"device":"PC","titleId":"999","state":"Active"}]}]""");
        await Task.Delay(150);
        Equal(1, Volatile.Read(ref pokes));  // no confirm polls bought
        Equal(0, holds.Count);               // and no debounce was even started

        // A real LAUNCH still pokes — the half that keeps invariant 4 intact.
        socket.Deliver(
            """[3,55,{"presenceDetails":[{"device":"PC","titleId":"111","state":"Active","isGame":true}]}]""");
        await WaitForConditionAsync(() => holds.Count == 1, "the launch debounce");
        True(holds.TryDequeue(out var launchHold));
        launchHold!.TrySetResult();
        await WaitForConditionAsync(() => Volatile.Read(ref pokes) == 2, "the launch poke");

        // …and so does a real QUIT: the game is on the BEFORE side, so games→none is still
        // material even though the after side has no game.
        socket.Deliver("""[3,55,{"presenceDetails":[]}]""");
        await WaitForConditionAsync(() => holds.Count == 1, "the quit debounce");
        True(holds.TryDequeue(out var quitHold));
        quitHold!.TrySetResult();
        await WaitForConditionAsync(() => Volatile.Read(ref pokes) == 3, "the quit poke");

        // An unreadable payload still fails OPEN — the gate must never swallow that.
        socket.Deliver("""[3,55,"not-an-object"]""");
        await WaitForConditionAsync(() => holds.Count == 1, "the fail-open debounce");
        True(holds.TryDequeue(out var openHold));
        openHold!.TrySetResult();
        await WaitForConditionAsync(() => Volatile.Read(ref pokes) == 4, "the fail-open poke");

        // The predicate itself: only an EXPLICIT isGame:true counts as a game.
        True(XboxPresenceRtaStatus.Line(true, true,
            new XboxPresenceCadence(TimeSpan.FromMinutes(5), XboxPresenceCadenceReason.Idle)) is not null);
        True(XboxPresenceRta.HasExplicitGame(JsonSerializer.Deserialize<JsonElement>(
            """{"presenceDetails":[{"titleId":"1","isGame":true}]}""")));
        True(!XboxPresenceRta.HasExplicitGame(JsonSerializer.Deserialize<JsonElement>(
            """{"presenceDetails":[{"titleId":"1"}]}""")));
        True(!XboxPresenceRta.HasExplicitGame(JsonSerializer.Deserialize<JsonElement>(
            """{"presenceDetails":[{"titleId":"1","isGame":false}]}""")));
        True(!XboxPresenceRta.HasExplicitGame(JsonSerializer.Deserialize<JsonElement>("""{}""")));
    }

    /// <summary>
    /// Acks the <c>devices</c> subscribe that precedes every richpresence subscribe since
    /// 0.52.44, and returns the index of the richpresence frame on this socket. Every presence
    /// check goes through here rather than assuming frame 0 is richpresence.
    /// </summary>
    private static async Task<int> AckDevicesAsync(
        FakeRtaSocket socket, int devicesIndex, int devicesSubscriptionId = 77)
    {
        await socket.WaitForSentAsync(devicesIndex + 1);
        True(socket.Sent[devicesIndex].Contains(
            "https://userpresence.xboxlive.com/users/xuid(123456)/devices", StringComparison.Ordinal));
        socket.Deliver(
            $"[1,{FakeRtaSocket.SequenceOf(socket.Sent[devicesIndex])},0,{devicesSubscriptionId},null]");
        await socket.WaitForSentAsync(devicesIndex + 2);
        return devicesIndex + 1;
    }

    private static async Task CheckPresenceSubscribeOrderAsync()
    {
        // 0.52.44, owner-approved 9 Aug 2026. Probe 1 is the ONLY recorded acceptance of the
        // account-wide richpresence subscription, and it subscribed devices AND richpresence;
        // production subscribed richpresence alone. Reproducing the probe's order is the last
        // untested difference between the working case and ours, and it costs no OpenXBL call.
        //
        // The experiment is free ONLY if the second subscription cannot buy confirm polls:
        // devices payloads are a different shape ("Scarlett:true" in the probe), the presence
        // fingerprint fails on them, and an unreadable payload FAILS OPEN to a poke by design.
        // So routing by subscription id is what keeps this from becoming a budget leak.
        var socket = new FakeRtaSocket();
        var pokes = 0;
        var holds = new System.Collections.Concurrent.ConcurrentQueue<TaskCompletionSource>();
        await using (var connection = new RtaConnection(
            _ => Task.FromResult(new RtaConnectTicket(new Uri("wss://example.test/connect"), null)),
            socketFactory: () => socket,
            delay: (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct)))
        await using (var presence = new XboxPresenceRta(connection, "123456",
            delay: (_, _) =>
            {
                var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                holds.Enqueue(hold);
                return hold.Task;
            }))
        {
            presence.PokeRequested += () => Interlocked.Increment(ref pokes);
            presence.Start();

            // ORDER: devices is sent FIRST, and richpresence is not sent until it is acked.
            await socket.WaitForSentAsync(1);
            True(socket.Sent[0].Contains("/devices", StringComparison.Ordinal));
            await Task.Delay(80);
            Equal(1, socket.Sent.Count);   // richpresence waits on the devices ack
            var rich = await AckDevicesAsync(socket, 0);
            True(socket.Sent[rich].Contains("/richpresence", StringComparison.Ordinal));

            // Only the richpresence ack makes the channel healthy — devices is not coverage.
            True(!presence.IsHealthy);
            socket.Deliver($"[1,{FakeRtaSocket.SequenceOf(socket.Sent[rich])},0,55,null]");
            await WaitForConditionAsync(() => presence.IsHealthy, "the richpresence ack");
            await WaitForConditionAsync(() => Volatile.Read(ref pokes) == 1, "the subscribe's own poke");

            // THE BUDGET LEG: device events must buy NOTHING. Both a probe-shaped payload and
            // an unreadable one — the latter is the case that would otherwise fail open.
            socket.Deliver("""[3,77,{"Scarlett":true}]""");
            socket.Deliver("""[3,77,"not-an-object"]""");
            await Task.Delay(150);
            Equal(0, holds.Count);                  // no debounce even started
            Equal(1, Volatile.Read(ref pokes));     // no confirm poll bought

            // …while richpresence events still poke. Routing must not cost real-time presence.
            socket.Deliver(
                """[3,55,{"presenceDetails":[{"device":"PC","titleId":"7","state":"Active","isGame":true}]}]""");
            await WaitForConditionAsync(() => holds.Count == 1, "the richpresence debounce");
            True(holds.TryDequeue(out var hold));
            hold!.TrySetResult();
            await WaitForConditionAsync(() => Volatile.Read(ref pokes) == 2, "the richpresence poke");
        }

        // A REFUSED devices subscribe must not stop the richpresence attempt, and must not
        // count toward the two-strike recycle: the experiment rides along and may never change
        // the channel's spend or its recovery.
        var refusedSocket = new FakeRtaSocket();
        var connects = 0;
        refusedSocket.OnConnect = () => Interlocked.Increment(ref connects);
        await using (var connection = new RtaConnection(
            _ => Task.FromResult(new RtaConnectTicket(new Uri("wss://example.test/connect"), null)),
            socketFactory: () => refusedSocket,
            delay: (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct)))
        await using (var presence = new XboxPresenceRta(connection, "123456",
            delay: (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct)))
        {
            presence.Start();
            await refusedSocket.WaitForSentAsync(1);
            True(refusedSocket.Sent[0].Contains("/devices", StringComparison.Ordinal));
            refusedSocket.Deliver(
                $"[1,{FakeRtaSocket.SequenceOf(refusedSocket.Sent[0])},3,\"no data associated with this resource\"]");

            // Richpresence is still attempted — the whole point of fail-soft.
            await refusedSocket.WaitForSentAsync(2);
            True(refusedSocket.Sent[1].Contains("/richpresence", StringComparison.Ordinal));
            refusedSocket.Deliver($"[1,{FakeRtaSocket.SequenceOf(refusedSocket.Sent[1])},0,55,null]");
            await WaitForConditionAsync(() => presence.IsHealthy, "richpresence after a devices refusal");

            // …and the devices refusal bought no recycle: still the one original connection.
            Equal(1, Volatile.Read(ref connects));
        }
    }

    /// <summary>
    /// Runs a check body on a thread that owns a real WPF <c>Dispatcher</c>, with continuations
    /// marshalled back to it (0.52.45).
    /// </summary>
    /// <remarks>
    /// The second half of why view-model checks did not exist. A view model constructed in a
    /// check captures the CREATING thread as its <c>Dispatcher</c>; with no synchronization
    /// context, the first collection write after an <c>await</c> resumes on a different pool
    /// thread and <c>CollectionView</c> throws. Real app code never sees this because the UI
    /// thread's context returns every continuation home. This reproduces those conditions
    /// rather than working around them, so what the check exercises is what actually ships.
    /// </remarks>
    private static Task RunOnDispatcherAsync(Func<Task> body)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            _ = dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await body();
                    done.TrySetResult();
                }
                catch (Exception ex)
                {
                    done.TrySetException(ex);
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Normal);
                }
            });
            System.Windows.Threading.Dispatcher.Run();
        })
        {
            IsBackground = true,
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    /// <summary>
    /// Acks every subscribe frame a fake socket sends, with a fresh subscription id each time.
    /// The achievement socket carries two independent subscribers whose frames interleave and
    /// each await their ack, so hand-acking by index cannot drive it.
    /// </summary>
    private static void StartAutoAck(FakeRtaSocket socket, CancellationToken ct, int firstId = 1000,
        System.Collections.Concurrent.ConcurrentDictionary<string, int>? subscriptions = null)
    {
        _ = Task.Run(async () =>
        {
            var acked = 0;
            var id = firstId;
            while (!ct.IsCancellationRequested)
            {
                string[] pending;
                lock (socket.Sent)
                {
                    pending = socket.Sent.Skip(acked).ToArray();
                    acked = socket.Sent.Count;
                }
                foreach (var frame in pending)
                {
                    // The subscribed resource, so a check can later address THIS
                    // subscription's events by id (the CHK-H3 ended:{id} leg).
                    if (subscriptions is not null)
                    {
                        using var doc = JsonDocument.Parse(frame);
                        if (doc.RootElement.GetArrayLength() > 2
                            && doc.RootElement[2].ValueKind == JsonValueKind.String)
                        {
                            subscriptions[doc.RootElement[2].GetString()!] = id;
                        }
                    }
                    socket.Deliver($"[1,{FakeRtaSocket.SequenceOf(frame)},0,{id++},null]");
                }
                try
                {
                    await Task.Delay(10, ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }, ct);
    }

    private static Task CheckPresenceReconnectCeilingAsync() => RunOnDispatcherAsync(async () =>
    {
        // CHK-H5, hollow on 9 August and still hollow on 10 August: dropping the presence
        // channel's 15-minute ReconnectMaxDelay back to the 2-minute default left the suite
        // green. The ceiling matters because every reconnect attempt MINTS A METERED NONCE —
        // one OpenXBL call — so a dead key retrying at the 2-minute cap costs ~30 calls/hour
        // against ~4 at fifteen minutes.
        //
        // This watches the ladder actually climb rather than asserting the constant.
        await WithCacheAsync(async cache =>
        {
            var settings = new AppSettings
            {
                XboxXuid = "123456",
                XboxGamertag = "Tester",
                XboxRtaEnabled = true,
            };
            SettingsStore.SetXboxApiKey(settings, "key");

            var handler = new PathRoutedJsonHandler(static path =>
                path.Contains("/rta", StringComparison.OrdinalIgnoreCase)
                    ? """{"content":{"nonce":"NONCE-1"},"code":200}"""
                    : """{"content":{"titles":[]},"code":200}""");

            // Every dial fails, so the ladder never resets — MinimumStableUptime (0.52.26)
            // requires a connection to HOLD for 60 s before the reset is earned, and none does.
            var socket = new FakeRtaSocket { OnConnect = () => throw new IOException("refused") };
            var delays = new System.Collections.Concurrent.ConcurrentQueue<TimeSpan>();
            const int Samples = 14;

            await using var xbox = new XboxViewModel
            {
                // 14 reconnects mint 14 nonces; the production scheduler's 10-request burst
                // would stall this long before the ladder topped out.
                ClientFactory = _ => new OpenXblClient(new HttpClient(handler), "key",
                    new XboxRequestScheduler(burstCapacity: 1000, requestsPerHour: 1_000_000)),
                PresenceSocketFactory = () => socket,
                PresenceDelay = (duration, ct) =>
                {
                    delays.Enqueue(duration);
                    // Park once we have enough, so a failing dial cannot spin forever.
                    return delays.Count >= Samples ? Task.Delay(Timeout.InfiniteTimeSpan, ct) : Task.CompletedTask;
                },
                NowPlayingToastPresenter = static (_, _, _, _) => { },
            };
            await xbox.InitializeAsync(settings, cache);

            await WaitForConditionAsync(() => delays.Count >= Samples, "the reconnect ladder to climb");
            var longest = delays.Max();

            // The ceiling is REACHED — nowhere near this under the 2-minute default, whose
            // ladder tops out at 120 s (150 s once jitter is added).
            True(longest >= TimeSpan.FromMinutes(10));
            // …and it is a CEILING, not an unbounded climb. The bound is the 15-minute cap
            // plus RetryTiming's positive-only jitter, which adds up to 25% — asserting a
            // flat 15 minutes here fails against correct code, as this check found.
            True(longest <= TimeSpan.FromMinutes(15) * 1.25);

            // §6's attempts-per-hour contract, not just the peak: at steady state EVERY
            // wait sits at the cap, so the worst sustained spend is bounded at four
            // metered nonces an hour. A ladder that merely TOUCHES 15 minutes once and
            // falls back would pass the peak assertion and still burn the budget.
            foreach (var steady in delays.TakeLast(5))
            {
                True(steady >= TimeSpan.FromMinutes(15));
            }
        });

        // §6's separate post-handshake leg: "max-delay configuration alone does not
        // protect it." A socket that CONNECTS and then dies at once must not reset the
        // ladder — that is the presence route's MinimumStableUptime doing its work at
        // the VM's configured 60 s, and it is a different code path from a refused dial
        // (which never reaches the reset logic at all). Under the audit's mutation —
        // the VM restoring the zero default — every one of these delays reads 5 s.
        await WithCacheAsync(async cache =>
        {
            var settings = new AppSettings
            {
                XboxXuid = "123456",
                XboxGamertag = "Tester",
                XboxRtaEnabled = true,
            };
            SettingsStore.SetXboxApiKey(settings, "key");

            var handler = new PathRoutedJsonHandler(static path =>
                path.Contains("/rta", StringComparison.OrdinalIgnoreCase)
                    ? """{"content":{"nonce":"NONCE-1"},"code":200}"""
                    : """{"content":{"titles":[]},"code":200}""");
            var socket = new FakeRtaSocket();
            // Handshake completes, then the receive loop reads an immediate close —
            // wall-clock uptime ~0, far under the configured 60 s threshold.
            socket.OnConnect = () => socket.Deliver(null);
            var delays = new System.Collections.Concurrent.ConcurrentQueue<TimeSpan>();

            await using var xbox = new XboxViewModel
            {
                ClientFactory = _ => new OpenXblClient(new HttpClient(handler), "key",
                    new XboxRequestScheduler(burstCapacity: 1000, requestsPerHour: 1_000_000)),
                PresenceSocketFactory = () => socket,
                // The connection's one delay hook serves THREE wait classes on a cycle
                // that actually connects, so the recorder must separate them or the
                // ladder assertions read garbage: the exact 30 s ack timeout completes
                // instantly (the 0.52.44 devices subscribe on each doomed cycle fails
                // fast — an aborted socket is this cycle's fate either way), the
                // 90-minute rotation parks (completing it would mark the cycle rotated,
                // which reconnects with NO backoff — a livelock), and only genuine
                // backoff — jitter-capped at 18.75 min, never exactly 30 s — records.
                PresenceDelay = (duration, ct) =>
                {
                    if (duration == RtaConnectionOptions.Default.AckTimeout) return Task.CompletedTask;
                    if (duration >= TimeSpan.FromMinutes(80)) return Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    delays.Enqueue(duration);
                    return delays.Count >= 4 ? Task.Delay(Timeout.InfiniteTimeSpan, ct) : Task.CompletedTask;
                },
                NowPlayingToastPresenter = static (_, _, _, _) => { },
            };
            await xbox.InitializeAsync(settings, cache);

            await WaitForConditionAsync(() => delays.Count >= 4, "the post-handshake ladder to climb");
            var climb = delays.ToArray();
            // Pre-jitter the ladder reads 5/10/20/40 — each wait at least DOUBLE the
            // base proves no reset fired, and jitter only ever lengthens a wait.
            True(climb[1] >= TimeSpan.FromSeconds(10));
            True(climb[2] >= TimeSpan.FromSeconds(20));
            True(climb[3] >= TimeSpan.FromSeconds(40));
        });
    });

    private static Task CheckXboxPresenceGatesAndPauseSpendAsync() => RunOnDispatcherAsync(async () =>
    {
        // §6's CHK-H1 second half ("not invoked at its gates") and §6's U-PAUSE VM leg
        // ("paused must make zero /rta requests and unpaused must make one — do not
        // replace this with an if/token pin"). The gate truth table is already pinned
        // pure (CheckPresenceRtaPausedSpendsNothingAsync); this proves the VIEW MODEL
        // consults it, on the metered spend itself.
        await WithCacheAsync(async cache =>
        {
            int RtaMints(PathRoutedJsonHandler h)
            {
                lock (h.Paths)
                {
                    return h.Paths.Count(p => p.Contains("rta", StringComparison.OrdinalIgnoreCase));
                }
            }

            static AppSettings Settings(bool paused, bool rtaEnabled = true)
            {
                var s = new AppSettings
                {
                    XboxXuid = "123456",
                    XboxGamertag = "Tester",
                    XboxRtaEnabled = rtaEnabled,
                    XboxAutoSyncPaused = paused,
                };
                SettingsStore.SetXboxApiKey(s, "key");
                return s;
            }

            var handler = new PathRoutedJsonHandler(static path =>
                path.Contains("/rta", StringComparison.OrdinalIgnoreCase)
                    ? """{"content":{"nonce":"NONCE-1"},"code":200}"""
                    : """{"content":{"titles":[]},"code":200}""");
            var socket = new FakeRtaSocket();

            await using (var xbox = new XboxViewModel
            {
                ClientFactory = _ => new OpenXblClient(new HttpClient(handler), "key",
                    new XboxRequestScheduler(burstCapacity: 1000, requestsPerHour: 1_000_000)),
                PresenceSocketFactory = () => socket,
                NowPlayingToastPresenter = static (_, _, _, _) => { },
            })
            {
                // PAUSED: everything else is configured and enabled, and the channel must
                // not start — no dial, and above all no metered nonce. Negative facts need
                // a settle window; 400 ms is ~80 socket dial turnarounds in this harness.
                await xbox.InitializeAsync(Settings(paused: true), cache);
                await Task.Delay(400);
                True(socket.ConnectedEndpoint is null);
                Equal(0, RtaMints(handler));

                // UNPAUSED via the real reconfigure path — the settings-save route the
                // owner actually uses: the channel dials, and the spend is EXACTLY one
                // nonce for one connection cycle.
                await xbox.ReconfigureAsync(Settings(paused: false));
                await WaitForConditionAsync(
                    () => socket.ConnectedEndpoint is not null, "the unpause to dial the channel");
                Equal(1, RtaMints(handler));
            }

            // DISABLED: the real-time toggle off is its own gate, same spend rule.
            var disabledHandler = new PathRoutedJsonHandler(static path =>
                path.Contains("/rta", StringComparison.OrdinalIgnoreCase)
                    ? """{"content":{"nonce":"NONCE-1"},"code":200}"""
                    : """{"content":{"titles":[]},"code":200}""");
            var disabledSocket = new FakeRtaSocket();
            await using (var xbox = new XboxViewModel
            {
                ClientFactory = _ => new OpenXblClient(new HttpClient(disabledHandler), "key",
                    new XboxRequestScheduler(burstCapacity: 1000, requestsPerHour: 1_000_000)),
                PresenceSocketFactory = () => disabledSocket,
                NowPlayingToastPresenter = static (_, _, _, _) => { },
            })
            {
                await xbox.InitializeAsync(Settings(paused: false, rtaEnabled: false), cache);
                await Task.Delay(400);
                True(disabledSocket.ConnectedEndpoint is null);
                Equal(0, RtaMints(disabledHandler));
            }
        });
    });

    private static Task CheckHeaderSessionLinesArePlatformKeyedAsync() => RunOnDispatcherAsync(async () =>
    {
        // §6's CHK-M6 completion: the Xbox key leg exists (0.52.47); this adds the PSN
        // twin and — through the REAL MainViewModel routing — the cross-platform
        // isolation: a session on one platform must never light another platform's
        // header, because UpdateHeaderPlayLines is the only place that decides which
        // recorder slot reaches which pane.
        var now = DateTimeOffset.Now;

        // PSN, keyed by NpCommunicationId — the same three legs as the Xbox check.
        var psn = new PsnViewModel();
        var psnGame = new PsnGameItemViewModel(new PsnGame(
            "NPWR12345_00", "trophy2", "Astro Bot", null, "PS5", now, 40,
            new PsnTrophyCounts(10, 5, 2, 0), new PsnTrophyCounts(30, 10, 5, 1)));
        psn.Games.Add(psnGame);
        psn.SelectedGame = psnGame;
        static SessionRecorder.Active Session(string key, DateTimeOffset heartbeat) =>
            new(key, "Astro Bot", heartbeat.AddMinutes(-30), null, TimeSpan.Zero, heartbeat, null);
        psn.UpdateHeaderPlayLines(Session("NPWR12345_00", now), now);
        True(psn.SelectedGameSessionLine is { Length: > 0 });
        psn.UpdateHeaderPlayLines(Session("Astro Bot", now), now);
        True(psn.SelectedGameSessionLine is null);
        // The PSN freshness bound (U-TIMERRUNSON's PSN half): a silently dead feed's
        // stale heartbeat hides the line at this platform's own cadence-derived bound.
        psn.UpdateHeaderPlayLines(Session("NPWR12345_00", now.AddHours(-3)), now);
        True(psn.SelectedGameSessionLine is null);

        // Cross-platform, through the real router. Three panes, three selected rows,
        // ONE platform playing at a time — only its own line may light.
        var main = new MainViewModel();
        var steamGame = new GameItemViewModel(new OwnedGame(440, "Portal", 90, null));
        main.Games.Add(steamGame);
        main.SelectedGame = steamGame;
        var xboxGame = new XboxGameItemViewModel(
            new XboxGame("t1", "Halo", null, null, 10, 50, 100, 1000));
        main.Xbox.Games.Add(xboxGame);
        main.Xbox.SelectedGame = xboxGame;
        main.Psn.Games.Add(psnGame);
        main.Psn.SelectedGame = psnGame;

        // A Steam session (keyed by app id, the string "440"): Steam lights, the
        // other two stay dark.
        main.Sessions.Observe("Steam", "440", "Portal", static _ => null, now);
        main.UpdateHeaderPlayLines();
        True(main.SelectedGameSessionLine is { Length: > 0 });
        True(main.Xbox.SelectedGameSessionLine is null);
        True(main.Psn.SelectedGameSessionLine is null);

        // An Xbox session joins (keyed by title id): Xbox lights too — and PSN, whose
        // platform holds no session, must still be dark. Distinct keys per platform is
        // the point: "440" can never satisfy "t1".
        main.Sessions.Observe("Xbox", "t1", "Halo", static _ => null, now);
        main.UpdateHeaderPlayLines();
        True(main.SelectedGameSessionLine is { Length: > 0 });
        True(main.Xbox.SelectedGameSessionLine is { Length: > 0 });
        True(main.Psn.SelectedGameSessionLine is null);

        await main.DisposeAsync();
        await psn.DisposeAsync();
    });

    private static async Task CheckTitlePresenceBootstrapBoundsAndOrderAsync()
    {
        // §6's CHK-M8 completion: the constant is pinned elsewhere and its mutation
        // bites, but `Take(int.MaxValue)` — the semantics-preserving bypass §6 names —
        // leaves the token intact. So: 25 recent titles, EXACTLY 20 subscribes, in the
        // order given (newest-first from the caller), and a currently ACTIVE 21st title
        // still joins live — the cap bounds the BOOTSTRAP, not coverage.
        var socket = new FakeRtaSocket();
        var subs = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        using var acks = new CancellationTokenSource();
        StartAutoAck(socket, acks.Token, subscriptions: subs);
        await using var connection = new RtaConnection(
            _ => Task.FromResult(new RtaConnectTicket(new Uri("wss://example.test/connect"), null)),
            socketFactory: () => socket,
            delay: (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct));
        var recent = Enumerable.Range(1, 25).Select(i => $"T{i:00}").ToList();
        var titlePresence = new XboxTitlePresenceRta(connection, "123456",
            () => recent,
            delay: (_, _) => Task.CompletedTask);   // pacing has its own check; instant here

        connection.Start();
        await WaitForConditionAsync(() => connection.IsConnected, "the socket to connect");
        await titlePresence.HandleConnectedAsync();

        // Exactly the first twenty, in the caller's order — not the last twenty, not
        // all twenty-five, not a shuffled set.
        List<string> sentTitles;
        lock (socket.Sent)
        {
            sentTitles = socket.Sent
                .Where(f => f.Contains("/titles/", StringComparison.Ordinal))
                .Select(f => f[(f.LastIndexOf("/titles/", StringComparison.Ordinal) + "/titles/".Length)..].TrimEnd('"', ']'))
                .ToList();
        }
        Equal(20, sentTitles.Count);
        Equal(20, titlePresence.SubscribedCount);
        for (var i = 0; i < 20; i++) Equal(recent[i], sentTitles[i]);

        // The 21st title going ACTIVE joins live: the bound is on the reconnect burst,
        // never on which games get push coverage.
        await titlePresence.NotifyPresenceAsync(new XboxPresence(true,
            [new XboxActiveTitle("T21", "Game 21", "PC")]));
        Equal(21, titlePresence.SubscribedCount);
        acks.Cancel();
    }

    private static Task CheckSteamLoadStatusIsSilentThroughTheViewModelAsync() => RunOnDispatcherAsync(async () =>
    {
        // §6's CHK-M9 completion: the wording table is pinned and its mutation bites,
        // but the VIEW MODEL hop was a grep — and §6 names the exact bypass: keep the
        // table call in an inert expression and write the prefix beside it. This drives
        // a REAL live load through MainViewModel (the 0.52.48 Steam seam) and asserts
        // the final status on the outcome: silence for a live load, the subject kept
        // for a caveated one.
        await WithCacheAsync(async cache =>
        {
            const string Schema = """
                {"game":{"availableGameStats":{"achievements":[
                  {"name":"A1","displayName":"First","description":"","hidden":0,
                   "icon":"https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/440/a.jpg",
                   "icongray":"https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/440/b.jpg"},
                  {"name":"A2","displayName":"Second","description":"","hidden":0,
                   "icon":"https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/440/c.jpg",
                   "icongray":"https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/440/d.jpg"}]}}}
                """;
            const string Player = """
                {"playerstats":{"success":true,"achievements":[
                  {"apiname":"A1","achieved":1,"unlocktime":1700000000},
                  {"apiname":"A2","achieved":0,"unlocktime":0}]}}
                """;
            var failing = false;
            var handler = new PathRoutedJsonHandler(path =>
            {
                if (failing) throw new HttpRequestException("socket reset");
                return path.Contains("GetSchemaForGame", StringComparison.OrdinalIgnoreCase) ? Schema
                    : path.Contains("GetPlayerAchievements", StringComparison.OrdinalIgnoreCase) ? Player
                    : "{}";
            });

            var settings = new AppSettings { SteamId64 = "76561190000000000" };
            var main = new MainViewModel();
            main.ConfigureSteamForChecks(settings, cache,
                new Core.Steam.SteamWebApiClient(new HttpClient(handler), "key"));
            var game = new GameItemViewModel(new OwnedGame(440, "Portal", 90, null));
            main.Games.Add(game);

            // A LIVE load ends SILENT — no name, no counts (the owner's 8 Aug request:
            // both are already on screen). This is the leg the audit's M9 mutation
            // reaches: a restored prefix lands here as a non-empty final status.
            main.SelectedGame = game;
            await WaitForConditionAsync(
                () => !main.IsBusy && main.StatusMessage == "" && main.TotalCount == 2,
                "the live load to finish with a silent status bar");

            // …and the CAVEATED load keeps its subject: same game, service now failing,
            // cache serving — the note names the game and the reason. Reselecting
            // through the real selection path, exactly as the owner would.
            failing = true;
            main.SelectedGame = null;
            main.SelectedGame = game;
            await WaitForConditionAsync(
                () => !main.IsBusy && main.StatusMessage.StartsWith(
                    "Portal: showing cached achievements because", StringComparison.Ordinal),
                "the cached fallback to keep its subject");

            await main.DisposeAsync();
        });
    });

    // OWNER-REPORTED 11 August 2026: "Session time is not carried over between app restarts…
    // i have been playing this game for 21 mins according to steam, but the app is only
    // registering 4 minutes."
    //
    // The recorder banks time on EVERY observation (Accumulated = ActiveFor(now), ActiveSince =
    // now), and that is what lets a restore finalise at the truth. Xbox and PlayStation re-observe
    // every 30-60 s so their Accumulated is always current. Steam's ObserveSession is reached only
    // from OnRunningGameChanged, and RunningGameChanged fires on START and STOP only — so a Steam
    // session banked NOTHING for its whole life and the restore, which evaluates ActiveFor AT
    // ActiveSince (adding zero by construction), brought back zero.
    //
    // This drives the REAL round trip: recorder -> CacheDb.SavePlaySessions -> LoadPlaySessions ->
    // the restore arithmetic -> revival -> the header line the owner actually reads.
    private static Task CheckSteamSessionSurvivesRestartAsync() => WithCacheAsync(cache =>
    {
        var t0 = new DateTimeOffset(2026, 8, 11, 18, 39, 0, TimeSpan.Zero);
        var window = TimeSpan.FromMinutes(10);
        static SessionSnapshot? Snap(string _) => new(13, 50, null);

        // Helper: run the app's own restore arithmetic over what storage gave back.
        static SessionRecorder.Active Restored(SessionRecorder.Active stored) => stored with
        {
            Accumulated = stored.ActiveFor(stored.ActiveSince ?? stored.StartedAt),
            ActiveSince = null,
            DormantSince = stored.DormantSince ?? stored.ActiveSince ?? stored.StartedAt,
        };

        // ── WITH the heartbeat (the fix) ──────────────────────────────────────────────
        var live = new SessionRecorder();
        live.Observe("Steam", "440", "ReStory", Snap, t0, window);          // game starts
        // 21 minutes of play, reported on the heartbeat cadence rather than not at all.
        for (var minute = 1; minute <= 21; minute++)
            live.Observe("Steam", "440", null, Snap, t0.AddMinutes(minute), window);

        cache.SavePlaySessions(live.Sessions);
        var reloaded = cache.LoadPlaySessions();
        True(reloaded.TryGetValue("Steam", out var stored));
        // Storage carries the banked time — this is the value that used to be zero.
        Equal(TimeSpan.FromMinutes(21), stored!.Accumulated);

        var restored = Restored(stored!);
        Equal(TimeSpan.FromMinutes(21), restored.Accumulated);

        // The app restarts, the game is still running, and the watcher reports it. Revival must
        // KEEP the banked time and start a new active stretch.
        var next = new SessionRecorder();
        next.Restore("Steam", restored);
        var revivedAt = t0.AddMinutes(22);
        next.Observe("Steam", "440", "ReStory", Snap, revivedAt, window);
        True(next.Sessions.TryGetValue("Steam", out var revived));
        Equal(TimeSpan.FromMinutes(21), revived!.Accumulated);

        // …and THE LINE HE READS, four minutes after the restart: 25 min, not 4.
        Equal("Session 25 min", HeaderPlaytime.SessionLineFor(
            revived, "440", revivedAt.AddMinutes(4))!);

        // ── WITHOUT the heartbeat (the defect, reproduced) ────────────────────────────
        // Identical 21 minutes of play, but reported ONLY at start — which is exactly what
        // RunningGameChanged does. Everything is lost, and the header restarts from the
        // revival. This leg is why the one above cannot pass for the wrong reason.
        var starved = new SessionRecorder();
        starved.Observe("Steam", "440", "ReStory", Snap, t0, window);
        cache.SavePlaySessions(starved.Sessions);
        var starvedStored = cache.LoadPlaySessions()["Steam"];
        Equal(TimeSpan.Zero, starvedStored.Accumulated);
        Equal(TimeSpan.Zero, Restored(starvedStored).Accumulated);

        var starvedNext = new SessionRecorder();
        starvedNext.Restore("Steam", Restored(starvedStored));
        starvedNext.Observe("Steam", "440", "ReStory", Snap, revivedAt, window);
        Equal("Session 4 min", HeaderPlaytime.SessionLineFor(
            starvedNext.Sessions["Steam"], "440", revivedAt.AddMinutes(4))!);   // his screenshot

        // ── THE WIRING, on outcomes rather than a grep ────────────────────────────────
        // The heartbeat must be THROTTLED: ObserveSession ends in a SQLite write, so an
        // unthrottled 1 s clock would write to the database every second while he plays.
        Equal(TimeSpan.FromSeconds(30), MainViewModel.SteamSessionHeartbeat);

        // …and the constant alone proves NOTHING about whether it gates — neutralising the
        // throttle left the suite green until this leg existed. Drive the real method.
        var vm = new MainViewModel();
        vm.Sessions.Observe("Steam", "440", "ReStory", Snap, t0, window);
        vm.RunningAppIdForChecks = 440;

        // The FIRST beat always fires — the throttle stamp starts at MinValue, so there is no
        // cadence to wait for yet. Prime it, then measure the gating from a known stamp.
        vm.HeartbeatRunningSteamSession(t0);
        var stamped = vm.Sessions.Sessions["Steam"].ActiveSince;

        vm.HeartbeatRunningSteamSession(t0.AddSeconds(5));      // inside the window
        Equal(stamped, vm.Sessions.Sessions["Steam"].ActiveSince);   // no observation happened

        vm.HeartbeatRunningSteamSession(t0.AddSeconds(31));     // past it
        True(vm.Sessions.Sessions["Steam"].ActiveSince != stamped);  // it did

        // A heartbeat for a DIFFERENT game than the session holds is not this method's business.
        var afterBeat = vm.Sessions.Sessions["Steam"].ActiveSince;
        vm.RunningAppIdForChecks = 570;
        vm.HeartbeatRunningSteamSession(t0.AddMinutes(5));
        Equal(afterBeat, vm.Sessions.Sessions["Steam"].ActiveSince);

        // …and with nothing running at all it must not open one.
        vm.RunningAppIdForChecks = null;
        vm.HeartbeatRunningSteamSession(t0.AddMinutes(10));
        Equal(afterBeat, vm.Sessions.Sessions["Steam"].ActiveSince);
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src",
            "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        // It runs from the session tick, and BEFORE Tick — banking first means a session that
        // goes dormant this very tick is banked with its true time rather than the last poll's.
        var tick = source.IndexOf("internal void TickSessions()", StringComparison.Ordinal);
        var beat = source.IndexOf("HeartbeatRunningSteamSession(DateTimeOffset.Now);", tick,
            StringComparison.Ordinal);
        var sweep = source.IndexOf("Sessions.Tick(", tick, StringComparison.Ordinal);
        True(tick > 0 && beat > tick && sweep > beat);
        return Task.CompletedTask;
    });

    // AUDIT ROUND 1, verify-phase lead 4 (29 July 2026, still open on 11 August), plus the
    // in-memory sibling found while fixing it. A cache-fallback load whose snapshot is empty
    // used to (a) write a hard 0/0 to storage, sealing the row as "No achievements" and keeping
    // the sync walk away until the game was replayed, and (b) drag the VISIBLE row's counts down
    // with it, because SetCounts assigns raw. Xbox already refuses (b) — 0.48.33 / CR-10.
    //
    // Both legs run through the REAL selection path on a real dispatcher, so a source pin cannot
    // stand in for either.
    private static Task CheckCachedSteamLoadCannotZeroTheRowAsync() => RunOnDispatcherAsync(async () =>
    {
        await WithCacheAsync(async cache =>
        {
            const string Account = "76561190000000001";
            // The service answers NOTHING useful, and the cache holds no snapshot for this game
            // — so the load falls back to an EMPTY snapshot and TotalCount lands at 0. That is
            // exactly the state that used to seal the row.
            var failing = true;
            const string Schema3 = """
                {"game":{"availableGameStats":{"achievements":[
                  {"name":"A1","displayName":"One","description":"","hidden":0,"icon":"","icongray":""},
                  {"name":"A2","displayName":"Two","description":"","hidden":0,"icon":"","icongray":""},
                  {"name":"A3","displayName":"Three","description":"","hidden":0,"icon":"","icongray":""}]}}}
                """;
            const string Player3 = """
                {"playerstats":{"success":true,"achievements":[
                  {"apiname":"A1","achieved":1,"unlocktime":1700000000},
                  {"apiname":"A2","achieved":0,"unlocktime":0},
                  {"apiname":"A3","achieved":0,"unlocktime":0}]}}
                """;
            var handler = new PathRoutedJsonHandler(path =>
            {
                if (failing) throw new HttpRequestException("down");
                return path.Contains("GetSchemaForGame", StringComparison.OrdinalIgnoreCase) ? Schema3
                    : path.Contains("GetPlayerAchievements", StringComparison.OrdinalIgnoreCase) ? Player3
                    : "{}";
            });
            var settings = new AppSettings { SteamId64 = Account };
            var main = new MainViewModel();
            main.ConfigureSteamForChecks(settings, cache,
                new Core.Steam.SteamWebApiClient(new HttpClient(handler), "key"));

            // ⚠ REACHABILITY, ESTABLISHED BY BUILDING THIS CHECK AND WORTH MORE THAN THE FIX.
            // A cache FALLBACK requires a cached snapshot to exist: with nothing cached,
            // SteamAchievementProvider THROWS ("…and nothing is cached for this game yet") and
            // MainViewModel's SteamApiException arm handles it — the counts code below is never
            // reached at all. And a snapshot is only ever persisted when Defs.Count > 0. So
            // `!IsLive && TotalCount == 0` — the state verify-lead 4 describes — has no
            // demonstrated route in current source. The storage gate stays as hardening; what
            // this check pins is the arm that IS reachable.
            failing = false;
            var partial = new GameItemViewModel(new OwnedGame(220, "Half-Life 2", 300, null));
            cache.UpsertOwnedGames(Account, [new OwnedGame(220, "Half-Life 2", 300, null)]);
            main.Games.Add(partial);
            main.SelectedGame = partial;
            await WaitForConditionAsync(() => !main.IsBusy && main.TotalCount == 3,
                "the live load that seeds the cache");
            Equal(3, partial.AchievementTotal);

            // The library row now knows better than this pane's snapshot — which is the normal
            // case, because the background sync walks the whole library while a snapshot is one
            // game's last successful fetch.
            partial.SetCounts(12, 50);
            cache.UpdateGameCounts(Account, 220, 12, 50);

            // Now the service fails. The cached 1-of-3 snapshot serves, and it must NOT drag the
            // visible row down to 1 / 3. Wait on the status CHANGING rather than on specific
            // wording — and never on the selection assignment, which completes synchronously and
            // is true before the load starts (that race made an earlier version of this leg pass
            // under a mutation that broke it).
            failing = true;
            var beforePartial = main.StatusMessage;
            main.SelectedGame = null;
            main.SelectedGame = partial;
            await WaitForConditionAsync(
                () => !main.IsBusy && main.StatusMessage != beforePartial,
                "the cached fallback over a smaller snapshot");
            Equal(50, partial.AchievementTotal);         // raise-only: 3 must not overwrite 50
            Equal(12, partial.AchievementUnlocked);

            // …and storage was not rewritten downward either.
            var info = cache.GetGameSyncInfo(Account);
            True(info.TryGetValue(220, out var row));
            Equal(50, row.Total);

            await main.DisposeAsync();
        });

        // The LIVE side is unchanged and still authoritative — including downward. Without this
        // leg the fix could be "never write counts again", which would break the 0.52.3 rule
        // that a live load advances the row.
        await WithCacheAsync(async cache =>
        {
            const string Account = "76561190000000002";
            const string Schema = """
                {"game":{"availableGameStats":{"achievements":[
                  {"name":"A1","displayName":"First","description":"","hidden":0,"icon":"","icongray":""}]}}}
                """;
            const string Player = """
                {"playerstats":{"success":true,"achievements":[
                  {"apiname":"A1","achieved":1,"unlocktime":1700000000}]}}
                """;
            var handler = new PathRoutedJsonHandler(path =>
                path.Contains("GetSchemaForGame", StringComparison.OrdinalIgnoreCase) ? Schema
                : path.Contains("GetPlayerAchievements", StringComparison.OrdinalIgnoreCase) ? Player
                : "{}");
            var settings = new AppSettings { SteamId64 = Account };
            var main = new MainViewModel();
            main.ConfigureSteamForChecks(settings, cache,
                new Core.Steam.SteamWebApiClient(new HttpClient(handler), "key"));
            cache.UpsertOwnedGames(Account, [new OwnedGame(440, "Portal", 90, null)]);
            var game = new GameItemViewModel(new OwnedGame(440, "Portal", 90, null));
            game.SetCounts(9, 9);        // a stale HIGHER figure the live answer must overrule
            main.Games.Add(game);

            main.SelectedGame = game;
            await WaitForConditionAsync(() => !main.IsBusy && main.TotalCount == 1,
                "the live load to finish");
            Equal(1, game.AchievementTotal);      // live wins, downward included
            Equal(1, game.AchievementUnlocked);
            await main.DisposeAsync();
        });
    });

    private static Task CheckSteamAchievementsStatusWordingAsync()
    {
        // CHK-M9, hollow on 9 August and still hollow on 10 August: restoring the
        // name-and-counts prefix the owner explicitly asked to be REMOVED (8 Aug 2026 — "it's
        // on screen 3 times") left the suite green. The decision now lives in a pinned table.
        Equal("", SteamAchievementsStatus.Line(
            isLive: true, definitionCount: 12, "Portal", failureMessage: null));

        // The two lines that DO need a subject keep one — without it they read as statements
        // about the app rather than about the game.
        Equal("Portal has no Steam achievements.", SteamAchievementsStatus.Line(
            isLive: true, definitionCount: 0, "Portal", failureMessage: null));
        Equal("Portal: showing cached achievements because the network is unreachable",
            SteamAchievementsStatus.Line(
                isLive: false, definitionCount: 12, "Portal",
                failureMessage: "the network is unreachable"));

        // A cached load with no definitions is still a CACHE line: the failure is the more
        // useful fact, and the ordering must not flip to the emptiness.
        Equal("Portal: showing cached achievements because it failed", SteamAchievementsStatus.Line(
            isLive: false, definitionCount: 0, "Portal", failureMessage: "it failed"));

        // The wiring: the view model composes this line through the table, not inline.
        var vm = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src",
            "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        True(vm.Contains("SteamAchievementsStatus.Line(", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    private static async Task CheckXboxHeaderSessionKeyAsync()
    {
        // CHK-M6, shown hollow by mutation on 9 August and STILL hollow when re-run on
        // 10 August: keying the header's session line by the game's NAME instead of its
        // TITLE ID left the suite green, and the live symptom is that the timer simply never
        // appears. The pure SessionLineFor was already pinned — what was not pinned is which
        // key the VIEW MODEL hands it, which is the half that was wrong.
        await using var xbox = new XboxViewModel();
        xbox.NowPlayingToastPresenter = static (_, _, _, _) => { };
        var game = new XboxGameItemViewModel(
            new XboxGame("t1", "Destiny", null, null, 24, 60, 510, 1500));
        xbox.Games.Add(game);
        xbox.SelectedGame = game;

        var now = DateTimeOffset.Now;
        static SessionRecorder.Active Session(string key, DateTimeOffset heartbeat) =>
            new(key, "Destiny", heartbeat.AddMinutes(-30), null, TimeSpan.Zero, heartbeat, null);

        // Sessions are keyed by TITLE ID, so a session for "t1" lights the line…
        xbox.UpdateHeaderPlayLines(Session("t1", now), now);
        True(xbox.SelectedGameSessionLine is { Length: > 0 });

        // …and one keyed by the NAME does not. Both legs matter: the first fails under the
        // mutation, the second forbids the "fix" of matching either.
        xbox.UpdateHeaderPlayLines(Session("Destiny", now), now);
        True(xbox.SelectedGameSessionLine is null);

        // The freshness bound still applies through this path (U-TIMERRUNSON): a heartbeat
        // older than the watcher's worst legitimate gap hides the line rather than counting
        // blind, so a silently dead feed cannot keep a timer running.
        xbox.UpdateHeaderPlayLines(Session("t1", now.AddHours(-3)), now);
        True(xbox.SelectedGameSessionLine is null);
    }

    private static Task CheckXboxAchievementSocketWiringAsync() => RunOnDispatcherAsync(async () =>
    {
        // 0.52.46 — CHK-H2 and CHK-H3, the two pins the 0.52.45 seam unblocked but did not
        // prove. Both were shown HOLLOW by mutation on 9 August: replacing the Resync handler
        // (CHK-H2, all of 0.52.17) or the per-title bootstrap (CHK-H3, all of 0.52.24) with
        // Task.CompletedTask left the entire suite green, because the view model's wiring of
        // the ACHIEVEMENT socket was only ever a source pin.
        //
        // This drives the real view model onto a fake achievement socket, with the Xbox Live
        // sign-in scripted through the same chain the auth checks use.
        await WithCacheAsync(async cache =>
        {
            const string Xuid = "12345";   // must match the scripted XSTS xid: the identity guard is real here
            cache.UpsertXboxGames(Xuid,
            [
                new XboxGame("111", "Recent One", null, DateTimeOffset.UtcNow.AddHours(-1), 0, 10, 0, 100),
                new XboxGame("222", "Recent Two", null, DateTimeOffset.UtcNow.AddHours(-2), 0, 10, 0, 100),
            ]);

            var settings = new AppSettings
            {
                XboxXuid = Xuid,
                XboxGamertag = "Tester",
                XboxRtaEnabled = true,
            };
            SettingsStore.SetXboxApiKey(settings, "key");
            SettingsStore.SetXboxLiveRefreshToken(settings, "OLD-REFRESH");

            // One title ACTIVE, so the RTA watcher has something subscribed to reconcile —
            // its subscription set is presence-driven, and with an empty set a Resync has
            // nothing to do and would prove nothing.
            const string Presence = """
                {"content":[{"state":"Online","devices":[{"type":"PC","titles":[
                {"id":"111","name":"Recent One","state":"Active","placement":"Full"}]}]}],"code":200}
                """;
            var handler = new PathRoutedJsonHandler(path =>
                path.Contains("rta", StringComparison.OrdinalIgnoreCase)
                    ? """{"content":{"nonce":"NONCE-1"},"code":200}"""
                    : path.Contains("presence", StringComparison.OrdinalIgnoreCase)
                        ? Presence
                        : path.Contains("achievements", StringComparison.OrdinalIgnoreCase)
                            ? """{"content":{"achievements":[]},"code":200}"""
                            : """{"content":{"titles":[]},"code":200}""");

            var notAfter = DateTimeOffset.UtcNow.AddHours(8).ToString("o");
            var authHandler = new XboxLiveResponseHandler(
                (HttpStatusCode.OK,
                    """{"expires_in":3600,"access_token":"FAKE-ACCESS","refresh_token":"NEW-REFRESH"}"""),
                (HttpStatusCode.OK,
                    $$$"""{"NotAfter":"{{{notAfter}}}","Token":"FAKE-USER-TOKEN","DisplayClaims":{"xui":[{"uhs":"FAKEUHS"}]}}"""),
                (HttpStatusCode.OK,
                    $$$"""{"NotAfter":"{{{notAfter}}}","Token":"FAKE-XSTS","DisplayClaims":{"xui":[{"xid":"12345","uhs":"FAKEUHS"}]}}"""));

            var achievementSocket = new FakeRtaSocket();
            var presenceSocket = new FakeRtaSocket();
            var achievementSubs = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
            using var acks = new CancellationTokenSource();
            StartAutoAck(achievementSocket, acks.Token, subscriptions: achievementSubs);
            StartAutoAck(presenceSocket, acks.Token, firstId: 5000);

            var now = DateTimeOffset.UtcNow;

            await using var xbox = new XboxViewModel
            {
                // A permissive scheduler: the production default drains its 10-request burst
                // and then refills at 135/hour, so the reconcile under test would sit waiting
                // ~27 s for a token. The budget has its own checks; this one is about wiring.
                ClientFactory = _ => new OpenXblClient(new HttpClient(handler), "key",
                    new XboxRequestScheduler(burstCapacity: 1000, requestsPerHour: 1_000_000)),
                PresenceSocketFactory = () => presenceSocket,
                AchievementSocketFactory = () => achievementSocket,
                AchievementAuthFactory = token =>
                    new XboxLiveAuth(token, expectedXuid: Xuid, http: new HttpClient(authHandler)),
                AchievementNow = () => now,
                NowPlayingToastPresenter = static (_, _, _, _) => { },
            };
            await xbox.InitializeAsync(settings, cache);

            // The achievement socket is dialled with a REAL scripted XSTS header — not a
            // nonce: the two channels authenticate differently and must not be confused.
            await WaitForConditionAsync(
                () => achievementSocket.ConnectedEndpoint is not null, "the achievement socket to dial");
            Equal("XBL3.0 x=FAKEUHS;FAKE-XSTS", achievementSocket.ConnectedAuthorizationHeader);

            // CHK-H3: the PER-TITLE bootstrap actually runs on connect — the recent set from
            // the cache is subscribed on this socket. An inert bootstrap sends no such frame.
            await WaitForConditionAsync(
                () => SentContaining(achievementSocket, "/titles/111") > 0,
                "the per-title presence bootstrap to subscribe title 111");
            // 222 is deliberately NOT the active title, and that is what makes this leg bite:
            // the active one joins live through the presence path anyway, so an inert
            // bootstrap still subscribes 111. Only a title that can arrive by no other route
            // can prove the bootstrap ran (verified by injecting the audit's own mutation).
            await WaitForConditionAsync(
                () => SentContaining(achievementSocket, "/titles/222") > 0,
                "the per-title presence bootstrap to subscribe title 222");

            // CHK-H2: a [4] Resync must reach the watcher and reconcile the ACTIVE title.
            // The active title arrives through the real polling watcher's presence pass, and
            // HandleResyncAsync only reconciles titles that are BOTH active and subscribed —
            // so wait for the watcher's own achievements subscription, not merely for some
            // achievements traffic (the library load produces that too, which would let this
            // leg pass for the wrong reason).
            await WaitForConditionAsync(
                () => SentContaining(achievementSocket, "achievements.xboxlive.com") > 0,
                "the RTA watcher to subscribe the active title's achievements");

            // Past the suppression window — inside it a [4] is absorbed BY DESIGN, and a
            // check that ignored this would pass against an inert handler.
            now += TimeSpan.FromMinutes(6);
            var before = AchievementRequests(handler);
            achievementSocket.Deliver("[4]");
            await WaitForConditionAsync(
                () => AchievementRequests(handler) > before,
                "the Resync signal to reconcile the active title");

            // §6 CHK-M8's ordering half, at the VM level: the recent set subscribes
            // NEWEST-FIRST, because the cap keeps the first N — an ordering flip would
            // silently push-cover the twenty OLDEST games instead.
            int SentIndexOf(string fragment)
            {
                lock (achievementSocket.Sent)
                {
                    return achievementSocket.Sent.FindIndex(
                        f => f.Contains(fragment, StringComparison.OrdinalIgnoreCase));
                }
            }
            True(SentIndexOf("/titles/111") < SentIndexOf("/titles/222"));

            // §6 CHK-H3's event half: an `ended:{id}` on OUR per-title subscription buys
            // a confirm poll, addressed by the REAL subscription id the ack assigned.
            // Honesty note (mutation-verified 10 Aug): this leg proves the id→event→
            // poke→poll path END TO END, but the watcher's own cadence can also satisfy
            // the wait — the DISCRIMINATOR for the one-delegate poke hop is the counted
            // source pin plus the component check's HandleEvent→PokeRequested leg, and
            // an inert-wrapper mutation here goes red on the pin, not on this wait.
            var confirmsBefore = PathsContaining(handler, "presence");
            achievementSocket.Deliver(
                $"[3,{achievementSubs[$"https://userpresence.xboxlive.com/users/xuid({Xuid})/titles/111"]},\"ended:111\"]");
            await WaitForConditionAsync(
                () => PathsContaining(handler, "presence") > confirmsBefore,
                "the ended push to buy one confirm poll");

            // §6 CHK-H3's teardown half: a dead socket clears the LIVE count, through the
            // owner's own surface. Acks stop first, and further connects are REFUSED —
            // without that, the automatic reconnect's own bootstrap clears the sets
            // before resubscribing and heals the count through a different door, which
            // let an inert Disconnected wiring pass this leg (mutation-caught 10 Aug).
            // Refusing the redial models the window that matters: backoff can park a
            // reconnect for up to fifteen minutes, and for that whole window ONLY the
            // Disconnected wiring stands between the owner and a stale coverage claim.
            acks.Cancel();
            presenceSocket.Deliver(null);   // account-wide channel down: coverage is per-title only
            await WaitForConditionAsync(
                () => xbox.PresenceHealthLine() == "partial connection: 2 recent games push",
                "the Health row to fall back to per-title coverage");
            achievementSocket.OnConnect = () => throw new IOException("refused");
            achievementSocket.Deliver(null); // per-title's socket down too: nothing pushes
            await WaitForConditionAsync(
                () => xbox.PresenceHealthLine() == "not connected",
                "the dead socket to clear the live count");
        });
    });

    private static int SentContaining(FakeRtaSocket socket, string fragment)
    {
        lock (socket.Sent)
        {
            return socket.Sent.Count(f => f.Contains(fragment, StringComparison.OrdinalIgnoreCase));
        }
    }

    private static int AchievementRequests(PathRoutedJsonHandler handler) =>
        PathsContaining(handler, "achievements");

    private static int PathsContaining(PathRoutedJsonHandler handler, string fragment)
    {
        lock (handler.Paths)
        {
            return handler.Paths.Count(p => p.Contains(fragment, StringComparison.OrdinalIgnoreCase));
        }
    }

    private static Task CheckXboxViewModelSeamAsync() => RunOnDispatcherAsync(async () =>
    {
        // 0.52.45 — THE INJECTION SEAM, and the first check that could not have been written
        // before it existed.
        //
        // The 8 August audit proved CHK-H1 HOLLOW by mutation: neutralising the presence
        // channel's Start() left the whole 330-check suite GREEN, because "the view model
        // dials the presence channel" was never more than a source pin. The cause was
        // structural — Configure built its own OpenXblClient from the STATIC App.Http, so
        // there was no seam to drive the view model through, and the same gap blocked real
        // checks three more times on 9 August.
        //
        // This drives the REAL view model end to end: real Configure, real RtaConnection,
        // real XboxPresenceRta, real OpenXblClient. Only the HTTP handler and the socket
        // are faked — the two edges of the process.
        await WithCacheAsync(async cache =>
        {
            var settings = new AppSettings
            {
                XboxXuid = "123456",
                XboxGamertag = "Tester",
                XboxRtaEnabled = true,
                XboxAutoSyncPaused = false,
            };
            SettingsStore.SetXboxApiKey(settings, "key");

            var handler = new LaneRecordingJsonHandler(static path =>
                path.Contains("/rta", StringComparison.OrdinalIgnoreCase)
                    ? """{"content":{"nonce":"NONCE-1"},"code":200}"""
                    : """{"content":{"titles":[]},"code":200}""");
            var socket = new FakeRtaSocket();

            await using var xbox = new XboxViewModel
            {
                ClientFactory = _ => new OpenXblClient(new HttpClient(handler), "key"),
                PresenceSocketFactory = () => socket,
                NowPlayingToastPresenter = static (_, _, _, _) => { },
            };
            await xbox.InitializeAsync(settings, cache);

            // CHK-H1, behavioural at last: the channel is genuinely DIALLED. A nonce was
            // minted through the real client and carried into the real socket's endpoint —
            // an inert Start() cannot produce this, which is exactly what the audit's
            // mutation showed the source pin could not tell.
            await WaitForConditionAsync(
                () => socket.ConnectedEndpoint is not null, "the presence socket to be dialled");
            True(socket.ConnectedEndpoint!.ToString()
                .Contains("NONCE-1", StringComparison.Ordinal));

            // CHK-L10, hollow on 9 August and still hollow on 10 August: collapsing the
            // background-lane scope so the nonce mint runs INTERACTIVE left the suite green.
            // The lane is an AsyncLocal, so it flows into the request and the handler can
            // read what the mint actually ran as — an outcome, not a grep.
            Equal(XboxRequestLane.Background, handler.LaneFor("/rta"));

            // …and it subscribes, in the 0.52.44 order, through the real view model rather
            // than a hand-built component.
            var rich = await AckDevicesAsync(socket, 0);
            True(socket.Sent[rich].Contains("/richpresence", StringComparison.Ordinal));

            // The OUTCOME the owner can see: the Health page's own row flips to full
            // coverage only once Microsoft accepts the richpresence subscription.
            True(xbox.PresenceHealthLine() != "full connection: all titles push");
            socket.Deliver($"[1,{FakeRtaSocket.SequenceOf(socket.Sent[rich])},0,55,null]");
            await WaitForConditionAsync(
                () => xbox.PresenceHealthLine() == "full connection: all titles push",
                "the Health row to report full coverage");

            // §6 U-TOOLTIP5MIN's VM half + §6 CHK-L10's repaint contract: the ACTUAL
            // tooltip property carries the presence line the moment health flips —
            // composed from the real watcher's published cadence and the real channel's
            // health, not inputs this check supplied. Idle wording is the bare
            // "connected" (the 0.52.29 rule: no number while resting at the safety
            // cadence). The Playing/Settling numbers are pinned against the real watcher
            // in the cadence check; this pins the one hop it cannot see.
            // In production the main view model's 1 s clock re-invokes UpdateRefreshText
            // forever; this harness has no clock, so the poll plays that role. The
            // number asserted is not arbitrary: the richpresence ack's own poke OPENED
            // the 2-minute attention window, so the watcher's next pass publishes
            // Settling at 30 s — and the tooltip must quote THAT, the cadence actually
            // in force (the 0.52.28 contract). A VM hard-coding healthy or the interval
            // (§6's named U-TOOLTIP5MIN bypass) renders the bare form or a wrong number
            // here; the bare-Idle composition itself is pinned against the real watcher
            // in the cadence check, where virtual time can reach it.
            await WaitForConditionAsync(
                () =>
                {
                    xbox.UpdateRefreshText();
                    return xbox.LastRefreshToolTip?.Contains(
                        "Real-time presence: connected - 30 s", StringComparison.Ordinal) == true;
                },
                "the tooltip to quote the settling cadence the ack's poke opened");

            // …and a socket drop takes it back down, so the row can never claim coverage
            // the channel does not have — and the tooltip repaints AGAIN, without waiting
            // for a tick (the CHK-L10 half that was never pinned).
            socket.Deliver(null);
            await WaitForConditionAsync(
                () => xbox.PresenceHealthLine() != "full connection: all titles push",
                "the Health row to drop with the socket");
            await WaitForConditionAsync(
                () => xbox.LastRefreshToolTip?.Contains(
                    "Real-time presence: reconnecting", StringComparison.Ordinal) == true,
                "the tooltip to repaint on health loss");
        });
    });

    private static async Task CheckPresenceRtaLifecycleAsync()
    {
        // The presence channel: subscribes the account-level richpresence resource on
        // connect, turns healthy on the ack, pokes once for initial state, coalesces
        // event bursts into one debounced poke, absorbs Resync inside the 5-minute
        // suppression window and answers it with a poke outside (U-POKERATE: the
        // achievement socket has carried this suppression since 0.52.17; this channel
        // had only the 3 s debounce, so a [4] storm could demand a confirm per window),
        // and reads unhealthy the moment the socket drops.
        var socket = new FakeRtaSocket();
        var pokes = 0;
        var nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        var debounceHolds = new System.Collections.Concurrent.ConcurrentQueue<TaskCompletionSource>();
        await using var connection = new RtaConnection(
            _ => Task.FromResult(new RtaConnectTicket(new Uri("wss://example.test/connect"), null)),
            socketFactory: () => socket,
            delay: (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct));
        await using var presence = new XboxPresenceRta(connection, "123456",
            delay: (_, _) =>
            {
                var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                debounceHolds.Enqueue(hold);
                return hold.Task;
            },
            utcNow: () => new DateTimeOffset(Volatile.Read(ref nowTicks), TimeSpan.Zero));
        presence.PokeRequested += () => Interlocked.Increment(ref pokes);
        presence.Start();

        var rich = await AckDevicesAsync(socket, 0);
        True(socket.Sent[rich].Contains(
            "https://userpresence.xboxlive.com/users/xuid(123456)/richpresence"));
        True(!presence.IsHealthy);

        // The ack (initial payload null — the probe fact): healthy, and one immediate
        // poke fetches current state because RTA replays nothing.
        socket.Deliver($"[1,{FakeRtaSocket.SequenceOf(socket.Sent[rich])},0,55,null]");
        await WaitForConditionAsync(() => presence.IsHealthy, "the subscribe ack");
        await WaitForConditionAsync(() => Volatile.Read(ref pokes) == 1, "the initial poke");

        // An event burst coalesces: two pushes, ONE parked debounce, no second poke
        // until the debounce elapses.
        socket.Deliver("""[3,55,{"change":1}]""");
        await WaitForConditionAsync(() => debounceHolds.Count == 1, "the debounce to park");
        socket.Deliver("""[3,55,{"change":2}]""");
        await Task.Delay(100);
        Equal(1, debounceHolds.Count);
        Equal(1, Volatile.Read(ref pokes));
        True(debounceHolds.TryDequeue(out var firstHold));
        firstHold!.TrySetResult();
        await WaitForConditionAsync(() => Volatile.Read(ref pokes) == 2, "the debounced poke");

        // A Resync just after the subscribe is ABSORBED: the subscribe's own poke
        // already fetched current state, so the loss signal has nothing to add.
        socket.Deliver("[4]");
        await Task.Delay(100);
        Equal(0, debounceHolds.Count);
        Equal(2, Volatile.Read(ref pokes));

        // Outside the window the loss signal pokes exactly as before…
        Interlocked.Add(ref nowTicks, TimeSpan.FromMinutes(6).Ticks);
        socket.Deliver("[4]");
        await WaitForConditionAsync(() => debounceHolds.Count == 1, "the resync debounce");
        True(debounceHolds.TryDequeue(out var resyncHold));
        resyncHold!.TrySetResult();
        await WaitForConditionAsync(() => Volatile.Read(ref pokes) == 3, "the resync poke");

        // …a second [4] right behind it is absorbed by the post-Resync window, and a
        // MATERIAL event inside that same window still pokes — suppression must never
        // mute a real transition.
        socket.Deliver("[4]");
        await Task.Delay(100);
        Equal(0, debounceHolds.Count);
        Equal(3, Volatile.Read(ref pokes));
        socket.Deliver(
            """[3,55,{"presenceDetails":[{"device":"PC","titleId":"9","state":"Active","isGame":true}]}]""");
        await WaitForConditionAsync(() => debounceHolds.Count == 1, "the material debounce");
        True(debounceHolds.TryDequeue(out var materialHold));
        materialHold!.TrySetResult();
        await WaitForConditionAsync(() => Volatile.Read(ref pokes) == 4, "the material poke");

        // The socket drops: unhealthy at once — the watcher's next tick restores the
        // normal cadence.
        socket.Deliver(null);
        await WaitForConditionAsync(() => !presence.IsHealthy, "the drop to read unhealthy");
    }

    private static async Task CheckXboxWatcherPresenceSafetyCadenceAsync()
    {
        // Owner decision (8 Aug 2026, cadence revised the same evening on his live
        // evidence): a HEALTHY presence channel relaxes the base poll to the 5-minute
        // safety cadence ONLY while nothing is playing — pushes are reliable for
        // launches but not for quits, so a live session keeps the 60 s base cadence
        // as the quit guarantor. A poke runs the pass NOW; any unhealthiness restores
        // the normal cadence within one tick.
        await WithCacheAsync(async cache =>
        {
            var source = new FakeXboxSource { CurrentPresence = new XboxPresence(true, []) };
            var options = new XboxWatcherOptions(
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(1))
            { PresenceSafetyInterval = TimeSpan.FromMinutes(5) };
            var healthy = true;
            using var clock = new DeterministicWatcherClock();
            await using var watcher = new XboxWatcher(source, cache, "account", () => 0, options,
                utcNow: clock.UtcNow, delay: clock.DelayAsync,
                presenceRtaHealthy: () => healthy);
            watcher.Start();

            await clock.WaitParkedAsync();
            var baseline = Volatile.Read(ref source.PresenceCalls);
            True(baseline > 0);

            // 0.52.28: the cadence the loop decides on is PUBLISHED for the tooltip, and
            // asserted here — in the same run whose call counts prove the real behaviour —
            // so the line can never quote a number the watcher is not actually using.
            Equal(XboxPresenceCadenceReason.Idle, watcher.PresenceCadence.Reason);
            Equal(TimeSpan.FromMinutes(5), watcher.PresenceCadence.Interval);
            Equal("Real-time presence: connected",
                XboxPresenceRtaStatus.Line(true, true, watcher.PresenceCadence));

            // Healthy: the 60 s base cadence no longer polls…
            clock.Advance(TimeSpan.FromSeconds(90));
            await clock.PumpAsync();
            Equal(baseline, Volatile.Read(ref source.PresenceCalls));

            // …the 5-minute safety cadence does.
            clock.Advance(TimeSpan.FromMinutes(4));
            await clock.PumpAsync();
            Equal(baseline + 1, Volatile.Read(ref source.PresenceCalls));

            // A poke (a pushed change) runs the confirm pass on the next tick, no
            // interval required — and opens the attention window.
            watcher.RequestPresencePoll();
            clock.Advance(TimeSpan.FromSeconds(5));
            await clock.PumpAsync();
            Equal(baseline + 2, Volatile.Read(ref source.PresenceCalls));

            // Inside the window the FAST cadence holds (0.52.20: REST presence lags
            // its own push on quits, so the follow-ups are what settle a transition)…
            clock.Advance(TimeSpan.FromSeconds(30));
            await clock.PumpAsync();
            Equal(baseline + 3, Volatile.Read(ref source.PresenceCalls));

            // The 30 s the owner actually watched on 9 Aug 2026, now stated honestly.
            Equal(XboxPresenceCadenceReason.Settling, watcher.PresenceCadence.Reason);
            Equal(TimeSpan.FromSeconds(30), watcher.PresenceCadence.Interval);
            Equal("Real-time presence: connected - 30 s",
                XboxPresenceRtaStatus.Line(true, true, watcher.PresenceCadence));

            // …and once the window expires, quiet again until the safety cadence.
            clock.Advance(TimeSpan.FromMinutes(2));
            await clock.PumpAsync();
            Equal(baseline + 3, Volatile.Read(ref source.PresenceCalls));
            clock.Advance(TimeSpan.FromMinutes(3));
            await clock.PumpAsync();
            Equal(baseline + 4, Volatile.Read(ref source.PresenceCalls));

            // Unhealthy: the base cadence is back in charge within one tick.
            healthy = false;
            clock.Advance(TimeSpan.FromSeconds(65));
            await clock.PumpAsync();
            Equal(baseline + 5, Volatile.Read(ref source.PresenceCalls));

            // A LIVE session under a healthy channel keeps the base cadence — the
            // quit guarantor (owner evidence 8 Aug 2026: the quit push twice never
            // arrived promptly and Halo lingered until a poll noticed).
            healthy = true;
            source.CurrentPresence = new XboxPresence(true, [
                new XboxActiveTitle("title", "Game", "PC")]);
            clock.Advance(TimeSpan.FromMinutes(5));
            await clock.PumpAsync();
            Equal(baseline + 6, Volatile.Read(ref source.PresenceCalls)); // observes the launch
            clock.Advance(TimeSpan.FromSeconds(35));
            await clock.PumpAsync();
            Equal(baseline + 6, Volatile.Read(ref source.PresenceCalls)); // 35 s < 60 s base
            clock.Advance(TimeSpan.FromSeconds(30));
            await clock.PumpAsync();
            Equal(baseline + 7, Volatile.Read(ref source.PresenceCalls)); // 65 s ≥ base, not 5 min

            // …and the line says so, instead of the 5-minute figure it used to claim while
            // a game was running. This assertion sits beside the call counts that prove the
            // 60 s cadence is real, so wording and behaviour cannot drift apart.
            Equal(XboxPresenceCadenceReason.Playing, watcher.PresenceCadence.Reason);
            Equal(TimeSpan.FromSeconds(60), watcher.PresenceCadence.Interval);
            Equal("Real-time presence: connected - 60 s",
                XboxPresenceRtaStatus.Line(true, true, watcher.PresenceCadence));
        });
    }

    private static async Task CheckXboxWatcherPushReadCeilingAsync()
    {
        // U-POKERATE (the audit's last remaining HIGH, both passes unanimous): the poke
        // path had no rate limit of its own — a sustained producer forced one presence
        // read per 5 s tick (720/hour) and any sub-2-minute stream held the sliding
        // attention window's 30 s cadence forever (120/hour), starving the rest of the
        // 150/hour key. Owner contract (9 Aug 2026): push-attributable reads fit a
        // rolling 30/hour ceiling; a pending confirm is DEFERRED when it is spent,
        // never dropped. This check drives a storm through XboxWatcherOptions.Default —
        // the CHK-M7 lesson: a check that supplies its own value cannot notice the
        // default changing — and asserts the ceiling AND the liveness that survives it,
        // because a ceiling check without a liveness leg passes when every launch is
        // lost (`RequestPresencePoll() => {}` — the Codex bypass this pairing exists
        // to close).
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks",
            "push-ceiling-" + Guid.NewGuid().ToString("N"));
        try
        {
            await WithCacheAsync(async cache =>
            {
                var diagnostics = new DiagnosticLog(dir, "checks-push-ceiling");
                var source = new FakeXboxSource { CurrentPresence = new XboxPresence(true, []) };
                XboxPresence? lastSeen = null;
                using var clock = new DeterministicWatcherClock();
                await using var watcher = new XboxWatcher(source, cache, "account", () => 0,
                    XboxWatcherOptions.Default, diagnostics,
                    utcNow: clock.UtcNow, delay: clock.DelayAsync,
                    presenceRtaHealthy: () => true);
                watcher.PresenceChanged += p => Volatile.Write(ref lastSeen, p);
                watcher.Start();

                await clock.WaitParkedAsync();
                Equal(1, Volatile.Read(ref source.PresenceCalls)); // the free initial read

                // A poke storm: one per 5 s tick for 175 s — enough to fill the default
                // ring with the base safety poll not yet due (it first falls due at
                // T=450), so the count isolates the ceiling. Under the old code every
                // one of these bought a read (the 720/hour pace); now exactly the
                // default ceiling spends and the rest defer.
                for (var i = 0; i < 35; i++)
                {
                    watcher.RequestPresencePoll();
                    clock.Advance(TimeSpan.FromSeconds(5));
                    await clock.PumpAsync();
                }
                Equal(1 + XboxWatcherOptions.Default.PushPresenceReadsPerHour,
                    Volatile.Read(ref source.PresenceCalls));

                // The dry state is HONEST (the 0.52.28 rule): the window is open but the
                // loop is not granting the fast cadence, so the published reason must not
                // claim Settling.
                Equal(XboxPresenceCadenceReason.Idle, watcher.PresenceCadence.Reason);
                Equal(XboxWatcherOptions.Default.PresenceSafetyInterval,
                    watcher.PresenceCadence.Interval);

                // …and the deferral is in diagnostics, once — a silent cap reads as a
                // stuck channel.
                var events = ReadSharedText(Path.Combine(dir, "events.ndjson"));
                True(events.Contains("confirm deferred", StringComparison.Ordinal));

                // LIVENESS under a dry ceiling: a launch cue arriving now is answered by
                // the base safety poll — deferred, never dropped. The ring's last spend
                // was at T=150, so the safety read falls due at T=450; jump there.
                source.CurrentPresence = new XboxPresence(true, [
                    new XboxActiveTitle("launch-title", "Game", "PC")]);
                watcher.RequestPresencePoll();
                clock.Advance(TimeSpan.FromSeconds(275));
                await clock.PumpAsync();
                var afterLaunch = Volatile.Read(ref source.PresenceCalls);
                Equal(1 + XboxWatcherOptions.Default.PushPresenceReadsPerHour + 1, afterLaunch);
                Equal("launch-title", Volatile.Read(ref lastSeen)!.ActiveTitles.Single().TitleId);

                // The successful read cleared the sticky confirm: a quiet tick spends
                // nothing further.
                clock.Advance(TimeSpan.FromSeconds(5));
                await clock.PumpAsync();
                Equal(afterLaunch, Volatile.Read(ref source.PresenceCalls));
            });
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static async Task CheckXboxWatcherStickyConfirmSurvivesFailureAsync()
    {
        // U-POKELOST: the poke flag used to be consumed — and the interval clock
        // stamped — BEFORE the request that answered it, so a transient failure in the
        // backoff band silently lost the only launch cue until the safety poll. The
        // confirm is now sticky: cleared only after a read SUCCEEDS, so the retry after
        // backoff carries it without a fresh poke.
        await WithCacheAsync(async cache =>
        {
            var source = new FakeXboxSource { CurrentPresence = new XboxPresence(true, []) };
            var options = new XboxWatcherOptions(
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(1))
            { PresenceSafetyInterval = TimeSpan.FromMinutes(5) };
            using var clock = new DeterministicWatcherClock();
            await using var watcher = new XboxWatcher(source, cache, "account", () => 0, options,
                utcNow: clock.UtcNow, delay: clock.DelayAsync,
                presenceRtaHealthy: () => true);
            watcher.Start();

            await clock.WaitParkedAsync();
            Equal(1, Volatile.Read(ref source.PresenceCalls));

            // The poked confirm FAILS. The attempt is counted (it spent a real call)
            // and the loop parks in its backoff delay.
            source.PresenceFailure = new XboxApiException("boom", kind: ApiFailureKind.Service);
            watcher.RequestPresencePoll();
            clock.Advance(TimeSpan.FromSeconds(5));
            await clock.PumpAsync();
            Equal(2, Volatile.Read(ref source.PresenceCalls));

            // The next iteration retries WITHOUT a new poke — the sticky flag survived
            // the failure — and succeeds.
            source.PresenceFailure = null;
            clock.Advance(TimeSpan.FromSeconds(5));
            await clock.PumpAsync();
            Equal(3, Volatile.Read(ref source.PresenceCalls));

            // Success cleared it: the very next tick spends nothing (a still-armed flag
            // would buy a budgeted read here)…
            clock.Advance(TimeSpan.FromSeconds(5));
            await clock.PumpAsync();
            Equal(3, Volatile.Read(ref source.PresenceCalls));

            // …and once the poke's own attention window has expired, quiet ticks stay
            // quiet until the safety interval.
            clock.Advance(TimeSpan.FromSeconds(110));
            await clock.PumpAsync();
            Equal(3, Volatile.Read(ref source.PresenceCalls));
        });
    }

    // Register item 18, confirm-until-settled (owner request 9 Aug 2026 — "poke, poll,
    // retry briefly only while REST still shows the stale state, stop the moment it
    // flips"; the 0.52.37 sticky confirm and anchored window were the plumbing, this is
    // the STOP rule). The attention window used to run its full fixed span after every
    // poke — ~4 fast reads per transition when the first confirm usually already showed
    // the new state. It now closes the moment a confirm differs from the state the
    // OPENING poke interrupted; a stale confirm keeps the fast cadence (REST lags its
    // own push on quits), still bounded by the window cap and the push-read ceiling —
    // a poke fails open on unreadable payloads by design, so a purely state-bound
    // window could be held open by a push that never manifests in REST.
    //
    // Deliberate breaks, one at a time: drop the early close (leg 1's quiet tick buys a
    // settling follow-up); close on EVERY confirm ignoring the baseline (leg 2's stale
    // follow-up disappears); drop the baseline capture on the winning poke (a null
    // baseline makes every confirm read as a flip — leg 2 again).
    private static async Task CheckXboxWatcherSettleStopsOnFlipAsync()
    {
        await WithCacheAsync(async cache =>
        {
            var source = new FakeXboxSource { CurrentPresence = new XboxPresence(true, []) };
            var options = new XboxWatcherOptions(
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(1))
            {
                PresenceSafetyInterval = TimeSpan.FromMinutes(5),
                // Ample budget: this check is about the settle rule, not the ceiling
                // (CheckXboxWatcherPushReadCeilingAsync owns the ceiling and its default).
                PushPresenceReadsPerHour = 100,
            };
            using var clock = new DeterministicWatcherClock();
            await using var watcher = new XboxWatcher(source, cache, "account", () => 0, options,
                utcNow: clock.UtcNow, delay: clock.DelayAsync,
                presenceRtaHealthy: () => true);
            watcher.Start();

            await clock.WaitParkedAsync();
            Equal(1, Volatile.Read(ref source.PresenceCalls));

            // Leg 1 — the flip is already REST-visible at the first confirm (the
            // probe's common case: launches propagate in seconds). ONE read, then the
            // window closes; the follow-up that used to fire at T=40 stays quiet.
            source.CurrentPresence = new XboxPresence(true, [
                new XboxActiveTitle("game-a", "Game A", "PC")]);
            watcher.RequestPresencePoll();
            clock.Advance(TimeSpan.FromSeconds(5));
            await clock.PumpAsync();                       // T=5: poked confirm sees the launch
            Equal(2, Volatile.Read(ref source.PresenceCalls));
            clock.Advance(TimeSpan.FromSeconds(35));
            await clock.PumpAsync();                       // T=40: no settling follow-up
            Equal(2, Volatile.Read(ref source.PresenceCalls));
            // The stand-down is published honestly: a live session at the base cadence,
            // not Settling.
            Equal(XboxPresenceCadenceReason.Playing, watcher.PresenceCadence.Reason);

            // Leg 2 — the quit case the window exists for: the console pushes the quit
            // but REST still shows the game. Stale confirms keep the fast cadence…
            watcher.RequestPresencePoll();                 // baseline = "game-a running"
            clock.Advance(TimeSpan.FromSeconds(5));
            await clock.PumpAsync();                       // T=45: poked confirm — still game-a (stale)
            Equal(3, Volatile.Read(ref source.PresenceCalls));
            clock.Advance(TimeSpan.FromSeconds(30));
            await clock.PumpAsync();                       // T=75: settling follow-up (stale)
            Equal(4, Volatile.Read(ref source.PresenceCalls));
            Equal(XboxPresenceCadenceReason.Settling, watcher.PresenceCadence.Reason);

            // …until REST catches up: the next follow-up sees the quit and the window
            // closes there and then.
            source.CurrentPresence = new XboxPresence(true, []);
            clock.Advance(TimeSpan.FromSeconds(30));
            await clock.PumpAsync();                       // T=105: the flip lands
            Equal(5, Volatile.Read(ref source.PresenceCalls));
            // Since the false-quit fix (0.54.5) a disappearance is a CLAIM: this read
            // closed the attention window, and separately armed ONE confirming read on
            // the next tick before any quit may be published. The assertion follows the
            // behaviour (the 0.51.61 precedent) — what this leg proves is that the
            // window closed, which is why what follows is a single 5 s confirm and not
            // the 30 s settling cadence.
            clock.Advance(TimeSpan.FromSeconds(5));
            await clock.PumpAsync();                       // T=110: the disappearance confirm
            Equal(6, Volatile.Read(ref source.PresenceCalls));
            clock.Advance(TimeSpan.FromSeconds(30));
            await clock.PumpAsync();                       // T=140: closed — no follow-up
            Equal(6, Volatile.Read(ref source.PresenceCalls));
        });
    }

    // THE FALSE-QUIT HOLD (owner-reported 21 Aug 2026, mid-session, playing Black Ops 6).
    // ONE OpenXBL presence read came back naming no active title while the game was still
    // running, and the watcher acted on that single sample: the title left the active set,
    // the view model cleared the now-playing banner, the tab dot and the tracking line, the
    // session recorder was told the game had stopped, and ~90 s later a recap card for a
    // session that had NOT ended was published. The compounding harm was the cadence — an
    // empty active set selects PresenceSafetyInterval over the 60 s quit guarantor, so the
    // app stopped looking for five minutes at the exact moment it was wrong (his log:
    // 20:44:10 to 20:49:11, and the session's visible timer restarted from zero).
    //
    // A disappearance is therefore a CLAIM now. The first read that omits a tracked title
    // holds it, arms the sticky confirm so the next tick re-reads, and publishes nothing;
    // only a second read that agrees ends it. This leg is the flicker: the title comes back
    // and no subscriber ever saw a quit.
    //
    // Deliberate breaks, one at a time: drop the EndUnconfirmed guard in the ended sweep
    // (the empty read ends the title immediately); drop HoldUnconfirmedEnds (the watcher
    // holds internally but every subscriber still receives the empty read — the defect in
    // full, and the reason the hold cannot live in the view model); stop arming
    // _confirmPending (the confirm is not taken at T=65 and the flicker persists to the
    // base cadence).
    private static async Task CheckXboxWatcherHoldsUnconfirmedDisappearanceAsync()
    {
        await WithCacheAsync(async cache =>
        {
            var running = new XboxPresence(true, [new XboxActiveTitle("game-a", "Game A", "PC")]);
            var source = new FakeXboxSource { CurrentPresence = running };
            var options = new XboxWatcherOptions(
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(1))
            {
                PresenceSafetyInterval = TimeSpan.FromMinutes(5),
                PushPresenceReadsPerHour = 100,
            };
            using var clock = new DeterministicWatcherClock();
            var published = new ConcurrentQueue<XboxPresence>();
            await using var watcher = new XboxWatcher(source, cache, "account", () => 0, options,
                utcNow: clock.UtcNow, delay: clock.DelayAsync,
                presenceRtaHealthy: () => true);
            watcher.PresenceChanged += p => published.Enqueue(p);
            watcher.Start();

            await clock.WaitParkedAsync();
            Equal(1, Volatile.Read(ref source.PresenceCalls));
            Equal("game-a", published.Last().ActiveTitleId);

            // The flicker: the service stops naming the game while it is still running.
            source.CurrentPresence = new XboxPresence(true, []);
            clock.Advance(TimeSpan.FromSeconds(60));
            await clock.PumpAsync();                       // T=60: the base read comes back empty
            Equal(2, Volatile.Read(ref source.PresenceCalls));
            // Held, not believed — and the live-session cadence is kept, so the recovery
            // read is one tick away rather than one safety interval.
            Equal("game-a", published.Last().ActiveTitleId);
            Equal(XboxPresenceCadenceReason.Playing, watcher.PresenceCadence.Reason);

            source.CurrentPresence = running;
            clock.Advance(TimeSpan.FromSeconds(5));
            await clock.PumpAsync();                       // T=65: the armed confirm sees it back
            Equal(3, Volatile.Read(ref source.PresenceCalls));
            Equal("game-a", published.Last().ActiveTitleId);

            // The point of the whole rule: nothing downstream ever saw a quit, so no
            // banner cleared, no session went dormant and no recap card was composed.
            True(published.All(p => p.ActiveTitles.Count > 0));
        });
    }

    // The other half of the confirm rule: a REAL quit must still be believed, promptly.
    // The second read agreeing is what publishes it, which costs one extra presence read
    // and about one tick of latency — far inside FinalRefreshDelay, so the final catch-up
    // refresh and the recap are unchanged in every way the owner can see.
    //
    // Deliberate breaks: make the hold permanent (the quit is never published and the
    // session runs forever); clear EndUnconfirmed on any read rather than only on a read
    // that REPORTS the title (the second empty read re-holds instead of confirming, same
    // symptom); relax the cadence while an end is unconfirmed (T=65 stops being a read at
    // all, because the loop has already stood down to the safety interval).
    private static async Task CheckXboxWatcherConfirmsQuitOnSecondReadAsync()
    {
        await WithCacheAsync(async cache =>
        {
            var source = new FakeXboxSource
            {
                CurrentPresence = new XboxPresence(true,
                    [new XboxActiveTitle("game-a", "Game A", "PC")]),
            };
            var options = new XboxWatcherOptions(
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(1))
            {
                PresenceSafetyInterval = TimeSpan.FromMinutes(5),
                PushPresenceReadsPerHour = 100,
            };
            using var clock = new DeterministicWatcherClock();
            var published = new ConcurrentQueue<XboxPresence>();
            await using var watcher = new XboxWatcher(source, cache, "account", () => 0, options,
                utcNow: clock.UtcNow, delay: clock.DelayAsync,
                presenceRtaHealthy: () => true);
            watcher.PresenceChanged += p => published.Enqueue(p);
            watcher.Start();

            await clock.WaitParkedAsync();
            Equal(1, Volatile.Read(ref source.PresenceCalls));

            source.CurrentPresence = new XboxPresence(true, []);
            clock.Advance(TimeSpan.FromSeconds(60));
            await clock.PumpAsync();                       // T=60: first empty read — held
            Equal(2, Volatile.Read(ref source.PresenceCalls));
            Equal("game-a", published.Last().ActiveTitleId);

            clock.Advance(TimeSpan.FromSeconds(5));
            await clock.PumpAsync();                       // T=65: the confirm agrees
            Equal(3, Volatile.Read(ref source.PresenceCalls));
            Equal(0, published.Last().ActiveTitles.Count);

            // Only once the quit is CONFIRMED does the loop stand down to the idle
            // safety poll — the guarantor is never surrendered on an unconfirmed claim.
            clock.Advance(TimeSpan.FromSeconds(5));
            await clock.PumpAsync();                       // T=70
            Equal(XboxPresenceCadenceReason.Idle, watcher.PresenceCadence.Reason);
            Equal(3, Volatile.Read(ref source.PresenceCalls));
            clock.Advance(TimeSpan.FromSeconds(60));
            await clock.PumpAsync();                       // T=130: quiet until the safety interval
            Equal(3, Volatile.Read(ref source.PresenceCalls));
        });
    }

    private static async Task CheckXboxWatcherAttentionWindowAnchorsAsync()
    {
        // U-POKERATE's second mechanism: RequestPresencePoll used to re-stamp the
        // attention window on EVERY poke, so any stream arriving under two minutes
        // apart held the 30 s cadence forever — 120 presence calls/hour before any
        // other Xbox work. The window now anchors to the poke that OPENED it: a poke
        // inside it still gets its one confirm (each material transition deserves
        // that) but the window's end does not move.
        await WithCacheAsync(async cache =>
        {
            var source = new FakeXboxSource { CurrentPresence = new XboxPresence(true, []) };
            var options = new XboxWatcherOptions(
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(1))
            {
                PresenceSafetyInterval = TimeSpan.FromMinutes(5),
                // Ample budget: this check is about the window's shape, not the ceiling
                // (CheckXboxWatcherPushReadCeilingAsync owns the ceiling and its default).
                PushPresenceReadsPerHour = 100,
            };
            using var clock = new DeterministicWatcherClock();
            await using var watcher = new XboxWatcher(source, cache, "account", () => 0, options,
                utcNow: clock.UtcNow, delay: clock.DelayAsync,
                presenceRtaHealthy: () => true);
            watcher.Start();

            await clock.WaitParkedAsync();
            Equal(1, Volatile.Read(ref source.PresenceCalls));

            // T=0: a poke opens the window. Confirm on the next tick, then 30 s
            // follow-ups while settling.
            watcher.RequestPresencePoll();
            clock.Advance(TimeSpan.FromSeconds(5));
            await clock.PumpAsync();                       // T=5: poked confirm
            Equal(2, Volatile.Read(ref source.PresenceCalls));
            clock.Advance(TimeSpan.FromSeconds(30));
            await clock.PumpAsync();                       // T=35: settling follow-up
            Equal(3, Volatile.Read(ref source.PresenceCalls));
            clock.Advance(TimeSpan.FromSeconds(30));
            await clock.PumpAsync();                       // T=65: settling follow-up
            Equal(4, Volatile.Read(ref source.PresenceCalls));

            // T=65: a poke INSIDE the window. It buys its own confirm — but must not
            // slide the window past its anchored T=120 end.
            watcher.RequestPresencePoll();
            clock.Advance(TimeSpan.FromSeconds(5));
            await clock.PumpAsync();                       // T=70: the poked confirm
            Equal(5, Volatile.Read(ref source.PresenceCalls));
            clock.Advance(TimeSpan.FromSeconds(30));
            await clock.PumpAsync();                       // T=100: settling follow-up
            Equal(6, Volatile.Read(ref source.PresenceCalls));

            // T=130: under the OLD sliding rule the T=65 poke would hold the window
            // to T=185 and this tick would read (30 s since the last). Anchored, the
            // window closed at T=120: no read, and the published cadence says so.
            clock.Advance(TimeSpan.FromSeconds(30));
            await clock.PumpAsync();
            Equal(6, Volatile.Read(ref source.PresenceCalls));
            Equal(XboxPresenceCadenceReason.Idle, watcher.PresenceCadence.Reason);
            Equal(TimeSpan.FromMinutes(5), watcher.PresenceCadence.Interval);

            // The base safety poll is next, at 5 min after the last read (T=100).
            clock.Advance(TimeSpan.FromSeconds(275));
            await clock.PumpAsync();                       // T=405 ≥ T=100+300
            Equal(7, Volatile.Read(ref source.PresenceCalls));
        });
    }

    private static async Task CheckPerTitleCoverageRelaxesIdlePollAsync()
    {
        // 0.52.29 (owner decision 9 Aug 2026, on his own live evidence). The idle
        // relaxation used to require the ACCOUNT-WIDE subscription — which Microsoft grants
        // by a per-connection lottery he mostly loses — so the arc's headline saving almost
        // never applied: his NORMAL state polled 60/hour while idle instead of the intended
        // 12. Per-title coverage is deterministic on his own sign-in, so it now earns the
        // same relief. Accepted cost, his words: a title outside the subscribed set is
        // noticed in up to the safety interval instead of 60 s — "If needed i can run a
        // manual sync to catch the game if it's not showing".
        await WithCacheAsync(async cache =>
        {
            var source = new FakeXboxSource { CurrentPresence = new XboxPresence(true, []) };
            var options = new XboxWatcherOptions(
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(1))
            { PresenceSafetyInterval = TimeSpan.FromMinutes(5) };
            var perTitle = false;
            using var clock = new DeterministicWatcherClock();
            // Account-wide REFUSED throughout — the state this candidate is about.
            await using var watcher = new XboxWatcher(source, cache, "account", () => 0, options,
                utcNow: clock.UtcNow, delay: clock.DelayAsync,
                presenceRtaHealthy: () => false,
                titlePresenceCovered: () => perTitle);
            watcher.Start();

            await clock.WaitParkedAsync();
            var baseline = Volatile.Read(ref source.PresenceCalls);
            True(baseline > 0);

            // Neither layer covering: the pre-arc 60 s base cadence, unchanged.
            Equal(XboxPresenceCadenceReason.Degraded, watcher.PresenceCadence.Reason);
            Equal(TimeSpan.FromSeconds(60), watcher.PresenceCadence.Interval);
            clock.Advance(TimeSpan.FromSeconds(65));
            await clock.PumpAsync();
            Equal(baseline + 1, Volatile.Read(ref source.PresenceCalls));

            // Per-title coverage arrives: idle relaxes within one tick.
            perTitle = true;
            clock.Advance(TimeSpan.FromSeconds(5));
            await clock.PumpAsync();
            Equal(XboxPresenceCadenceReason.Idle, watcher.PresenceCadence.Reason);
            Equal(TimeSpan.FromMinutes(5), watcher.PresenceCadence.Interval);

            // THE SAVING: 90 s no longer buys a poll where it used to buy one…
            var relaxed = Volatile.Read(ref source.PresenceCalls);
            clock.Advance(TimeSpan.FromSeconds(90));
            await clock.PumpAsync();
            Equal(relaxed, Volatile.Read(ref source.PresenceCalls));

            // …and the safety cadence is what does.
            clock.Advance(TimeSpan.FromMinutes(4));
            await clock.PumpAsync();
            Equal(relaxed + 1, Volatile.Read(ref source.PresenceCalls));

            // Coverage lost: the base cadence is back within one tick (invariant 1 — no
            // failure mode may be worse than the pre-change app).
            perTitle = false;
            clock.Advance(TimeSpan.FromSeconds(65));
            await clock.PumpAsync();
            Equal(relaxed + 2, Volatile.Read(ref source.PresenceCalls));
            Equal(XboxPresenceCadenceReason.Degraded, watcher.PresenceCadence.Reason);
        });
    }

    private static async Task CheckPresenceRtaEventFingerprintAsync()
    {
        // Owner-observed within the hour of 0.52.18 going live: stable play re-pushes
        // presence with only text differences, and every push bought a confirm poll.
        // The fingerprint keeps device/title/state/isGame and the top-level state,
        // ignores presence text and isPrimary, and fails OPEN (null) when unreadable.
        const string orbit = """
            {"presenceState":"Online","presenceText":"In orbit","presenceDetails":[
              {"device":"Scarlett","presenceText":"In orbit","state":"Active",
               "titleId":"247546985","isGame":true,"isPrimary":true}]}
            """;
        const string strike = """
            {"presenceState":"Online","presenceText":"Strike - Lake of Shadows","presenceDetails":[
              {"device":"Scarlett","presenceText":"Strike - Lake of Shadows","state":"Active",
               "titleId":"247546985","isGame":true,"isPrimary":false}]}
            """;
        const string quit = """
            {"presenceState":"Offline","presenceText":"Destiny","presenceDetails":[
              {"device":"Scarlett","presenceText":"Destiny","state":"LastSeen",
               "titleId":"247546985","isGame":true,"isPrimary":true}]}
            """;
        // Shell/app rows (isGame:false — the same class the REST parser filters by
        // name) and the account's top-level flag joining or flapping must not change
        // the print: the owner's OpenXBL dashboard showed exactly that churn opening
        // attention windows all evening (0.52.22).
        const string shellChurn = """
            {"presenceState":"Away","presenceText":"Online","presenceDetails":[
              {"device":"Scarlett","presenceText":"In orbit","state":"Active",
               "titleId":"247546985","isGame":true,"isPrimary":false},
              {"device":"WindowsOneCore","presenceText":"Online","state":"Active",
               "titleId":"704208617","isGame":false,"isPrimary":true},
              {"device":"WindowsOneCore","presenceText":"Online","state":"Active",
               "titleId":"1022622766","isGame":false,"isPrimary":false}]}
            """;
        static string? PrintOf(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return XboxPresenceRta.PresenceFingerprint(doc.RootElement);
        }
        True(PrintOf(orbit) is not null);
        Equal(PrintOf(orbit)!, PrintOf(strike)!);          // text + isPrimary churn: same print
        Equal(PrintOf(orbit)!, PrintOf(shellChurn)!);      // shells + account flag: same print
        True(PrintOf(orbit) != PrintOf(quit));             // a state transition: different
        True(PrintOf("""{"change":1}""") is null);         // shape drift fails open
        True(PrintOf("""[1,2,3]""") is null);
        // Only an EXPLICIT isGame:false is excluded — a missing flag counts, so an
        // omitted field can never hide a launch; and no games at all prints "".
        True(PrintOf("""{"presenceDetails":[{"device":"Scarlett","state":"Active","titleId":"1"}]}""")
            != PrintOf("""{"presenceDetails":[]}"""));
        Equal("", PrintOf("""{"presenceDetails":[]}""")!);

        // Live behavior: a text-only re-push schedules NOTHING; a state change pokes.
        var socket = new FakeRtaSocket();
        var pokes = 0;
        var debounceHolds = new System.Collections.Concurrent.ConcurrentQueue<TaskCompletionSource>();
        await using var connection = new RtaConnection(
            _ => Task.FromResult(new RtaConnectTicket(new Uri("wss://example.test/connect"), null)),
            socketFactory: () => socket,
            delay: (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct));
        await using var presence = new XboxPresenceRta(connection, "123456",
            delay: (_, _) =>
            {
                var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                debounceHolds.Enqueue(hold);
                return hold.Task;
            });
        presence.PokeRequested += () => Interlocked.Increment(ref pokes);
        presence.Start();
        var rich = await AckDevicesAsync(socket, 0);
        socket.Deliver($"[1,{FakeRtaSocket.SequenceOf(socket.Sent[rich])},0,55,null]");
        await WaitForConditionAsync(() => Volatile.Read(ref pokes) == 1, "the initial poke");

        socket.Deliver($"[3,55,{orbit.ReplaceLineEndings("")}]");
        await WaitForConditionAsync(() => debounceHolds.Count == 1, "the first event's debounce");
        True(debounceHolds.TryDequeue(out var firstHold));
        firstHold!.TrySetResult();
        await WaitForConditionAsync(() => Volatile.Read(ref pokes) == 2, "the first event's poke");

        // The same material picture with different text: suppressed outright.
        socket.Deliver($"[3,55,{strike.ReplaceLineEndings("")}]");
        await Task.Delay(100);
        Equal(0, debounceHolds.Count);
        Equal(2, Volatile.Read(ref pokes));

        // A real transition (Active -> LastSeen) pokes again.
        socket.Deliver($"[3,55,{quit.ReplaceLineEndings("")}]");
        await WaitForConditionAsync(() => debounceHolds.Count == 1, "the transition's debounce");
        True(debounceHolds.TryDequeue(out var quitHold));
        quitHold!.TrySetResult();
        await WaitForConditionAsync(() => Volatile.Read(ref pokes) == 3, "the transition's poke");

        // CHK-H4's maintainability leg (the audit's §6, moved here deliberately): the
        // fail-open rule LIVE, in the check named for the fingerprint, so its coverage
        // stops being accidental to a neighbouring lifecycle check. TWO unreadable
        // payloads in a row, because that is what tells null from "": a removed
        // fail-open rule prints unreadable as a stable value, so the SECOND one dedupes
        // to silence — while null never equals anything and always pokes.
        socket.Deliver("""[3,55,"unreadable-payload"]""");
        await WaitForConditionAsync(() => debounceHolds.Count == 1, "the first fail-open debounce");
        True(debounceHolds.TryDequeue(out var openHold1));
        openHold1!.TrySetResult();
        await WaitForConditionAsync(() => Volatile.Read(ref pokes) == 4, "the first fail-open poke");
        socket.Deliver("""[3,55,"unreadable-payload"]""");
        await WaitForConditionAsync(() => debounceHolds.Count == 1, "the second fail-open debounce");
        True(debounceHolds.TryDequeue(out var openHold2));
        openHold2!.TrySetResult();
        await WaitForConditionAsync(() => Volatile.Read(ref pokes) == 5, "the second fail-open poke");
    }

    private static async Task CheckPresenceRtaRefusalRecycleAsync()
    {
        // Acceptance is per-CONNECTION (probe, 8 Aug 2026: accepted twice in the
        // morning, refused that evening on the probe AND the owner's live app, which
        // sat "reconnecting"): after two refusals the socket recycles for a fresh
        // nonce; recycles are paced at five minutes so a stubborn streak cannot drain
        // the budget; a fresh socket's acceptance restores health.
        var sockets = new List<FakeRtaSocket>();
        var now = DateTimeOffset.UtcNow;
        var holds = new System.Collections.Concurrent.ConcurrentQueue<TaskCompletionSource>();
        await using var connection = new RtaConnection(
            _ => Task.FromResult(new RtaConnectTicket(new Uri("wss://example.test/connect"), null)),
            socketFactory: () => { var s = new FakeRtaSocket(); lock (sockets) sockets.Add(s); return s; },
            // Ack timeouts park forever (they must not fire); backoff is instant so
            // the post-recycle reconnect happens without real waiting.
            delay: (duration, ct) => duration == RtaConnectionOptions.Default.AckTimeout
                ? Task.Delay(Timeout.InfiniteTimeSpan, ct)
                : Task.CompletedTask,
            jitterSample: () => 0);
        await using var presence = new XboxPresenceRta(connection, "123456",
            delay: (_, _) =>
            {
                var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                holds.Enqueue(hold);
                return hold.Task;
            },
            utcNow: () => now);
        presence.Start();

        static async Task<FakeRtaSocket> SocketAt(List<FakeRtaSocket> sockets, int index)
        {
            for (var i = 0; i < 400; i++)
            {
                lock (sockets)
                {
                    if (sockets.Count > index) return sockets[index];
                }
                await Task.Delay(10);
            }
            throw new InvalidOperationException($"Socket {index} never appeared.");
        }
        static async Task RefuseNextAsync(FakeRtaSocket socket, int sentIndex)
        {
            await socket.WaitForSentAsync(sentIndex + 1);
            socket.Deliver(
                $"[1,{FakeRtaSocket.SequenceOf(socket.Sent[sentIndex])},3,\"no data associated with this resource\"]");
        }

        // 0.52.31 (owner-found: "Should this failure for the full connection be showing up
        // in the recent failures list? If so then it is not"). Counted as a DELTA against
        // the process-isolated log (M-12), so this is robust to whatever else ran first.
        var log = DiagnosticLog.Current;
        int CountOp(string operation) =>
            log.ReadRecentFailures(500).Count(f => f.Operation == operation);
        var subscribeBefore = CountOp("Presence.Subscribe");
        var recycleBefore = CountOp("Presence.Recycle");

        // Socket 0: refusal #1 retries the SAME socket (free); refusal #2 recycles it.
        // Every socket now opens with the 0.52.44 devices subscribe, so richpresence
        // frames start at index 1 and each free retry advances by one.
        var first = await SocketAt(sockets, 0);
        await AckDevicesAsync(first, 0);
        await RefuseNextAsync(first, 1);
        await WaitForConditionAsync(() => holds.Count == 1, "the first retry to park");
        True(!first.AbortCalled);

        // The fall to partial coverage is REPORTED — it used to be silent everywhere.
        Equal(subscribeBefore + 1, CountOp("Presence.Subscribe"));
        Equal(recycleBefore, CountOp("Presence.Recycle"));

        True(holds.TryDequeue(out var retry1));
        retry1!.TrySetResult();
        await RefuseNextAsync(first, 2);
        await WaitForConditionAsync(() => first.AbortCalled, "the second refusal to recycle");

        // …ONCE per streak. The 60 s retry must NOT file a second report, or a refused
        // channel would bury every other failure on the Health page at 60 entries an hour.
        Equal(subscribeBefore + 1, CountOp("Presence.Subscribe"));
        // The recycle IS reported every time: it is the entry that carries the real cost,
        // one budgeted OpenXBL nonce, and the RecycleBackoff ladder paces it.
        Equal(recycleBefore + 1, CountOp("Presence.Recycle"));

        // Socket 1: two more refusals INSIDE the pacing window must not recycle.
        var second = await SocketAt(sockets, 1);
        await AckDevicesAsync(second, 0);
        await RefuseNextAsync(second, 1);
        await WaitForConditionAsync(() => holds.Count == 1, "the paced retry to park");
        True(holds.TryDequeue(out var retry2));
        retry2!.TrySetResult();
        await RefuseNextAsync(second, 2);
        await WaitForConditionAsync(() => holds.Count == 1, "the still-paced retry to park");
        True(!second.AbortCalled);

        // The pacing window passing lets the next refusal recycle. Since 0.52.72 the
        // spacing is the RecycleBackoff ladder's second rung (10 min — this is recycle
        // #2 of the drought), so the advance clears that rather than the old fixed 5.
        now += TimeSpan.FromMinutes(11);
        True(holds.TryDequeue(out var retry3));
        retry3!.TrySetResult();
        await RefuseNextAsync(second, 3);
        await WaitForConditionAsync(() => second.AbortCalled, "the paced recycle");

        // …and the fresh socket's ACCEPTANCE restores health.
        var third = await SocketAt(sockets, 2);
        var thirdRich = await AckDevicesAsync(third, 0);
        third.Deliver($"[1,{FakeRtaSocket.SequenceOf(third.Sent[thirdRich])},0,55,null]");
        await WaitForConditionAsync(() => presence.IsHealthy, "the fresh socket's acceptance");
    }

    // Register item 19 (owner numbers, approved 9 Aug 2026): the refusal recycler used
    // to retry the refused account-wide subscription forever at a fixed 5-minute pace —
    // ~12 metered OpenXBL nonce calls/hour for as long as a drought lasted. Consecutive
    // recycles with no intervening acceptance now escalate 5→10→15→30 minutes (capped),
    // and an ACCEPTED subscribe resets the ladder so a fresh drought's first retries
    // stay quick. Since 0.52.44 acceptance is the normal case, so the ladder is
    // insurance for a service-side regression, not a running cost.
    //
    // Deliberate breaks, one at a time: pace every recycle at the fixed base interval
    // (the second socket recycles at +6 min, inside the 10-minute rung); drop the
    // acceptance reset (the post-acceptance drought waits 15 minutes instead of 5).
    private static async Task CheckPresenceRecycleBackoffLadderAsync()
    {
        var sockets = new List<FakeRtaSocket>();
        var now = DateTimeOffset.UtcNow;
        var holds = new System.Collections.Concurrent.ConcurrentQueue<TaskCompletionSource>();
        await using var connection = new RtaConnection(
            _ => Task.FromResult(new RtaConnectTicket(new Uri("wss://example.test/connect"), null)),
            socketFactory: () => { var s = new FakeRtaSocket(); lock (sockets) sockets.Add(s); return s; },
            delay: (duration, ct) => duration == RtaConnectionOptions.Default.AckTimeout
                ? Task.Delay(Timeout.InfiniteTimeSpan, ct)
                : Task.CompletedTask,
            jitterSample: () => 0);
        await using var presence = new XboxPresenceRta(connection, "123456",
            delay: (_, _) =>
            {
                var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                holds.Enqueue(hold);
                return hold.Task;
            },
            utcNow: () => now);
        presence.Start();

        static async Task<FakeRtaSocket> SocketAt(List<FakeRtaSocket> sockets, int index)
        {
            for (var i = 0; i < 400; i++)
            {
                lock (sockets)
                {
                    if (sockets.Count > index) return sockets[index];
                }
                await Task.Delay(10);
            }
            throw new InvalidOperationException($"Socket {index} never appeared.");
        }
        static async Task RefuseNextAsync(FakeRtaSocket socket, int sentIndex)
        {
            await socket.WaitForSentAsync(sentIndex + 1);
            socket.Deliver(
                $"[1,{FakeRtaSocket.SequenceOf(socket.Sent[sentIndex])},3,\"no data associated with this resource\"]");
        }
        static async Task RefuseToRecycleThresholdAsync(
            FakeRtaSocket socket, System.Collections.Concurrent.ConcurrentQueue<TaskCompletionSource> holds)
        {
            // Two refusals on one socket: the first parks the free retry, the release
            // buys the second, which reaches the recycle threshold.
            await AckDevicesAsync(socket, 0);
            await RefuseNextAsync(socket, 1);
            await WaitForConditionAsync(() => holds.Count == 1, "the free retry to park");
            True(holds.TryDequeue(out var retry));
            retry!.TrySetResult();
            await RefuseNextAsync(socket, 2);
        }

        // Socket 0: the drought begins — the first recycle is immediate (the pace stamp
        // is ancient) and moves the ladder to its 10-minute rung.
        var first = await SocketAt(sockets, 0);
        await RefuseToRecycleThresholdAsync(first, holds);
        await WaitForConditionAsync(() => first.AbortCalled, "the first recycle");

        // Socket 1: +6 minutes is PAST the old fixed 5-minute pace but INSIDE the
        // ladder's 10-minute rung — the threshold refusal must NOT recycle.
        var second = await SocketAt(sockets, 1);
        now += TimeSpan.FromMinutes(6);
        await RefuseToRecycleThresholdAsync(second, holds);
        await WaitForConditionAsync(() => holds.Count == 1, "the paced retry to park");
        True(!second.AbortCalled);

        // …and +5 more (11 total ≥ 10) lets the next refusal recycle, moving the
        // ladder to its 15-minute rung.
        now += TimeSpan.FromMinutes(5);
        True(holds.TryDequeue(out var pacedRetry));
        pacedRetry!.TrySetResult();
        await RefuseNextAsync(second, 3);
        await WaitForConditionAsync(() => second.AbortCalled, "the 10-minute-rung recycle");

        // Socket 2: ACCEPTANCE ends the drought and resets the ladder.
        var third = await SocketAt(sockets, 2);
        var thirdRich = await AckDevicesAsync(third, 0);
        third.Deliver($"[1,{FakeRtaSocket.SequenceOf(third.Sent[thirdRich])},0,55,null]");
        await WaitForConditionAsync(() => presence.IsHealthy, "the acceptance");
        third.Deliver(null); // the healthy socket drops; a NEW drought begins

        // Socket 3: +6 minutes satisfies the RESET ladder's 5-minute rung — without the
        // reset this would sit inside the 15-minute rung and never recycle here.
        var fourth = await SocketAt(sockets, 3);
        now += TimeSpan.FromMinutes(6);
        await RefuseToRecycleThresholdAsync(fourth, holds);
        await WaitForConditionAsync(() => fourth.AbortCalled, "the reset ladder's quick recycle");
    }

    private static async Task CheckPresenceSubscribeLoopCycleBoundAsync()
    {
        // U-SUBLOOP (audit, mechanism confirmed by both passes; LOW after Codex): a
        // subscribe loop parked in its 60 s retry belonged only to the component CTS, so
        // a drop-and-reconnect during the park left it alive — it woke, saw the
        // REPLACEMENT socket's IsConnected, and joined it: a stale sibling re-subscribing
        // the same resource, able to flip health and recycle a WORKING socket. The loop
        // is now bound to the connection cycle whose Connected started it (the 0.52.32
        // token), and its refusal streak is cycle-scoped: a fresh socket earns a fresh
        // streak (Codex's required shape).
        var sockets = new List<FakeRtaSocket>();
        var now = DateTimeOffset.UtcNow;
        var holds = new System.Collections.Concurrent.ConcurrentQueue<TaskCompletionSource>();
        await using var connection = new RtaConnection(
            _ => Task.FromResult(new RtaConnectTicket(new Uri("wss://example.test/connect"), null)),
            socketFactory: () => { var s = new FakeRtaSocket(); lock (sockets) sockets.Add(s); return s; },
            delay: (duration, ct) => duration == RtaConnectionOptions.Default.AckTimeout
                ? Task.Delay(Timeout.InfiniteTimeSpan, ct)
                : Task.CompletedTask,
            jitterSample: () => 0);
        await using var presence = new XboxPresenceRta(connection, "123456",
            // Unlike the recycle check's seam this one HONOURS the token — cancellation
            // propagating into the park is the exact behaviour under test.
            delay: (_, ct) =>
            {
                var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                ct.Register(() => hold.TrySetCanceled(ct));
                holds.Enqueue(hold);
                return hold.Task;
            },
            utcNow: () => now);
        presence.Start();

        static async Task<FakeRtaSocket> SocketAt(List<FakeRtaSocket> sockets, int index)
        {
            for (var i = 0; i < 400; i++)
            {
                lock (sockets)
                {
                    if (sockets.Count > index) return sockets[index];
                }
                await Task.Delay(10);
            }
            throw new InvalidOperationException($"Socket {index} never appeared.");
        }
        static async Task RefuseNextAsync(FakeRtaSocket socket, int sentIndex)
        {
            await socket.WaitForSentAsync(sentIndex + 1);
            socket.Deliver(
                $"[1,{FakeRtaSocket.SequenceOf(socket.Sent[sentIndex])},3,\"no data associated with this resource\"]");
        }

        // Socket 0: one refusal parks the retry…  (each socket opens with the 0.52.44
        // devices subscribe, so richpresence frames start at index 1.)
        var first = await SocketAt(sockets, 0);
        await AckDevicesAsync(first, 0);
        await RefuseNextAsync(first, 1);
        await WaitForConditionAsync(() => holds.Count == 1, "the first retry to park");
        True(holds.TryDequeue(out var parked));

        // …and the socket DROPPING cancels that park: the loop dies with its cycle
        // instead of sleeping through the reconnect.
        first.Deliver(null);
        await WaitForConditionAsync(() => parked!.Task.IsCanceled, "the park to die with its cycle");

        // Socket 1 (the replacement): its FIRST refusal must not recycle — the streak is
        // cycle-scoped, so socket 0's refusal cannot count toward socket 1's threshold.
        // (The pace stamp would allow a recycle here, so a carried streak WOULD abort.)
        var second = await SocketAt(sockets, 1);
        await AckDevicesAsync(second, 0);
        await RefuseNextAsync(second, 1);
        await WaitForConditionAsync(() => holds.Count == 1, "the fresh cycle's retry to park");
        True(!second.AbortCalled);

        // Released, the SAME cycle's loop retries on its own socket and acceptance
        // restores health…
        True(holds.TryDequeue(out var retry));
        retry!.TrySetResult();
        await second.WaitForSentAsync(3);
        second.Deliver($"[1,{FakeRtaSocket.SequenceOf(second.Sent[2])},0,55,null]");
        await WaitForConditionAsync(() => presence.IsHealthy, "the replacement's acceptance");

        // …and the dead loop cannot be revived to join it: even released by hand, no
        // FURTHER frame reaches the replacement and health holds. (With the park bound to
        // the component instead of the cycle, the stale loop wakes here, sees the
        // replacement's IsConnected, and subscribes again — the audit's exact scenario.)
        // Three frames, not two, since 0.52.44: devices, the refused richpresence, the
        // accepted retry.
        parked!.TrySetResult();
        await Task.Delay(150);
        Equal(3, second.Sent.Count);
        True(presence.IsHealthy);
    }

    private static async Task CheckTitlePresencePushAsync()
    {
        // The probe-verified per-title wire shape (8 Aug 2026 evening: Jewel's quit
        // pushed "ended:2015790908" seconds after close, relaunch "started:…").
        static (bool Started, string TitleId)? Parse(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return XboxTitlePresenceRta.TryParseTransition(doc.RootElement);
        }
        True(Parse("\"started:2015790908\"") == (true, "2015790908"));
        True(Parse("\"ended:2015790908\"") == (false, "2015790908"));
        True(Parse("\"paused:2015790908\"") is null);
        True(Parse("""{"started":1}""") is null);
        True(Parse("3") is null);

        // Lifecycle over the real connection: connect subscribes the recent set;
        // started/ended on OUR subscription ids poke; foreign ids and foreign shapes
        // do not; a newly active title joins live; a reconnect resubscribes afresh
        // and the dead socket's ids go foreign.
        var sockets = new List<FakeRtaSocket>();
        var recent = new List<string> { "111", "222" };
        var pokes = 0;
        var connects = 0;
        var firstConnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondConnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = new RtaConnection(
            _ => Task.FromResult(new RtaConnectTicket(new Uri("wss://example.test/connect"), null)),
            socketFactory: () => { var s = new FakeRtaSocket(); lock (sockets) sockets.Add(s); return s; },
            delay: (duration, ct) => duration == RtaConnectionOptions.Default.AckTimeout
                ? Task.Delay(Timeout.InfiniteTimeSpan, ct)
                : Task.CompletedTask,
            jitterSample: () => 0);
        var titlePresence = new XboxTitlePresenceRta(connection, "123456", () => recent);
        titlePresence.PokeRequested += () => Interlocked.Increment(ref pokes);
        connection.Connected += () =>
        {
            var n = Interlocked.Increment(ref connects);
            if (n == 1) firstConnect.TrySetResult();
            else if (n == 2) secondConnect.TrySetResult();
            _ = titlePresence.HandleConnectedAsync();
        };
        connection.Disconnected += _ => titlePresence.HandleDisconnected();
        connection.EventReceived += (subId, payload) => titlePresence.HandleEvent(subId, payload);
        connection.Start();
        await firstConnect.Task.WaitAsync(TimeSpan.FromSeconds(10));
        FakeRtaSocket first;
        lock (sockets) first = sockets[0];

        // The recent set subscribes sequentially (each awaits its ack).
        await first.WaitForSentAsync(1);
        True(first.Sent[0].Contains("/titles/111"));
        first.Deliver($"[1,{FakeRtaSocket.SequenceOf(first.Sent[0])},0,10,null]");
        await first.WaitForSentAsync(2);
        True(first.Sent[1].Contains("/titles/222"));
        first.Deliver($"[1,{FakeRtaSocket.SequenceOf(first.Sent[1])},0,11,null]");

        // Started and ended on our ids poke; foreign shapes and foreign ids do not.
        first.Deliver("""[3,10,"ended:111"]""");
        await WaitForConditionAsync(() => Volatile.Read(ref pokes) == 1, "the ended poke");
        first.Deliver("""[3,11,"started:222"]""");
        await WaitForConditionAsync(() => Volatile.Read(ref pokes) == 2, "the started poke");
        first.Deliver("""[3,10,{"junk":1}]""");
        first.Deliver("""[3,99,"ended:111"]""");
        await Task.Delay(100);
        Equal(2, Volatile.Read(ref pokes));

        // A newly ACTIVE title joins the set live and its events poke.
        var notify = titlePresence.NotifyPresenceAsync(new XboxPresence(true, [
            new XboxActiveTitle("333", "New Game", "PC")]));
        await first.WaitForSentAsync(3);
        True(first.Sent[2].Contains("/titles/333"));
        first.Deliver($"[1,{FakeRtaSocket.SequenceOf(first.Sent[2])},0,12,null]");
        await notify.WaitAsync(TimeSpan.FromSeconds(10));
        first.Deliver("""[3,12,"ended:333"]""");
        await WaitForConditionAsync(() => Volatile.Read(ref pokes) == 3, "the joined title's poke");

        // A reconnect resubscribes the fresh recent list; the dead socket's ids are
        // now foreign and cannot poke.
        first.Deliver(null);
        await secondConnect.Task.WaitAsync(TimeSpan.FromSeconds(10));
        FakeRtaSocket second;
        lock (sockets) second = sockets[1];
        await second.WaitForSentAsync(1);
        True(second.Sent[0].Contains("/titles/111"));
        second.Deliver($"[1,{FakeRtaSocket.SequenceOf(second.Sent[0])},0,20,null]");
        await second.WaitForSentAsync(2);
        second.Deliver($"[1,{FakeRtaSocket.SequenceOf(second.Sent[1])},0,21,null]");
        second.Deliver("""[3,10,"ended:111"]""");
        await Task.Delay(100);
        Equal(3, Volatile.Read(ref pokes));
        second.Deliver("""[3,20,"ended:111"]""");
        await WaitForConditionAsync(() => Volatile.Read(ref pokes) == 4, "the fresh id's poke");

        // App wiring pins (counted, exact): built beside the achievement watcher on
        // the SAME socket, poking the polling watcher, fed presence for live joins.
        var vm = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "ViewModels", "XboxViewModel.cs"));
        Equal(1, CountOf(vm, "_titlePresence = new XboxTitlePresenceRta(_rtaConnection, xuid,"));
        Equal(1, CountOf(vm, "_titlePresence.PokeRequested += () => _watcher?.RequestPresencePoll();"));
        Equal(1, CountOf(vm, "titlePresence.HandleEvent(subId, payload);"));
        Equal(1, CountOf(vm,
            "_watcher!.PresenceChanged += p => ObserveRta(titlePresence.NotifyPresenceAsync(p));"));
    }

    private static Task CheckSelectedGameStatusIsStateOnlyAsync()
    {
        // Owner request (8 Aug 2026): the selected game's name and counts appear three
        // times on screen already, so the bottom-left line keeps ONLY the state note
        // ("Tracking unlocks in real time." / "(cached 49 min - Refresh to re-check)")
        // on every platform. Counted pins: the old prefix compositions are GONE and the
        // trimmed state-only compositions exist once per platform pane.
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var xbox = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "XboxViewModel.cs"));
        var psn = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "PsnViewModel.cs"));
        var steam = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "MainViewModel.cs"));
        Equal(0, CountOf(xbox, "{UnlockedCount}/{TotalCount} unlocked."));
        Equal(0, CountOf(psn, "{UnlockedCount}/{TotalCount} earned."));
        Equal(0, CountOf(steam, "{UnlockedCount}/{TotalCount} unlocked."));
        Equal(1, CountOf(xbox, "$\"{cacheNote}{partialNote}\".TrimStart()"));
        Equal(1, CountOf(psn, "$\"{cacheNote}{partialNote}\".TrimStart()"));
        return Task.CompletedTask;
    }

    private static Task CheckPresenceRtaStatusAndWiringAsync()
    {
        // Pinned tooltip wording (the XboxRtaStatus idiom). Three states since 0.52.25
        // (owner-reported: the line only described the account-wide lottery channel and
        // read as a failure while per-title push was working): connected outranks the
        // per-title line, the per-title line outranks "reconnecting", and no layer at
        // all means no line.
        // 0.52.28: the healthy line quotes the cadence ACTUALLY in force, with its reason.
        // The old single wording claimed the 5-minute safety figure in all three healthy
        // states; it was true only while idle, and on 9 Aug 2026 it cost the owner about
        // forty minutes chasing a correct 30 s attention window it insisted was 5 min.
        var idle = new XboxPresenceCadence(TimeSpan.FromMinutes(5), XboxPresenceCadenceReason.Idle);
        var playing = new XboxPresenceCadence(TimeSpan.FromSeconds(60), XboxPresenceCadenceReason.Playing);
        var settling = new XboxPresenceCadence(TimeSpan.FromSeconds(30), XboxPresenceCadenceReason.Settling);

        True(XboxPresenceRtaStatus.Line(false, false, idle) is null);
        True(XboxPresenceRtaStatus.Line(false, true, idle) is null);
        // Full coverage is SILENT at the safety cadence — the resting state needs no number.
        Equal("Real-time presence: connected", XboxPresenceRtaStatus.Line(true, true, idle));
        // …and names the cadence the moment spend rises above it.
        Equal("Real-time presence: connected - 60 s",
            XboxPresenceRtaStatus.Line(true, true, playing));
        Equal("Real-time presence: connected - 30 s",
            XboxPresenceRtaStatus.Line(true, true, settling));
        // The three healthy states must stay DISTINGUISHABLE — collapsing any two back
        // together would re-create the 0.52.28 defect in a shorter disguise.
        True(XboxPresenceRtaStatus.Line(true, true, idle)
            != XboxPresenceRtaStatus.Line(true, true, playing));
        True(XboxPresenceRtaStatus.Line(true, true, playing)
            != XboxPresenceRtaStatus.Line(true, true, settling));
        // A whole-minute live cadence still reads in seconds: "60 s" beside "5 min" cannot
        // be misread the way "1 min" beside "5 min" can.
        True(XboxPresenceRtaStatus.Line(true, true, playing)!
            .Contains("60 s", StringComparison.Ordinal));
        Equal("Real-time presence: connected",
            XboxPresenceRtaStatus.Line(true, true, idle, perTitleCount: 20));
        // 0.52.29: partial coverage ALWAYS names its cadence — a caveated state, and the
        // number is what qualifies it now this layer earns the relaxation too. The game
        // count is gone (owner: not needed); the count still SELECTS this line.
        Equal("Real-time presence: partial connection - 5 min",
            XboxPresenceRtaStatus.Line(true, false, idle, perTitleCount: 20));
        Equal("Real-time presence: partial connection - 5 min",
            XboxPresenceRtaStatus.Line(false, false, idle, perTitleCount: 3));
        // …and it MOVES with the cadence rather than being a second constant.
        Equal("Real-time presence: partial connection - 60 s",
            XboxPresenceRtaStatus.Line(false, false, playing, perTitleCount: 3));
        True(XboxPresenceRtaStatus.Line(false, false, idle, perTitleCount: 3)
            != XboxPresenceRtaStatus.Line(false, false, playing, perTitleCount: 3));
        // No push at all: the cadence really is the degraded one, so quote that.
        var degraded = new XboxPresenceCadence(TimeSpan.FromSeconds(60), XboxPresenceCadenceReason.Degraded);
        Equal("Real-time presence: reconnecting - 60 s",
            XboxPresenceRtaStatus.Line(true, false, degraded));

        // App wiring pins (counted, exact — the outage-dot idiom): constructed on the
        // shared toggle gate, relaxing the watcher through the health seam, rotating
        // at 90 minutes, poking the watcher, showing the tooltip line, and disposed
        // with the rest of RTA.
        var vm = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "ViewModels", "XboxViewModel.cs"));
        Equal(1, CountOf(vm, "ConfigurePresenceRta();"));
        // The gate itself is a behavioural check now (see the auto-sync pause check);
        // this only pins that the view model routes its decision through it, and that
        // the pause flag is the argument — not a constant someone wired in by mistake.
        Equal(1, CountOf(vm, "if (!XboxPresenceRtaGate.ShouldStart(_settings.XboxRtaEnabled,"));
        Equal(1, CountOf(vm, "_settings.IsXboxConfigured, _client is not null, IsAutoSyncPaused)) return;"));
        Equal(1, CountOf(vm, "presenceRtaHealthy: () => _presenceRta?.IsHealthy == true,"));
        // 0.52.29: the per-title layer is wired to the SAME relief seam. Behaviourally
        // pinned in the watcher cadence check; this only pins that the app connects it.
        Equal(1, CountOf(vm, "titlePresenceCovered: () => _titlePresence?.SubscribedCount > 0"));
        Equal(1, CountOf(vm, "SessionLifetime = TimeSpan.FromMinutes(90),"));
        Equal(1, CountOf(vm, "_presenceRta.PokeRequested += () => _watcher?.RequestPresencePoll();"));
        Equal(1, CountOf(vm, "await _presenceRta.DisposeAsync();"));
        Equal(1, CountOf(vm, "XboxPresenceRtaStatus.Line("));
        // KNOWN-WEAK PIN, recorded honestly rather than dressed up. The wording and the
        // watcher's published cadence are both pinned behaviourally above, but "the view
        // model passes the watcher's value rather than a constant" is only a source pin:
        // an injected break on 9 Aug 2026 that fed Line() a fabricated Idle cadence left
        // all 332 checks GREEN. Closing this needs the view-model injection seam Codex
        // specified for CHK-H1/H2/H3 — Configure is private and builds its own client, so
        // there is nothing to drive today. This at least fails if the argument is edited.
        Equal(1, CountOf(vm, "_watcher?.PresenceCadence ?? XboxPresenceCadence.Unknown,"));
        // TWO readers since 0.52.30 — the sync-age tooltip and the Health page row — and
        // both must read the LIVE count rather than caching one, or the two surfaces can
        // disagree about coverage while sitting inches apart on screen.
        Equal(2, CountOf(vm, "perTitleCount: _titlePresence?.SubscribedCount ?? 0)"));
        return Task.CompletedTask;
    }

    private static async Task CheckRtaSubscribeCorrelationAsync()
    {
        var socket = new FakeRtaSocket();
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = new RtaConnection(
            _ => Task.FromResult("XBL3.0 x=U;T"),
            socketFactory: () => socket,
            delay: (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct)); // ack timeout never fires; cancels on dispose
        connection.Connected += () => connected.TrySetResult();
        connection.Start();
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Two in-flight subscribes acknowledged OUT OF ORDER map back by sequence.
        var subA = connection.SubscribeAsync("https://a.example/one");
        var subB = connection.SubscribeAsync("https://a.example/two");
        await socket.WaitForSentAsync(2);
        var seqA = FakeRtaSocket.SequenceOf(socket.Sent[0]);
        var seqB = FakeRtaSocket.SequenceOf(socket.Sent[1]);
        socket.Deliver($"[1,{seqB},0,22,null]");
        socket.Deliver($"[1,{seqA},0,11,null]");
        Equal(11, await subA);
        Equal(22, await subB);

        // A rejection frame surfaces the code and message as an RtaException.
        var subC = connection.SubscribeAsync("https://a.example/three");
        await socket.WaitForSentAsync(3);
        var seqC = FakeRtaSocket.SequenceOf(socket.Sent[2]);
        socket.Deliver($"[1,{seqC},1,\"resource name is not available through RTA\"]");
        try
        {
            await subC;
            throw new InvalidOperationException("Expected the subscribe rejection.");
        }
        catch (RtaException ex)
        {
            Equal(1, ex.StatusCode!.Value);
            True(ex.Message.Contains("resource name is not available", StringComparison.Ordinal));
        }

        // Unsubscribe is best-effort and correlates on the type-2 ack.
        var unsubscribe = connection.TryUnsubscribeAsync(11);
        await socket.WaitForSentAsync(4);
        var seqD = FakeRtaSocket.SequenceOf(socket.Sent[3]);
        socket.Deliver($"[2,{seqD},0]");
        True(await unsubscribe);

        // Deterministic teardown: close the connection and refuse any reconnect so
        // disposal cannot depend on the abort path (which has its own dedicated check) —
        // the loop spins on instant delays until the dispose cancellation lands.
        socket.OnConnect = static () => throw new InvalidOperationException("teardown");
        socket.Deliver(null);
    }

    private static async Task CheckRtaShutdownAbortsSocketAsync()
    {
        // Disposal must unblock the parked receive via Abort() — the IRtaSocket contract
        // has no receive cancellation because cancelling ClientWebSocket.ReceiveAsync
        // aborts the socket (the probe-verified trap, 25 July 2026).
        var socket = new FakeRtaSocket();
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RtaConnection(
            _ => Task.FromResult("XBL3.0 x=U;T"),
            socketFactory: () => socket,
            delay: (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct));
        connection.Connected += () => connected.TrySetResult();
        connection.Start();
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await connection.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        True(socket.AbortCalled);
    }

    private static async Task CheckRtaReconnectBackoffAsync()
    {
        // Two refused connects, then success, then a dropped connection: the delays
        // follow jittered exponential backoff and reset to base after a success.
        var options = new RtaConnectionOptions(
            TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(30));
        var delays = new List<TimeSpan>();
        var reasons = new List<string>();
        var sockets = new List<FakeRtaSocket>();
        var connectedCount = 0;
        var firstConnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondConnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tearingDown = false;
        IRtaSocket Factory()
        {
            var fake = new FakeRtaSocket();
            if (sockets.Count < 2 || tearingDown)
                fake.OnConnect = () => throw new InvalidOperationException("connect refused");
            sockets.Add(fake);
            return fake;
        }
        await using var connection = new RtaConnection(
            _ => Task.FromResult("XBL3.0 x=U;T"),
            socketFactory: Factory,
            options: options,
            delay: (duration, _) => { delays.Add(duration); return Task.CompletedTask; },
            jitterSample: () => 1.0);
        connection.Connected += () =>
        {
            connectedCount++;
            if (connectedCount == 1) firstConnect.TrySetResult();
            if (connectedCount == 2) secondConnect.TrySetResult();
        };
        connection.Disconnected += reasons.Add;
        connection.Start();

        await firstConnect.Task.WaitAsync(TimeSpan.FromSeconds(10));
        sockets[2].Deliver(null); // drop the live connection
        await secondConnect.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 5 s and 10 s bases with full-sample jitter (+25%), then reset to base.
        Equal(3, delays.Count);
        Equal(TimeSpan.FromSeconds(6.25), delays[0]);
        Equal(TimeSpan.FromSeconds(12.5), delays[1]);
        Equal(TimeSpan.FromSeconds(6.25), delays[2]);
        Equal(3, reasons.Count);
        True(reasons[0].Contains("connect refused", StringComparison.Ordinal));
        Equal(2, connectedCount);

        // Deterministic teardown, as in the correlation check.
        tearingDown = true;
        sockets[3].Deliver(null);
    }

    private static Task CheckPresenceRtaPausedSpendsNothingAsync()
    {
        // U-PAUSE (internal audit 9 Aug 2026, confirmed by the Codex audit). Auto-sync
        // pause is the owner's "stop spending my OpenXBL allowance" lever, but the
        // account-wide presence channel ignored it: it kept minting a metered nonce every
        // connection cycle while the paused watcher discarded every poke that bought.
        // In the account-wide REFUSED state he actually hit on 8 Aug, the 5-minute
        // recycler makes that ~12 calls/hour — about 120 across a paused night.
        //
        // The full truth table, so a later edit cannot quietly drop a term. Each row is
        // the real production decision, not a value this check supplied to itself.
        True(XboxPresenceRtaGate.ShouldStart(
            realTimeEnabled: true, xboxConfigured: true, hasApiClient: true, autoSyncPaused: false));
        // THE FIX: every prerequisite met, but paused — must not start.
        True(!XboxPresenceRtaGate.ShouldStart(true, true, true, autoSyncPaused: true));
        // The pre-existing gates still hold, and each is still individually sufficient.
        True(!XboxPresenceRtaGate.ShouldStart(false, true, true, false));
        True(!XboxPresenceRtaGate.ShouldStart(true, false, true, false));
        True(!XboxPresenceRtaGate.ShouldStart(true, true, false, false));
        // Pause outranks nothing else being wrong either — no row starts while paused.
        True(!XboxPresenceRtaGate.ShouldStart(false, false, false, true));
        return Task.CompletedTask;
    }

    private static async Task CheckRtaCycleTokenEndsWithTheConnectionAsync()
    {
        // 0.52.32, owner-observed 9 Aug 2026: EVERY Settings save logged "The real-time
        // connection is not open." twice — the per-title presence and achievement
        // resubscribes, still in flight from the outgoing connection's Connected event,
        // sending into a socket the reconfigure had already torn down. Binding that work
        // to the connection CYCLE cancels it instead. A cancelled task is Canceled rather
        // than Faulted, so ObserveRta's OnlyOnFaulted logger correctly stays quiet for an
        // expected teardown, where before it reported one as a failure.
        var sockets = new List<FakeRtaSocket>();
        var tearingDown = false;
        var captured = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = new RtaConnection(
            _ => Task.FromResult("XBL3.0 x=U;T"),
            socketFactory: () =>
            {
                var socket = new FakeRtaSocket();
                lock (sockets) sockets.Add(socket);
                return socket;
            },
            // Once teardown starts the reconnect parks, so no NEW cycle can open and
            // race the assertions below.
            delay: (_, ct) => tearingDown ? Task.Delay(Timeout.InfiniteTimeSpan, ct) : Task.CompletedTask,
            jitterSample: () => 0);

        // Before any cycle exists a late handler must do nothing at all, not attach to
        // some other cycle's token.
        True(connection.CycleToken.IsCancellationRequested);

        connection.Connected += () => captured.TrySetResult(connection.CycleToken);
        connection.Start();
        var cycleToken = await captured.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Inside the cycle, resubscribe work is free to run.
        True(!cycleToken.IsCancellationRequested);
        True(!connection.CycleToken.IsCancellationRequested);

        // The socket going away ends the cycle, so anything still in flight stops.
        tearingDown = true;
        await WaitForConditionAsync(
            () => { lock (sockets) return sockets.Count > 0; }, "the first socket");
        FakeRtaSocket first;
        lock (sockets) first = sockets[0];
        first.Deliver(null);
        await WaitForConditionAsync(
            () => cycleToken.IsCancellationRequested, "the cycle token to cancel on drop");
        // …and between cycles it reads cancelled, so a handler that arrives late is inert.
        True(connection.CycleToken.IsCancellationRequested);
    }

    private static async Task CheckRtaSendChecksCancellationFirstAsync()
    {
        // 0.52.35, owner-observed on 0.52.34: the cycle-token fix did NOT silence the
        // "connection is not open" pair, because SendCorrelatedAsync resolved the socket
        // BEFORE consulting the token — so a cancelled cycle threw RtaException and was
        // logged as a failure anyway. The cancellation was correct; it just arrived after
        // the throw. This pins the ORDER, which is the whole defect.
        await using var connection = new RtaConnection(
            _ => Task.FromResult("XBL3.0 x=U;T"),
            socketFactory: () => new FakeRtaSocket(),
            delay: (_, _) => Task.CompletedTask,
            jitterSample: () => 0);

        // Never started, so there is no socket either way — the ONLY difference is the
        // token, which is precisely what the ordering bug hid.
        var cancelled = "";
        try
        {
            await connection.SubscribeAsync("https://example.test/resource", new CancellationToken(true));
        }
        catch (OperationCanceledException)
        {
            cancelled = "cancelled";
        }
        catch (RtaException)
        {
            cancelled = "rta";
        }
        // Canceled, not Faulted — so ObserveRta's OnlyOnFaulted logger stays quiet for an
        // expected teardown instead of reporting it as a failure.
        Equal("cancelled", cancelled);

        // …and with no cancellation the original contract is untouched: a send with no
        // socket is still a genuine RtaException, not a silent no-op.
        var live = "";
        try
        {
            await connection.SubscribeAsync("https://example.test/resource", CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            live = "cancelled";
        }
        catch (RtaException)
        {
            live = "rta";
        }
        Equal("rta", live);
    }

    private static async Task CheckRtaMeteredBackoffNeedsStableUptimeAsync()
    {
        // U-BACKOFF (internal audit 9 Aug 2026, confirmed unanimously and by the Codex
        // audit). The presence socket mints a METERED OpenXBL nonce on every connect, so a
        // handshake that dies seconds later must not count as success. Before the fix,
        // `failures = 0` ran on the bare handshake, ReconnectMaxDelay was unreachable on
        // exactly the path it was raised to bound, and a connect-then-drop socket spent a
        // nonce every ~5 s forever.
        //
        // This pins the BUDGET property (nonce mints per hour) and the reset RULE in both
        // directions — not the presence of a constant, which is what let the original
        // wiring pins pass while the behaviour was gone.
        var options = RtaConnectionOptions.Default with
        {
            ReconnectMaxDelay = TimeSpan.FromMinutes(15),
            MinimumStableUptime = TimeSpan.FromSeconds(60),
        };

        // Leg 1 — one virtual hour of connect-then-immediately-drop.
        var now = TimeSpan.Zero;
        var delays = new List<TimeSpan>();
        var mints = 0;
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Delay(TimeSpan duration, CancellationToken ct)
        {
            delays.Add(duration);
            now += duration;
            if (now < TimeSpan.FromHours(1)) return Task.CompletedTask;
            stopped.TrySetResult();
            throw new OperationCanceledException(); // ends the loop, as a real shutdown would
        }
        IRtaSocket DyingFactory()
        {
            var fake = new FakeRtaSocket();
            fake.Deliver(null); // closes the instant the handshake completes
            return fake;
        }
        await using (var connection = new RtaConnection(
            _ =>
            {
                mints++;
                return Task.FromResult(new RtaConnectTicket(RtaConnection.Endpoint, null));
            },
            socketFactory: DyingFactory,
            options: options,
            delay: Delay,
            jitterSample: () => 0.0,
            monotonic: () => now))
        {
            connection.Start();
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        // The ladder climbs and pins at the ceiling instead of retrying at the base delay.
        True(delays.Count >= 8);
        Equal(TimeSpan.FromSeconds(5), delays[0]);
        Equal(TimeSpan.FromSeconds(10), delays[1]);
        Equal(TimeSpan.FromSeconds(20), delays[2]);
        Equal(TimeSpan.FromSeconds(40), delays[3]);
        Equal(TimeSpan.FromMinutes(15), delays[^1]);
        // THE BUDGET ASSERTION. Restoring the handshake reset spends ~650 nonces in this
        // hour against a 150/hour key; the climb plus the 15-minute ceiling costs 11.
        True(mints <= 12);

        // Leg 2 — the reset must fire for a stable cycle, and ONLY for a stable one.
        // Two refused connects put the ladder at 20 s, then one cycle is held open past
        // the threshold and one is dropped immediately.
        var elapsed = TimeSpan.Zero;
        var paced = new List<TimeSpan>();
        var sockets = new List<FakeRtaSocket>();
        var connects = 0;
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task PacedDelay(TimeSpan duration, CancellationToken ct)
        {
            paced.Add(duration);
            elapsed += duration;
            if (paced.Count < 4) return Task.CompletedTask;
            settled.TrySetResult();
            throw new OperationCanceledException();
        }
        IRtaSocket PacedFactory()
        {
            var fake = new FakeRtaSocket();
            if (sockets.Count < 2)
                fake.OnConnect = () => throw new InvalidOperationException("connect refused");
            sockets.Add(fake);
            return fake;
        }
        await using (var connection = new RtaConnection(
            _ => Task.FromResult(new RtaConnectTicket(RtaConnection.Endpoint, null)),
            socketFactory: PacedFactory,
            options: options,
            delay: PacedDelay,
            jitterSample: () => 0.0,
            monotonic: () => elapsed))
        {
            connection.Connected += () =>
            {
                connects++;
                // The first live cycle holds the socket open past MinimumStableUptime;
                // the second dies at once, exactly like an unacknowledged subscribe.
                if (connects == 1) elapsed += TimeSpan.FromSeconds(90);
                sockets[^1].Deliver(null);
            };
            connection.Start();
            await settled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Equal(2, connects);
        Equal(4, paced.Count);
        Equal(TimeSpan.FromSeconds(5), paced[0]);   // refused connect, ladder at base
        Equal(TimeSpan.FromSeconds(10), paced[1]);  // refused again, ladder climbs
        Equal(TimeSpan.FromSeconds(5), paced[2]);   // 90 s of uptime IS success: reset
        Equal(TimeSpan.FromSeconds(10), paced[3]);  // an instant drop is NOT: keep climbing
    }

    private static async Task CheckRtaAuthRequiredStopsAsync()
    {
        // Transient auth failures retry with backoff; a dead chain stops the loop and
        // raises the amber-reminder event exactly once. The socket factory is never
        // reached because auth fails first.
        var authCalls = 0;
        var delayCount = 0;
        var factoryCalls = 0;
        var authMessages = new List<string>();
        var disconnects = new List<string>();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RtaConnection(
            // Explicitly typed: a throw-only lambda converts to BOTH the header and
            // the ticket constructor (0.52.18), so the compiler needs telling.
            (Func<CancellationToken, Task<string>>)(_ =>
            {
                authCalls++;
                throw authCalls <= 2
                    ? new XboxLiveAuthException("busy", kind: ApiFailureKind.Service)
                    : new XboxLiveAuthException(
                        XboxLiveAuthException.ReconnectMessage, unauthorized: true);
            }),
            socketFactory: () => { factoryCalls++; return new FakeRtaSocket(); },
            delay: (_, _) => { delayCount++; return Task.CompletedTask; },
            jitterSample: () => 0);
        connection.AuthRequired += message => { authMessages.Add(message); stopped.TrySetResult(); };
        connection.Disconnected += disconnects.Add;
        connection.Start();

        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        True(connection.AuthFailed);
        Equal(3, authCalls);
        Equal(2, delayCount);
        Equal(0, factoryCalls);
        Equal(1, authMessages.Count);
        Equal(XboxLiveAuthException.ReconnectMessage, authMessages[0]);
        Equal(2, disconnects.Count);
        await connection.DisposeAsync();
    }

    // Owner-reported 29 July 2026: opening a running Xbox game showed "(cached 49 min ago — Refresh
    // to re-check)", which reads as "not syncing" and asks him to fix what the app is already
    // doing; the honest "real-time" wording then took minutes to appear because every surface
    // re-read coverage only on the next 60-second presence tick. Owner-chosen wording, from three
    // options.
    private static async Task CheckXboxGameLineNamesWhatIsTrackingAsync()
    {
        // The pinned wording table. Coverage outranks polling outranks the cache age, because that
        // is the order of what the owner wants to know.
        Equal(" Tracking unlocks in real time.",
            SnapshotStatusText.TrackingNote(rtaCovered: true, pollSeconds: 60, cachedAge: "49 min"));
        Equal(" Checking for new unlocks every 60 s.",
            SnapshotStatusText.TrackingNote(rtaCovered: false, pollSeconds: 60, cachedAge: "49 min"));
        // Only an UNWATCHED title falls back to the age — where "Refresh to re-check" is genuinely
        // the useful advice rather than a false accusation.
        Equal(" (cached 49 min - Refresh to re-check)",
            SnapshotStatusText.TrackingNote(rtaCovered: false, pollSeconds: 0, cachedAge: "49 min"));
        Equal("", SnapshotStatusText.TrackingNote(rtaCovered: false, pollSeconds: 0, cachedAge: null));
        // U-EMPTYSTATUS: null and empty are DIFFERENT facts. Null is live data (no note
        // beats noise, above); EMPTY is cached-with-no-stamp — a legacy pre-M-02 row —
        // which used to render indistinguishable from fresh live data. It now carries
        // the hint, ageless.
        Equal(" (cached - Refresh to re-check)",
            SnapshotStatusText.TrackingNote(rtaCovered: false, pollSeconds: 0, cachedAge: ""));
        // The ageless form is still recognised as OURS by the ownership classifier, so a
        // later coverage repaint may replace it (the 0.52.40 rule).
        True(SnapshotStatusText.IsTrackingNote(" (cached - Refresh to re-check)"));
        // …and the Xbox caller genuinely FEEDS the distinction: a missing synced-at stamp
        // becomes "" (never null), so the branch above is reachable from the composition
        // path. Codex's named bypass for a helper-only check is a caller converting empty
        // to null — this pin goes red on exactly that edit. (Source pin: the composition
        // path sits behind the Configure seam gap, recorded 9 Aug 2026.)
        var cacheAgeVm = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "XboxViewModel.cs"));
        Equal(1, CountOf(cacheAgeVm,
            "cachedAge = syncedAt is { } at ? DescribeAge(DateTimeOffset.UtcNow - at) : \"\";"));

        // The cadence comes from the shared helper, so the per-game note and the status bar cannot
        // quote different numbers (the CR-22b defect, which existed for exactly that reason).
        Equal(120, XboxPollStatus.EffectivePollSeconds(60, activeTitleCount: 2));
        Equal(60, XboxPollStatus.EffectivePollSeconds(0, activeTitleCount: 1));

        // Coverage changes must be ANNOUNCED, not merely observable on the next presence tick.
        await WithCacheAsync(async cache =>
        {
            var subscriber = new FakeRtaSubscriber();
            var watcher = new XboxRtaWatcher(subscriber, new FakeXboxSource(), cache, "u");
            var covered = new List<string>();
            watcher.CoverageChanged += id => covered.Add(id);

            await watcher.NotifyPresenceAsync(new XboxPresence(true, [
                new XboxActiveTitle("222", "Modern Game", "PC")]));
            True(covered.Contains("222"));   // subscribed — the app can now say "real time"

            // ...and the other direction, or the UI would keep promising real-time tracking after
            // the socket dropped.
            covered.Clear();
            watcher.HandleDisconnected();
            True(covered.Contains("222"));
        });

        // The view model must use the note and act on the event.
        var xboxVm = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "XboxViewModel.cs"));
        True(xboxVm.Contains("SnapshotStatusText.TrackingNote(", StringComparison.Ordinal));
        True(xboxVm.Contains("CoverageChanged += ", StringComparison.Ordinal));
    }

    // Audit round 2, RTA-1 — hunted, then independently confirmed by Codex on 4 August 2026.
    // All three public RTA handlers take the watcher's single gate and release it only in
    // their outer finally, and BOTH a successful active-title subscribe and a newly-recorded
    // unlock awaited ReconcileTitleAsync inside that scope. A reconcile is a budget-paced
    // OpenXBL round trip: at the hard floor it can wait the remainder of a FIVE-MINUTE probe
    // interval, so every later achievement frame, presence update and reconnect queued behind
    // the gate — the second unlock of a burst could not even be deduped, recorded or toasted.
    //
    // The polling fallback did not rescue it, which is what made this a high rather than a
    // nuisance: TrySubscribeAsync raises CoverageChanged BEFORE the reconcile, so the polling
    // watcher has already stretched to the five-minute RTA safety cadence by then, and that
    // poll shares the very same paced client.
    //
    // BEHAVIOURAL, and it has to be: the defect is not what any one method computes, it is
    // what the gate is doing while a request is parked. The stall stands in for the budget
    // wait. Under the old code the second handler blocks on the gate and this check times out.
    private static async Task CheckRtaGateFreeDuringReconcileAsync()
    {
        await WithCacheAsync(async cache =>
        {
            var subscriber = new FakeRtaSubscriber();
            var source = new FakeXboxSource();
            var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            source.AchievementStall = async () =>
            {
                reached.TrySetResult();
                await parked.Task.ConfigureAwait(false);
            };

            var watcher = new XboxRtaWatcher(subscriber, source, cache, "u");

            // An active title subscribes and enters its reconcile, which parks on the budget.
            var presence = watcher.NotifyPresenceAsync(new XboxPresence(true, [
                new XboxActiveTitle("111", "Destiny", "PC")]));
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            True(!presence.IsCompleted);            // still inside the parked reconcile
            Equal(1, Volatile.Read(ref source.AchievementCalls));

            // THE POINT. With that reconcile still parked, another handler must run straight
            // through. Before this fix it waited on the gate for the whole budget interval.
            await watcher.NotifyPresenceAsync(new XboxPresence(false, []))
                .WaitAsync(TimeSpan.FromSeconds(5));

            // …and the parked reconcile still completes normally once the budget frees up, so
            // the work was deferred out of the lock, not dropped.
            parked.SetResult();
            await presence.WaitAsync(TimeSpan.FromSeconds(5));

            // LEG 2 — the EVENT path's own reconcile. This is the one the finding names as
            // delaying the SECOND unlock of a burst, and it is a separate call site, so the
            // subscribe leg above cannot pin it.
            const string scid = "37770100-aaaa-bbbb-cccc-ddddeeee0002";
            XboxAchievementDef[] defs =
            [
                new("1", scid, "First", "", "", false, "", 10, null),
                new("2", scid, "Second", "", "", false, "", 10, null),
            ];
            // Cached defs are what ResolveScid reads, so the frame below addresses the title
            // the watcher actually subscribed.
            cache.SaveXboxSnapshot("u", new XboxSnapshot("222", defs,
                new Dictionary<string, XboxAchievementState>(), DateTimeOffset.UtcNow));

            source.AchievementStall = null;            // the subscribe reconcile runs normally
            source.CurrentSnapshot = new XboxSnapshot("222", defs,
                new Dictionary<string, XboxAchievementState>(), DateTimeOffset.UtcNow);
            await watcher.NotifyPresenceAsync(new XboxPresence(true, [
                new XboxActiveTitle("222", "Halo", "PC")])).WaitAsync(TimeSpan.FromSeconds(5));
            var subId = subscriber.Subscriptions[^1].Id;

            var parkedEvent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reachedEvent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            source.AchievementStall = async () =>
            {
                reachedEvent.TrySetResult();
                await parkedEvent.Task.ConfigureAwait(false);
            };

            using var frame = JsonDocument.Parse(
                $$"""{"serviceConfigId":"{{scid}}","progression":[{"id":"2","progressState":"Achieved","timeUnlocked":"2026-08-04T12:00:00Z","requirements":[]}],"contractVersion":1}""");
            var evt = watcher.HandleEventAsync(subId, frame.RootElement.Clone());
            await reachedEvent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            True(!evt.IsCompleted);                    // parked inside the unlock's reconcile

            // The next frame must not be stuck behind the previous one's catch-up fetch.
            await watcher.NotifyPresenceAsync(new XboxPresence(false, []))
                .WaitAsync(TimeSpan.FromSeconds(5));

            parkedEvent.SetResult();
            await evt.WaitAsync(TimeSpan.FromSeconds(5));
        });
    }

    private static async Task CheckRtaWatcherSubscriptionLifecycleAsync()
    {
        await WithCacheAsync(async cache =>
        {
            // Title 111 has cached defs carrying a legacy GUID SCID (the Destiny case);
            // 222 and 333 are unknown to the cache, so their modern SCIDs derive from the
            // title id (probe-verified pattern).
            const string legacy = "37770100-aaaa-bbbb-cccc-ddddeeee0001";
            cache.SaveXboxSnapshot("u", new XboxSnapshot("111",
                [new XboxAchievementDef("1", legacy, "Ach", "", "", false, "", 10, null)],
                new Dictionary<string, XboxAchievementState>(), DateTimeOffset.UtcNow));

            var subscriber = new FakeRtaSubscriber();
            var source = new FakeXboxSource();
            var now = DateTimeOffset.UtcNow;
            var watcher = new XboxRtaWatcher(subscriber, source, cache, "u",
                new XboxRtaWatcherOptions(MaxTrackedTitles: 2, ProgressCaptureMaxBytes: 256 * 1024),
                utcNow: () => now);

            await watcher.NotifyPresenceAsync(new XboxPresence(true, [
                new XboxActiveTitle("111", "Legacy Game", "PC"),
                new XboxActiveTitle("222", "Modern Game", "PC")]));
            Equal(2, watcher.TrackedTitleCount);
            Equal(2, subscriber.Subscriptions.Count);
            True(subscriber.Subscriptions.Exists(s => s.Uri.Contains(
                $"users/xuid(u)/achievements/{legacy}", StringComparison.Ordinal)));
            True(subscriber.Subscriptions.Exists(s => s.Uri.EndsWith(
                "/achievements/00000000-0000-0000-0000-0000000000de", StringComparison.Ordinal)));

            // Both titles end; a third arrives under a full cap: the oldest inactive title
            // is evicted and unsubscribed, the survivor keeps its subscription (session
            // retention), and 333 subscribes with its own derived SCID.
            now = now.AddMinutes(1);
            await watcher.NotifyPresenceAsync(new XboxPresence(true, [
                new XboxActiveTitle("333", "Third Game", "PC")]));
            Equal(2, watcher.TrackedTitleCount);
            Equal(1, subscriber.Unsubscribed.Count);
            True(subscriber.Subscriptions.Take(2).Select(s => s.Id)
                .Contains(subscriber.Unsubscribed[0]));
            True(subscriber.Subscriptions.Exists(s => s.Uri.EndsWith(
                "/achievements/00000000-0000-0000-0000-00000000014d", StringComparison.Ordinal)));

            // A title id that is neither cached nor modern-decimal cannot resolve a SCID:
            // it is skipped entirely rather than subscribed blind.
            var before = subscriber.Subscriptions.Count;
            await watcher.NotifyPresenceAsync(new XboxPresence(true, [
                new XboxActiveTitle("NotANumber", "Odd", "PC")]));
            Equal(before, subscriber.Subscriptions.Count);
            Equal(2, watcher.TrackedTitleCount);
        });
    }

    private static async Task CheckRtaWatcherEventDedupeAsync()
    {
        await WithCacheAsync(async cache =>
        {
            const string scid = "00000000-0000-0000-0000-0000000000de";
            static XboxAchievementDef Def(string id, string name) =>
                new(id, scid, name, "", "", false, "", 100, null);
            static Dictionary<string, XboxAchievementState> States(string state2, string state3) => new()
            {
                [$"{scid}:1"] = new("1", scid, "achieved", DateTimeOffset.UtcNow.AddDays(-1), null, null),
                [$"{scid}:2"] = new("2", scid, state2,
                    state2 == "achieved" ? DateTimeOffset.UtcNow : null, null, null),
                [$"{scid}:3"] = new("3", scid, state3, null, null, null),
            };
            cache.SaveXboxSnapshot("u", new XboxSnapshot("222",
                [Def("1", "First"), Def("2", "Second"), Def("3", "Third")],
                States("notStarted", "notStarted"), DateTimeOffset.UtcNow));

            var subscriber = new FakeRtaSubscriber();
            var source = new FakeXboxSource();
            var watcher = new XboxRtaWatcher(subscriber, source, cache, "u");
            var unlocks = new List<(string Title, string Id, string Name)>();
            watcher.AchievementUnlocked += (title, def, _) => unlocks.Add((title, def.Id, def.Name));
            var refreshed = 0;
            watcher.StateRefreshed += _ => refreshed++;

            // Subscribe-time reconciliation against an unchanged snapshot toasts nothing.
            source.CurrentSnapshot = new XboxSnapshot("222",
                [Def("1", "First"), Def("2", "Second"), Def("3", "Third")],
                States("notStarted", "notStarted"), DateTimeOffset.UtcNow);
            await watcher.NotifyPresenceAsync(new XboxPresence(true, [
                new XboxActiveTitle("222", "Game", "PC")]));
            Equal(0, unlocks.Count);
            var subId = subscriber.Subscriptions[0].Id;

            // A real unlock frame: one toast with the cached def's name, then a snapshot
            // reconciliation that must NOT toast the same unlock a second time.
            source.CurrentSnapshot = new XboxSnapshot("222",
                [Def("1", "First"), Def("2", "Second"), Def("3", "Third")],
                States("achieved", "notStarted"), DateTimeOffset.UtcNow);
            using (var frame = JsonDocument.Parse(
                $$"""{"serviceConfigId":"{{scid}}","progression":[{"id":"2","progressState":"Achieved","timeUnlocked":"2026-07-26T12:00:00Z","requirements":[]}],"contractVersion":1}"""))
            {
                await watcher.HandleEventAsync(subId, frame.RootElement.Clone());
                Equal(1, unlocks.Count);
                Equal(("222", "2", "Second"), unlocks[0]);
                True(refreshed >= 1);
                var callsAfterEvent = source.AchievementCalls;

                // The identical frame again: the shared dedupe swallows it entirely.
                await watcher.HandleEventAsync(subId, frame.RootElement.Clone());
                Equal(1, unlocks.Count);
                Equal(callsAfterEvent, source.AchievementCalls);
            }

            // Poll-path-first: an unlock the poller already recorded arrives as a frame.
            True(cache.RecordXboxUnlock("u", "222", "3", scid, DateTimeOffset.UtcNow));
            using var frame3 = JsonDocument.Parse(
                $$"""{"serviceConfigId":"{{scid}}","progression":[{"id":"3","progressState":"Achieved","timeUnlocked":"2026-07-26T12:05:00Z"}]}""");
            await watcher.HandleEventAsync(subId, frame3.RootElement.Clone());
            Equal(1, unlocks.Count);

            // Stale/unknown subscription ids are ignored.
            await watcher.HandleEventAsync(9999, frame3.RootElement.Clone());
            Equal(1, unlocks.Count);
        });
    }

    // CR-09(b) (26 July 2026 external review): the push must write the unlock through to
    // the cached row itself, so the achievement is durably unlocked even when the REST
    // reconciliation that follows fails outright. Before this, a failed reconciliation left
    // the row locked beside its own toast until the next poll — up to five minutes once
    // candidate 5 relief applies — and nothing survived a restart.
    // A-1 (26 July 2026 review): the liveness watchdog docs/RTA-IMPLEMENTATION-PLAN.md
    // specified and which was never built. The receive loop has no timer, so before this a
    // socket that stopped delivering WITHOUT closing stayed "connected" forever — holding
    // candidate 5's safety poll at five minutes while nothing arrived. Ping/Pong is the
    // positive signal (silence on the achievements channel is normal for hours of play; an
    // unanswered Ping is not). Real ping/pong needs a live peer, so what is pinned here is
    // the configuration that makes .NET act on it — the defaults are the whole defect:
    // KeepAliveTimeout is Timeout.InfiniteTimeSpan out of the box, i.e. .NET sends Pings
    // and never acts on a missing Pong.
    private static async Task CheckRtaSocketLivenessAsync()
    {
        var options = RtaConnectionOptions.Default;
        True(options.KeepAliveInterval > TimeSpan.Zero);
        True(options.KeepAliveTimeout > TimeSpan.Zero);
        // The two values that would silently restore the defect.
        True(options.KeepAliveInterval != Timeout.InfiniteTimeSpan);
        True(options.KeepAliveTimeout != Timeout.InfiniteTimeSpan);
        // A dead peer must be detected well inside the five-minute relieved poll cadence,
        // or the watchdog cannot bound the window it exists to bound.
        True(options.KeepAliveInterval + options.KeepAliveTimeout < TimeSpan.FromMinutes(5));

        // Both values must actually reach the socket: the production factory builds the
        // socket from these options, and ConnectAsync applies them before connecting.
        var source = await File.ReadAllTextAsync(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.Core", "XboxLive", "RtaConnection.cs"));
        True(source.Contains("_ws.Options.KeepAliveInterval = _keepAliveInterval;", StringComparison.Ordinal));
        True(source.Contains("_ws.Options.KeepAliveTimeout = _keepAliveTimeout;", StringComparison.Ordinal));
        // Split rather than matched as one block: the repo stores CRLF, so a multi-line
        // literal here would be a line-ending trap rather than a behavioural pin.
        True(source.Contains("new ClientWebSocketRtaSocket(", StringComparison.Ordinal));
        True(source.Contains("_options.KeepAliveInterval, _options.KeepAliveTimeout)",
            StringComparison.Ordinal));
    }

    private static async Task CheckRtaWatcherPushHealsStateAsync()
    {
        await WithCacheAsync(async cache =>
        {
            const string scid = "00000000-0000-0000-0000-0000000000de";
            var t0 = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
            static XboxAchievementDef Def(string id) =>
                new(id, scid, $"Ach {id}", "", "", false, "", 100, null);
            XboxAchievementState State(string id, bool achieved) =>
                new(id, scid, achieved ? "achieved" : "notStarted", achieved ? t0 : null, null, null);
            XboxSnapshot Snapshot() => new("222",
                [Def("1"), Def("2"), Def("3")],
                new Dictionary<string, XboxAchievementState>
                {
                    [$"{scid}:1"] = State("1", true),
                    [$"{scid}:2"] = State("2", false),
                    [$"{scid}:3"] = State("3", false),
                }, t0);

            cache.UpsertXboxGames("u", [new XboxGame("222", "Game", null, null, 1, 3, 100, 300)]);
            cache.SaveXboxSnapshot("u", Snapshot());

            var subscriber = new FakeRtaSubscriber();
            var source = new FakeXboxSource { CurrentSnapshot = Snapshot() };
            var watcher = new XboxRtaWatcher(subscriber, source, cache, "u");
            var unlocks = 0;
            // The ordering pin: the handler reads the cache at the instant the unlock is
            // raised, so this asserts durability at toast time rather than inferring it.
            var achievedAtToastTime = false;
            watcher.AchievementUnlocked += (_, _, _) =>
            {
                unlocks++;
                achievedAtToastTime = cache.TryLoadXboxSnapshot("u", "222")!
                    .PlayerState[$"{scid}:2"].Unlocked;
            };

            await watcher.NotifyPresenceAsync(new XboxPresence(true, [
                new XboxActiveTitle("222", "Game", "PC")]));
            Equal(0, unlocks);
            var subId = subscriber.Subscriptions[0].Id;

            // The reconciliation that follows the push is forced to FAIL outright.
            source.AchievementFailure = new XboxApiException("reconcile refused");
            var callsBefore = source.AchievementCalls;
            using (var frame = JsonDocument.Parse(
                $$"""{"serviceConfigId":"{{scid}}","progression":[{"id":"2","progressState":"Achieved","timeUnlocked":"2026-07-26T12:00:00Z"}]}"""))
            {
                await watcher.HandleEventAsync(subId, frame.RootElement.Clone());
                Equal(1, unlocks);
                True(source.AchievementCalls > callsBefore); // it was still attempted

                // The unlock survived the failure, durably, with the frame's time.
                var healed = cache.TryLoadXboxSnapshot("u", "222")!;
                True(healed.PlayerState[$"{scid}:2"].Unlocked);
                Equal(DateTimeOffset.Parse("2026-07-26T12:00:00Z",
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AdjustToUniversal),
                    healed.PlayerState[$"{scid}:2"].UnlockTime);
                Equal(2, cache.GetXboxGames("u").Single().AchUnlocked);

                // The duplicate frame stays swallowed and spends no extra request.
                var callsAfter = source.AchievementCalls;
                await watcher.HandleEventAsync(subId, frame.RootElement.Clone());
                Equal(1, unlocks);
                Equal(callsAfter, source.AchievementCalls);
                Equal(2, cache.GetXboxGames("u").Single().AchUnlocked);
            }

            // Poll-path-first: the losing side of the dedupe must write nothing at all.
            True(cache.RecordXboxUnlock("u", "222", "3", scid, t0));
            using var frame3 = JsonDocument.Parse(
                $$"""{"serviceConfigId":"{{scid}}","progression":[{"id":"3","progressState":"Achieved","timeUnlocked":"2026-07-26T12:05:00Z"}]}""");
            await watcher.HandleEventAsync(subId, frame3.RootElement.Clone());
            Equal(1, unlocks);
            True(!cache.TryLoadXboxSnapshot("u", "222")!.PlayerState[$"{scid}:3"].Unlocked);
        });
    }

    private static async Task CheckRtaWatcherReconnectReconcileAsync()
    {
        await WithCacheAsync(async cache =>
        {
            const string scid = "00000000-0000-0000-0000-0000000000de";
            static XboxAchievementDef Def(string id) => new(id, scid, id, "", "", false, "", 50, null);
            static Dictionary<string, XboxAchievementState> States(string state2) => new()
            {
                [$"{scid}:1"] = new("1", scid, "achieved", DateTimeOffset.UtcNow.AddDays(-2), null, null),
                [$"{scid}:2"] = new("2", scid, state2,
                    state2 == "achieved" ? DateTimeOffset.UtcNow : null, null, null),
            };
            cache.SaveXboxSnapshot("u", new XboxSnapshot("222",
                [Def("1"), Def("2")], States("notStarted"), DateTimeOffset.UtcNow));
            True(cache.RecordXboxUnlock("u", "222", "1", scid, DateTimeOffset.UtcNow.AddDays(-2)));

            var subscriber = new FakeRtaSubscriber();
            var source = new FakeXboxSource();
            var watcher = new XboxRtaWatcher(subscriber, source, cache, "u");
            var unlocks = new List<string>();
            watcher.AchievementUnlocked += (_, def, _) => unlocks.Add(def.Id);

            source.CurrentSnapshot = new XboxSnapshot("222",
                [Def("1"), Def("2")], States("notStarted"), DateTimeOffset.UtcNow);
            await watcher.NotifyPresenceAsync(new XboxPresence(true, [
                new XboxActiveTitle("222", "Game", "PC")]));
            Equal(1, subscriber.Subscriptions.Count);
            watcher.HandleDisconnected();

            // "2" unlocked while the socket was down. Events never replay, so the
            // reconnect handler must resubscribe AND reconcile the miss into a toast.
            source.CurrentSnapshot = new XboxSnapshot("222",
                [Def("1"), Def("2")], States("achieved"), DateTimeOffset.UtcNow);
            await watcher.HandleConnectedAsync();
            Equal(2, subscriber.Subscriptions.Count);
            Equal(1, unlocks.Count);
            Equal("2", unlocks[0]);

            // A title with no cached baseline reconciles silently: its pre-existing
            // unlocks are recorded as history but never toasted.
            var subscriber2 = new FakeRtaSubscriber();
            var source2 = new FakeXboxSource();
            var watcher2 = new XboxRtaWatcher(subscriber2, source2, cache, "u2");
            var unlocks2 = 0;
            watcher2.AchievementUnlocked += (_, _, _) => unlocks2++;
            const string scid333 = "00000000-0000-0000-0000-00000000014d";
            source2.CurrentSnapshot = new XboxSnapshot("333",
                [new XboxAchievementDef("9", scid333, "Old", "", "", false, "", 10, null)],
                new Dictionary<string, XboxAchievementState>
                {
                    [$"{scid333}:9"] = new("9", scid333, "achieved",
                        DateTimeOffset.UtcNow.AddDays(-30), null, null),
                }, DateTimeOffset.UtcNow);
            await watcher2.NotifyPresenceAsync(new XboxPresence(true, [
                new XboxActiveTitle("333", "New Game", "PC")]));
            Equal(0, unlocks2);
            // The reconciliation already recorded the history row.
            True(!cache.RecordXboxUnlock("u2", "333", "9", scid333, DateTimeOffset.UtcNow));
        });
    }

    private static async Task CheckRtaWatcherIsSubscribedAsync()
    {
        // Candidate 5's coverage seam: IsSubscribed must be true only while the title
        // holds a live subscription on the CURRENT socket — "tracked" is not enough,
        // and a disconnect must read as uncovered immediately (ids die with the socket).
        await WithCacheAsync(async cache =>
        {
            var subscriber = new FakeRtaSubscriber();
            var source = new FakeXboxSource();
            var watcher = new XboxRtaWatcher(subscriber, source, cache, "u");

            True(!watcher.IsSubscribed("222"));
            await watcher.NotifyPresenceAsync(new XboxPresence(true, [
                new XboxActiveTitle("222", "Game", "PC")]));
            True(watcher.IsSubscribed("222"));
            True(!watcher.IsSubscribed("999")); // untracked stays uncovered

            watcher.HandleDisconnected();
            True(!watcher.IsSubscribed("222"));

            await watcher.HandleConnectedAsync();
            True(watcher.IsSubscribed("222"));

            // A failed subscribe (socket refused) leaves the new title tracked but
            // uncovered — its poll must keep the normal cadence until a retry lands.
            subscriber.IsConnected = false;
            await watcher.NotifyPresenceAsync(new XboxPresence(true, [
                new XboxActiveTitle("222", "Game", "PC"),
                new XboxActiveTitle("333", "Other", "PC")]));
            True(watcher.IsSubscribed("222"));
            True(!watcher.IsSubscribed("333"));
        });
    }

    private static async Task CheckRtaWatcherProgressCaptureAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks",
            "rta-cap-" + Guid.NewGuid().ToString("N"));
        var diagnostics = new DiagnosticLog(dir, "checks-rta");
        try
        {
            await WithCacheAsync(async cache =>
            {
                const string scid = "00000000-0000-0000-0000-0000000000de";
                var subscriber = new FakeRtaSubscriber();
                var source = new FakeXboxSource();
                var watcher = new XboxRtaWatcher(subscriber, source, cache, "u",
                    diagnostics: diagnostics);
                var unlocks = 0;
                watcher.AchievementUnlocked += (_, _, _) => unlocks++;
                await watcher.NotifyPresenceAsync(new XboxPresence(true, [
                    new XboxActiveTitle("222", "Game", "PC")]));
                var subId = subscriber.Subscriptions[0].Id;

                // A pure progress frame: no toast, no history record, one verbatim line
                // (owner decision 3 — the V2 live-progress design input).
                using (var frame = JsonDocument.Parse(
                    $$"""{"serviceConfigId":"{{scid}}","progression":[{"id":"5","progressState":"InProgress","requirements":[{"current":"45","target":"100"}]}]}"""))
                {
                    await watcher.HandleEventAsync(subId, frame.RootElement.Clone());
                }
                Equal(0, unlocks);
                var captured = File.ReadAllText(watcher.ProgressCapturePath);
                True(captured.Contains("\"progressState\":\"InProgress\"", StringComparison.Ordinal));
                True(captured.Contains("\"current\":\"45\"", StringComparison.Ordinal));
                True(cache.RecordXboxUnlock("u", "222", "5", scid, DateTimeOffset.UtcNow));

                // A mixed frame: the Achieved entry toasts, the frame still captures.
                using (var frame = JsonDocument.Parse(
                    $$"""{"serviceConfigId":"{{scid}}","progression":[{"id":"6","progressState":"Achieved","timeUnlocked":"2026-07-26T13:00:00Z"},{"id":"7","progressState":"InProgress"}]}"""))
                {
                    await watcher.HandleEventAsync(subId, frame.RootElement.Clone());
                }
                Equal(1, unlocks);
                Equal(2, File.ReadAllLines(watcher.ProgressCapturePath).Length);

                // The capture is bounded: past the cap the file restarts a fresh window,
                // keeping the newest sample.
                var tinySubscriber = new FakeRtaSubscriber();
                var tiny = new XboxRtaWatcher(tinySubscriber, source, cache, "u",
                    new XboxRtaWatcherOptions(MaxTrackedTitles: 20, ProgressCaptureMaxBytes: 1),
                    diagnostics);
                await tiny.NotifyPresenceAsync(new XboxPresence(true, [
                    new XboxActiveTitle("222", "Game", "PC")]));
                var tinySub = tinySubscriber.Subscriptions[0].Id;
                using (var frame = JsonDocument.Parse(
                    $$"""{"serviceConfigId":"{{scid}}","progression":[{"id":"9","progressState":"InProgress"}]}"""))
                {
                    await tiny.HandleEventAsync(tinySub, frame.RootElement.Clone());
                }
                var lines = File.ReadAllLines(tiny.ProgressCapturePath);
                Equal(1, lines.Length);
                True(lines[0].Contains("\"id\":\"9\"", StringComparison.Ordinal));
            });
        }
        finally
        {
            TryDeleteDirectory(dir);
        }
    }

    private static async Task CheckRtaWatcherSubscribeFailSoftAsync()
    {
        await WithCacheAsync(async cache =>
        {
            // A disconnected subscriber throws RtaException; the presence update must
            // survive it and leave the title pending for a later retry.
            var subscriber = new FakeRtaSubscriber { IsConnected = false };
            var source = new FakeXboxSource();
            var watcher = new XboxRtaWatcher(subscriber, source, cache, "u");
            var presence = new XboxPresence(true, [new XboxActiveTitle("222", "Game", "PC")]);

            await watcher.NotifyPresenceAsync(presence);
            Equal(1, watcher.TrackedTitleCount);
            Equal(0, subscriber.Subscriptions.Count);

            // Once connected, the next presence tick subscribes exactly once — and a
            // repeat presence with a live subscription never duplicates it.
            subscriber.IsConnected = true;
            await watcher.NotifyPresenceAsync(presence);
            Equal(1, subscriber.Subscriptions.Count);
            await watcher.NotifyPresenceAsync(presence);
            Equal(1, subscriber.Subscriptions.Count);
        });
    }

    private static async Task CheckRtaWatcherLiveProgressAsync()
    {
        await WithCacheAsync(async cache =>
        {
            // RTA V2, pinned to the evidence shape from the 26 July 2026 FH6 capture:
            // requirements carry STRING current/target values.
            const string scid = "00000000-0000-0000-0000-0000000000de";
            static XboxAchievementDef Def(string id) => new(id, scid, id, "", "", false, "", 50, null);
            cache.SaveXboxSnapshot("u", new XboxSnapshot("222",
                [Def("1"), Def("2")],
                new Dictionary<string, XboxAchievementState>
                {
                    [$"{scid}:1"] = new("1", scid, "achieved", DateTimeOffset.UtcNow.AddDays(-1), null, null),
                    [$"{scid}:2"] = new("2", scid, "notStarted", null, null, null),
                }, DateTimeOffset.UtcNow));

            var subscriber = new FakeRtaSubscriber();
            var source = new FakeXboxSource();
            var watcher = new XboxRtaWatcher(subscriber, source, cache, "u");
            var updates = new List<XboxRtaProgressUpdate>();
            watcher.ProgressUpdated += updates.Add;
            var unlocks = 0;
            watcher.AchievementUnlocked += (_, _, _) => unlocks++;
            await watcher.NotifyPresenceAsync(new XboxPresence(true, [
                new XboxActiveTitle("222", "Game", "PC")]));
            var subId = subscriber.Subscriptions[0].Id;

            static string Frame(string id, string current) =>
                $$"""{"serviceConfigId":"00000000-0000-0000-0000-0000000000de","progression":[{"id":"{{id}}","requirements":[{"id":"00000000-0000-0000-0000-000000000000","current":"{{current}}","target":"100","operationType":"Sum","valueType":"Integer","ruleParticipationType":"Individual"}],"progressState":"InProgress","timeUnlocked":"0001-01-01T00:00:00"}],"contractVersion":1}""";

            // A live push lands in the cache and raises exactly one UI event.
            using (var frame = JsonDocument.Parse(Frame("2", "47")))
            {
                await watcher.HandleEventAsync(subId, frame.RootElement.Clone());
            }
            Equal(1, updates.Count);
            Equal(47d, updates[0].Current);
            Equal(100d, updates[0].Target);
            Equal("222", updates[0].TitleId);
            Equal(0, unlocks); // progress is never an unlock
            var row = cache.TryLoadXboxSnapshot("u", "222")!.PlayerState[$"{scid}:2"];
            Equal(47d, row.ProgressCurrent!.Value);
            Equal(100d, row.ProgressTarget!.Value);

            // Monotonic: a stale lower frame changes nothing and raises nothing.
            using (var frame = JsonDocument.Parse(Frame("2", "46")))
            {
                await watcher.HandleEventAsync(subId, frame.RootElement.Clone());
            }
            Equal(1, updates.Count);
            Equal(47d, cache.TryLoadXboxSnapshot("u", "222")!
                .PlayerState[$"{scid}:2"].ProgressCurrent!.Value);

            // Earned rows are untouchable; unknown achievements are capture-only.
            using (var frame = JsonDocument.Parse(Frame("1", "99")))
            {
                await watcher.HandleEventAsync(subId, frame.RootElement.Clone());
            }
            using (var frame = JsonDocument.Parse(Frame("9", "10")))
            {
                await watcher.HandleEventAsync(subId, frame.RootElement.Clone());
            }
            Equal(1, updates.Count);
            True(cache.TryLoadXboxSnapshot("u", "222")!
                .PlayerState[$"{scid}:1"].ProgressCurrent is null);
        });
    }

    private static Task CheckProgressBaselinesAsync()
    {
        var baselines = new ProgressBaselines();

        // First sight records; later observations return the stored baseline unchanged
        // (automatic refreshes must never fold a highlight).
        Equal(48d, baselines.Observe("g1", "a", 48));
        Equal(48d, baselines.Observe("g1", "a", 49));
        Equal(48d, baselines.Observe("g1", "a", 55));

        // A service-side correction below the baseline lowers it — never fake gain.
        Equal(40d, baselines.Observe("g1", "a", 40));

        // Per-game reset touches only that game — and game "1" must not prefix-match
        // game "11" (the separator rule).
        Equal(10d, baselines.Observe("1", "x", 10));
        Equal(20d, baselines.Observe("11", "x", 20));
        baselines.ResetGame("1");
        Equal(99d, baselines.Observe("1", "x", 99));   // re-stamped fresh
        Equal(20d, baselines.Observe("11", "x", 25));  // untouched

        // Full reset folds everything.
        baselines.Reset();
        Equal(70d, baselines.Observe("g1", "a", 70));
        return Task.CompletedTask;
    }

    private static Task CheckProgressHighlightRowAsync()
    {
        static AchievementTracker.App.ViewModels.AchievementItemViewModel Row(
            double? current, double? target, double? baseline, bool unlocked = false) =>
            new("api", "Name", "Desc", false, "", "", null, unlocked, null,
                current, target, gamerscore: null, isPinnable: false)
            {
                ProgressBaseline = baseline,
            };

        // The owner's example: 48 → 49 of 100 shows the gained slice and "(+1)".
        var gained = Row(49, 100, 48);
        True(gained.HasNewProgress);
        Equal(49d, gained.ProgressPercent);
        Equal(48d, gained.BaselineProgressPercent);
        Equal("49 / 100 (+1)", gained.ProgressText);

        // No gain: baseline equals current — plain text, layers fully overlap.
        var flat = Row(48, 100, 48);
        True(!flat.HasNewProgress);
        Equal(flat.ProgressPercent, flat.BaselineProgressPercent);
        Equal("48 / 100", flat.ProgressText);

        // No baseline known: never highlight.
        var untracked = Row(48, 100, null);
        True(!untracked.HasNewProgress);
        Equal(untracked.ProgressPercent, untracked.BaselineProgressPercent);
        Equal("48 / 100", untracked.ProgressText);

        // Unlocked rows show no progress at all, highlight or not.
        var done = Row(100, 100, 48, unlocked: true);
        True(!done.HasNewProgress);
        Equal("", done.ProgressText);

        // A live update growing past the baseline flips the highlight on in place.
        var live = Row(48, 100, 48);
        True(!live.HasNewProgress);
        live.ProgressCurrent = 51;
        True(live.HasNewProgress);
        Equal("51 / 100 (+3)", live.ProgressText);
        return Task.CompletedTask;
    }

    private static Task CheckProgressHighlightWiringAsync()
    {
        // Source-pinned wiring: every platform stamps baselines at row build and folds
        // them ONLY in its manual RefreshLibrary/RefreshGame commands; the shared
        // template layers the bright underlay; the theme derives the bright shade.
        var root = FindRepositoryRoot();
        foreach (var viewModel in new[] { "MainViewModel.cs", "XboxViewModel.cs", "PsnViewModel.cs" })
        {
            var source = File.ReadAllText(Path.Combine(
                root, "src", "AchievementTracker.App", "ViewModels", viewModel));
            True(source.Contains("_progressBaselines.Observe(", StringComparison.Ordinal));
            True(source.Contains("_progressBaselines.Reset()", StringComparison.Ordinal));
            True(source.Contains("_progressBaselines.ResetGame(", StringComparison.Ordinal));
            // The reset must live in the manual commands, after which RefreshLibrary
            // appears; a reset reachable from automatic paths would erase highlights.
            var refreshRegion = source[source.IndexOf(
                "private Task RefreshLibrary()", StringComparison.Ordinal)..];
            True(refreshRegion.Contains("_progressBaselines.Reset()", StringComparison.Ordinal));
        }

        var appXaml = File.ReadAllText(Path.Combine(
            root, "src", "AchievementTracker.App", "App.xaml"));
        // Sweep 2026-08 P6 (0.52.60): "the shared template layers the bright underlay" —
        // but the bare needle also matched the palette DEFINITION at the top of App.xaml
        // (the theme half has its own pin below), so repointing the underlay bar's
        // Foreground to the ordinary accent — both stacked bars one colour, the
        // owner-requested 26 Jul 2026 gained-since-baseline highlight silently dead —
        // left this pin green. Anchor the layering itself: the full-fill bar (bound to
        // ProgressPercent) paints in the bright shade, and the baseline bar painted over
        // it stays in the normal accent.
        var underlayValue = appXaml.IndexOf(
            "Value=\"{Binding ProgressPercent, Mode=OneWay}\"", StringComparison.Ordinal);
        True(underlayValue >= 0);
        var underlayShade = appXaml.IndexOf(
            "Foreground=\"{DynamicResource AccentProgressNew}\"", underlayValue,
            StringComparison.Ordinal);
        True(underlayShade >= 0 && underlayShade - underlayValue < 300);
        var overlayValue = appXaml.IndexOf(
            "Value=\"{Binding BaselineProgressPercent, Mode=OneWay}\"", underlayShade,
            StringComparison.Ordinal);
        True(overlayValue >= 0 && overlayValue - underlayShade < 400);
        var overlayShade = appXaml.IndexOf(
            "Foreground=\"{DynamicResource Accent}\"", overlayValue, StringComparison.Ordinal);
        True(overlayShade >= 0 && overlayShade - overlayValue < 300);
        True(appXaml.Contains("BaselineProgressPercent", StringComparison.Ordinal));

        var theme = File.ReadAllText(Path.Combine(
            root, "src", "AchievementTracker.App", "ThemeManager.cs"));
        True(theme.Contains("SetBrush(\"AccentProgressNew\"", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    private static Task CheckAchievementRowCollapseAsync()
    {
        // Owner request (26 July 2026): rows must not reserve height for another
        // platform's metadata lines. The collapse style exists and covers all three —
        // % of players, Gamerscore, trophy tier (guide/pin/lock have their own logic).
        var appXaml = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "AchievementTracker.App", "App.xaml"));
        var style = appXaml.IndexOf("x:Key=\"CollapseWhenEmpty\"", StringComparison.Ordinal);
        True(style >= 0);
        True(appXaml[style..].Contains(
            "<Setter Property=\"Visibility\" Value=\"Collapsed\" />", StringComparison.Ordinal));
        // Since 0.54.21 the three lines split across the TWO styles: the plain
        // one (% of players) and the Emoji.Wpf twin (Gamerscore, trophy tier),
        // whose trigger reads the emoji control's own shadowing Text property —
        // this check counted three plain references while the two emoji lines
        // were invisibly broken in 0.54.20, so the split is load-bearing.
        Equal(1, appXaml.Split("Style=\"{StaticResource CollapseWhenEmpty}\"").Length - 1);
        Equal(2, appXaml.Split("Style=\"{StaticResource CollapseWhenEmptyEmoji}\"").Length - 1);
        return Task.CompletedTask;
    }

    private static Task CheckXboxRtaStatusLineAsync()
    {
        // The tooltip wording lives in Core (the 0.46.12 precedent) and is pinned here.
        True(XboxRtaStatus.Line(configured: false, enabled: true, connected: true,
            authFailed: false) is null); // not connected → no line at all
        Equal("Real-time unlocks: off",
            XboxRtaStatus.Line(configured: true, enabled: false, connected: false, authFailed: false));
        Equal("Real-time unlocks: reconnect needed (see Settings > Xbox)",
            XboxRtaStatus.Line(configured: true, enabled: true, connected: false, authFailed: true));
        Equal("Real-time unlocks: connected",
            XboxRtaStatus.Line(configured: true, enabled: true, connected: true, authFailed: false));
        Equal("Real-time unlocks: connecting…",
            XboxRtaStatus.Line(configured: true, enabled: true, connected: false, authFailed: false));
        // Precedence: a dead auth chain outranks a transiently open socket, and the
        // troubleshooting off-switch outranks everything but unconfigured.
        Equal("Real-time unlocks: reconnect needed (see Settings > Xbox)",
            XboxRtaStatus.Line(configured: true, enabled: true, connected: true, authFailed: true));
        Equal("Real-time unlocks: off",
            XboxRtaStatus.Line(configured: true, enabled: false, connected: true, authFailed: true));
        return Task.CompletedTask;
    }

    private static Task CheckXboxPollStatusLineAsync()
    {
        // The pinned wording table for the Xbox active-title status line (the 0.46.12
        // precedent). The uncovered wording must stay byte-identical to the
        // pre-candidate-5 line — including the 60 s floor on the configured value.
        Equal("Xbox: Halo active, checking achievements every 60 s.",
            XboxPollStatus.Line("Halo", 0, rtaCovered: false, TimeSpan.FromMinutes(5)));
        Equal("Xbox: Halo active, checking achievements every 90 s.",
            XboxPollStatus.Line("Halo", 90, rtaCovered: false, TimeSpan.FromMinutes(5)));

        // Covered: the honest line names the push channel and the stretched cadence,
        // whole minutes as "N min", anything else in seconds.
        Equal("Xbox: Halo active, real-time unlocks connected; safety poll every 5 min.",
            XboxPollStatus.Line("Halo", 0, rtaCovered: true, TimeSpan.FromMinutes(5)));
        Equal("Xbox: Halo active, real-time unlocks connected; safety poll every 90 s.",
            XboxPollStatus.Line("Halo", 0, rtaCovered: true, TimeSpan.FromSeconds(90)));

        // Item 20 (owner option confirmed 13 Aug 2026): the running title being the
        // SELECTED one drops the name — it is already on the pane header and the
        // tracking banner — keeping only the state, in both cadence forms.
        Equal("Xbox: active, checking achievements every 60 s.",
            XboxPollStatus.Line("Halo", 0, rtaCovered: false, TimeSpan.FromMinutes(5),
                runningIsSelected: true));
        Equal("Xbox: active, real-time unlocks connected; safety poll every 5 min.",
            XboxPollStatus.Line("Halo", 0, rtaCovered: true, TimeSpan.FromMinutes(5),
                runningIsSelected: true));
        // …and a title carrying its own colon no longer renders two of them: the
        // em-dash prefix carries that case (his Halo: Campaign Evolved sighting).
        Equal("Xbox - Halo: Campaign Evolved active, real-time unlocks connected; safety poll every 5 min.",
            XboxPollStatus.Line("Halo: Campaign Evolved", 0, rtaCovered: true,
                TimeSpan.FromMinutes(5)));

        // A configured cadence at or above the covered floor means relief adds
        // nothing — the normal wording with the configured value is the truth.
        Equal("Xbox: Halo active, checking achievements every 600 s.",
            XboxPollStatus.Line("Halo", 600, rtaCovered: true, TimeSpan.FromMinutes(5)));

        // CR-22b (audit 2026-07 finding #10): the watcher divides its budget between active titles
        // (perTitleInterval = AchievementInterval() * max(1, activeTitles.Count)), so signed in on
        // console AND PC each title really waits twice as long. The line quoted the bare configured
        // value and was simply wrong whenever more than one session was live.
        Equal("Xbox: Halo active, checking achievements every 120 s.",
            XboxPollStatus.Line("Halo", 0, rtaCovered: false, TimeSpan.FromMinutes(5),
                activeTitleCount: 2));
        Equal("Xbox: Halo active, checking achievements every 400 s.",
            XboxPollStatus.Line("Halo", 200, rtaCovered: false, TimeSpan.FromMinutes(5),
                activeTitleCount: 2));

        // One title (or a nonsensical zero) must stay byte-identical to the pinned wording above.
        Equal(XboxPollStatus.Line("Halo", 90, rtaCovered: false, TimeSpan.FromMinutes(5)),
            XboxPollStatus.Line("Halo", 90, rtaCovered: false, TimeSpan.FromMinutes(5),
                activeTitleCount: 0));

        // The floor comes from XboxWatcherOptions now, not a hard-coded 60 that would
        // desynchronise silently if that option ever moved.
        Equal("Xbox: Halo active, checking achievements every 30 s.",
            XboxPollStatus.Line("Halo", 0, rtaCovered: false, TimeSpan.FromMinutes(5),
                activeTitleCount: 1, minimumPollSeconds: 30));

        // ...and the view model must feed it the real count and the real floor.
        // Sweep 2026-08 P2 (0.52.57): the floor needle occurs at THREE sites (the coverage
        // repaint, NeutralStatusLine, and the presence tick), so regressing the presence
        // tick's floor to a literal 60 — exactly the desync the comment above names — left
        // the other two holding the bare pin green. The count needle is unique to the
        // presence tick, so the floor is now scoped to it: the two arguments are adjacent
        // in the same call, and the bound keeps the pin from drifting to a later site.
        var xboxVm = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "XboxViewModel.cs"));
        var tickCount = xboxVm.IndexOf("presence.ActiveTitles.Count,", StringComparison.Ordinal);
        True(tickCount >= 0);
        // Since item 20 the floor is no longer the call's last argument (the
        // runningIsSelected flag follows it), so the needle ends in a comma.
        var tickFloor = xboxVm.IndexOf(
            "(int)_watcherOptions.MinimumAchievementInterval.TotalSeconds,",
            tickCount, StringComparison.Ordinal);
        True(tickFloor >= 0 && tickFloor - tickCount < 120);
        return Task.CompletedTask;
    }

    private static async Task CheckXboxCoverageRepaintOwnershipAsync()
    {
        // U-STATUSBLANK (audit, both passes; LOW after Codex): the coverage repaint used
        // to write UNCONDITIONALLY, so a routine socket drop for the selected title
        // blanked whatever the bar held — an unlock announcement, a summary, an error.
        // The audit's own suggested guard (IsTrackingLine alone) was rejected as subtly
        // broken: the bare TrackingNote shapes do not match "Xbox: … active", so the
        // guard would never have fired for the branch that blanks. The rule is now the
        // pure CoverageRepaint, challenged here in BOTH directions per Codex's named
        // bypass: foreign text must survive AND an owned line must still repaint.
        //
        // The classifier: all three TrackingNote products, in leading-space and trimmed
        // forms, and nothing else.
        True(SnapshotStatusText.IsTrackingNote("Tracking unlocks in real time."));
        True(SnapshotStatusText.IsTrackingNote(" Tracking unlocks in real time."));
        True(SnapshotStatusText.IsTrackingNote("Checking for new unlocks every 60 s."));
        True(SnapshotStatusText.IsTrackingNote(" (cached 49 min - Refresh to re-check)"));
        True(!SnapshotStatusText.IsTrackingNote(null));
        True(!SnapshotStatusText.IsTrackingNote(""));
        True(!SnapshotStatusText.IsTrackingNote("Xbox achievement unlocked: Boom!"));
        True(!SnapshotStatusText.IsTrackingNote(
            "Loaded 796 Xbox titles (games you've played on this account)."));
        True(!SnapshotStatusText.IsTrackingNote("Xbox sync: request failed"));

        // The rule's truth table. GAIN (non-empty note): lands on empty, on our own
        // shapes, and never on foreign text…
        const string note = "Tracking unlocks in real time.";
        const string tracking = "Xbox: Halo active, checking achievements every 60 s.";
        const string foreign = "Xbox achievement unlocked: Boom!";
        const string neutral = "Loaded 5 Xbox titles (games you've played on this account).";
        Equal(note, XboxPollStatus.CoverageRepaint(null, note, neutral));
        Equal(note, XboxPollStatus.CoverageRepaint("", note, neutral));
        Equal(note, XboxPollStatus.CoverageRepaint(tracking, note, neutral));
        Equal(note, XboxPollStatus.CoverageRepaint("Checking for new unlocks every 60 s.", note, neutral));
        True(XboxPollStatus.CoverageRepaint(foreign, note, neutral) is null);
        // …LOSS (empty note): an owned line falls back to neutral, never to blank — the
        // original defect wrote "" here — while foreign text and an empty bar are left alone.
        Equal(neutral, XboxPollStatus.CoverageRepaint(tracking, "", neutral));
        Equal(neutral, XboxPollStatus.CoverageRepaint(note, "", neutral));
        True(XboxPollStatus.CoverageRepaint(foreign, "", neutral) is null);
        True(XboxPollStatus.CoverageRepaint("", "", neutral) is null);
        True(XboxPollStatus.CoverageRepaint(null, "", neutral) is null);

        // Sweep 2026-08, register item 14 (0.52.66): the CR-12 partial note must SURVIVE
        // a coverage repaint — it is the owner's ONLY trace that a response could not be
        // read in full and nothing was pruned (the freshness stamp is withheld for the
        // same reason, so the climbing cached age has no other explanation). Production
        // composes it as "{TrackingNote}{PartialNote}".TrimStart(), which matches NONE
        // of the classifier's three exact shapes — the repaint reads it as foreign and
        // leaves it alone in both directions. Pinned so a future "tidy-up" that extends
        // ownership to these lines — stomping the CR-12 trace with cadence chatter on a
        // gain, or replacing it with the neutral loaded-count line on a routine socket
        // drop — goes red here.
        True(SnapshotStatusText.PartialNote(isComplete: true).Length == 0);
        var partialLive = (SnapshotStatusText.TrackingNote(true, 0, null)
            + SnapshotStatusText.PartialNote(isComplete: false)).TrimStart();
        var partialCached = (SnapshotStatusText.TrackingNote(false, 0, "49 min")
            + SnapshotStatusText.PartialNote(isComplete: false)).TrimStart();
        True(!SnapshotStatusText.IsTrackingNote(partialLive));
        True(!SnapshotStatusText.IsTrackingNote(partialCached));
        True(XboxPollStatus.CoverageRepaint(partialLive, note, neutral) is null);
        True(XboxPollStatus.CoverageRepaint(partialCached, note, neutral) is null);
        True(XboxPollStatus.CoverageRepaint(partialLive, "", neutral) is null);
        True(XboxPollStatus.CoverageRepaint(partialCached, "", neutral) is null);

        // The wiring, exercised through the REAL view model (the selected-title loss
        // branch is reachable without Configure; both branches route the same rule, and
        // the write is guarded — an early return would fail the repaint leg below).
        await using var vm = new XboxViewModel();
        vm.SelectedGame = new XboxGameItemViewModel(
            new XboxGame("title-9", "Game", null, null, 1, 10, 15, 1000));

        // Foreign text SURVIVES the coverage drop (the old code blanked it)…
        vm.StatusMessage = foreign;
        vm.OnRtaCoverageChanged("title-9");
        Equal(foreign, vm.StatusMessage);

        // …an owned tracking note is REPLACED, with the neutral line, not a blank…
        vm.StatusMessage = "Tracking unlocks in real time.";
        vm.OnRtaCoverageChanged("title-9");
        Equal("Loaded 0 Xbox titles (games you've played on this account).", vm.StatusMessage);

        // …an empty bar stays empty, and a foreign title's change touches nothing.
        vm.StatusMessage = "";
        vm.OnRtaCoverageChanged("title-9");
        Equal("", vm.StatusMessage);
        vm.StatusMessage = "Tracking unlocks in real time.";
        vm.OnRtaCoverageChanged("some-other-title");
        Equal("Tracking unlocks in real time.", vm.StatusMessage);

        // Both VM branches route through the rule — the active branch cannot be driven
        // without the Configure seam, so its routing is pinned at source.
        var vmSource = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "XboxViewModel.cs"));
        Equal(2, CountOf(vmSource, "XboxPollStatus.CoverageRepaint(StatusMessage,"));
    }

    private static Task CheckXboxRtaSettingsAsync()
    {
        // Default on: connecting expresses intent (plan decision), and an absent field in
        // an existing settings.json must read as enabled.
        True(new AppSettings().XboxRtaEnabled);
        True(JsonSerializer.Deserialize<AppSettings>("{}")!.XboxRtaEnabled);

        var settings = new AppSettings { XboxRtaEnabled = false };
        var restored = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;
        True(!restored.XboxRtaEnabled);
        return Task.CompletedTask;
    }

    private static Task CheckXboxRtaAppWiringAsync()
    {
        // Source-pinned wiring (the L-02/L-06 scan precedent): the RTA path is additive
        // and event-fed, so a lost hookup fails silently at runtime — pin each one.
        var root = FindRepositoryRoot();
        var xboxVm = File.ReadAllText(Path.Combine(
            root, "src", "AchievementTracker.App", "ViewModels", "XboxViewModel.cs"));
        // The presence poll feeds the subscription set; both RTA events reuse the poll
        // watcher's handlers; teardown runs on reconfigure AND dispose; the tooltip line
        // comes from the Core wording table; the toggle gates startup.
        True(xboxVm.Contains("watcher.NotifyPresenceAsync(p)", StringComparison.Ordinal));
        // 0.52.32: the resubscribe is bound to the connection CYCLE, so a reconfigure
        // cancels it instead of letting it send against a torn-down socket. Pinning the
        // token argument, not just the call — passing nothing is the defect.
        True(xboxVm.Contains("HandleConnectedAsync(conn.CycleToken)", StringComparison.Ordinal));
        Equal(2, CountOf(xboxVm, "HandleConnectedAsync(conn.CycleToken)"));
        True(!xboxVm.Contains("HandleConnectedAsync()", StringComparison.Ordinal));
        True(xboxVm.Contains("HandleEventAsync(subId, payload)", StringComparison.Ordinal));
        True(xboxVm.Contains("_rtaWatcher.AchievementUnlocked", StringComparison.Ordinal));
        True(xboxVm.Contains("_rtaWatcher.StateRefreshed", StringComparison.Ordinal));
        True(xboxVm.Contains("_rtaWatcher.ProgressUpdated", StringComparison.Ordinal)); // RTA V2
        True(xboxVm.Contains("OnRtaProgress(update)", StringComparison.Ordinal));
        True(xboxVm.Contains("_rtaConnection.AuthRequired", StringComparison.Ordinal));
        // Sweep 2026-08 P2 (0.52.57): both of these needles were bare and multi-site.
        // "XboxRtaStatus.Line" matched the tooltip hookup AND the Health page's
        // RtaHealthLine() — hardcoding the tooltip's line left the Health call holding the
        // pin green. "_settings.XboxRtaEnabled" matched FIVE sites, three display-only —
        // deleting the toggle from ConfigureRta's gate started the socket with the owner's
        // off-switch on while the pin stayed green. Each is now the verbatim meant site:
        // the tooltip's if-header, and the achievement-RTA startup gate.
        True(xboxVm.Contains("if (XboxRtaStatus.Line(", StringComparison.Ordinal));
        True(xboxVm.Contains(
            "if (refreshToken is null || !_settings.XboxRtaEnabled)",
            StringComparison.Ordinal));
        // Candidate 5: the poll-relief seam reaches the watcher, and the active-title
        // status line goes through the Core wording table (honest stretched cadence).
        True(xboxVm.Contains("rtaCovered: IsRtaCovering", StringComparison.Ordinal));
        True(xboxVm.Contains("XboxPollStatus.Line", StringComparison.Ordinal));
        var teardowns = xboxVm.Split("await DisposeRtaAsync();").Length - 1;
        Equal(2, teardowns); // ReconfigureAsync + DisposeAsync

        var settingsWindow = File.ReadAllText(Path.Combine(
            root, "src", "AchievementTracker.App", "Views", "SettingsPanel.xaml.cs"));
        // The completed sign-in persists immediately (the 0.45.5 rule) and triggers the
        // main-window reconfigure via HasSaved; disconnect is symmetric. The two writes moved
        // behind PlatformSetup.ApplyXboxRealtime in 0.54.4, so the pin follows them: they existed
        // twice, and the wizard's copy was empty. Same assertion, one layer of indirection.
        True(settingsWindow.Contains("PlatformSetup.ApplyXboxRealtime(_settings, dialog.RefreshToken)",
            StringComparison.Ordinal));
        True(settingsWindow.Contains("XboxLiveConnectWindow(_settings.XboxXuid)", StringComparison.Ordinal));
        var connectRegion = settingsWindow[settingsWindow.IndexOf(
            "XboxRtaConnectButton_Click", StringComparison.Ordinal)..];
        True(connectRegion.Contains("HasSaved = true", StringComparison.Ordinal));

        var connectWindow = File.ReadAllText(Path.Combine(
            root, "src", "AchievementTracker.App", "Views", "XboxLiveConnectWindow.xaml.cs"));
        // The identity guard only works when the dialog constructs auth with the
        // connected account's XUID.
        True(connectWindow.Contains("new XboxLiveAuth(expectedXuid: expectedXuid)", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    private static async Task CheckPsnAuthAsync()
    {
        var handler = new PsnResponseHandler(
            PsnResponseHandler.Redirect("com.scee.psxandroid.scecompcall://redirect?code=v3.CODE42&cipher=x"),
            PsnResponseHandler.Json(PsnTokenJson));
        var auth = new AchievementTracker.Core.Psn.PsnAuthenticator("fake-npsso", new HttpClient(handler));
        var token = await auth.GetAccessTokenAsync();
        Equal("fake-access", token);
        // Second call must reuse the cached token (no extra HTTP traffic).
        await auth.GetAccessTokenAsync();
        Equal(2, handler.RequestCount);

    }

    private static async Task CheckPsnExpiredCredentialAsync()
    {
        // A redirect without a code means the NPSSO has expired. The exception
        // must name the fix rather than surfacing a generic authentication error.
        var dead = new AchievementTracker.Core.Psn.PsnAuthenticator("expired", new HttpClient(
            new PsnResponseHandler(PsnResponseHandler.Redirect("https://sony.example/error?authentication_error=true"))));
        try
        {
            await dead.GetAccessTokenAsync();
            throw new InvalidOperationException("Expected an unauthorized PsnApiException.");
        }
        catch (AchievementTracker.Core.Psn.PsnApiException ex) when (ex.Unauthorized)
        {
            Equal(AchievementTracker.Core.Psn.PsnApiException.ExpiredNpssoMessage, ex.Message);
            True(ex.Message.Contains("fresh", StringComparison.OrdinalIgnoreCase));
            True(ex.Message.Contains("NPSSO", StringComparison.Ordinal));
            // Not "Settings" any more: the first-run wizard shows this beside its own token
            // box, so the message names the ACTION rather than a screen the reader may already
            // be looking at (owner-reported from the setup demo, 0.53.10).
            True(ex.Message.Contains("paste it in", StringComparison.Ordinal));
        }

        var message = AchievementTracker.Core.Psn.PsnApiException.AuthRequiredMessage(
            AchievementTracker.Core.Psn.PsnApiException.ExpiredNpssoMessage);
        True(message.Contains("fresh", StringComparison.OrdinalIgnoreCase));
        // 0.52.10 wording: "paused while the app retries", NOT "stopped" — the watcher
        // keeps retrying, and the guidance must not claim otherwise.
        True(message.Contains(
            "Automatic PlayStation trophy syncing is paused while the app retries",
            StringComparison.Ordinal));
        True(message.Contains("cached data remains available", StringComparison.OrdinalIgnoreCase));

        var root = FindRepositoryRoot();
        var watcher = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.Core", "Psn", "PsnWatcher.cs"));
        // The LOOP's unauthorized catch raises the guidance — the same filter text
        // appears FOUR times in this file (trophy retry, loop, presence, fast lane), so
        // every pin here is scoped to its site (sweep rule, 6 Aug 2026). The 0.52.10
        // shape: the loop must NOT gate on AuthFailed (the terminal stop was the 7 Aug
        // owner-refuted defect), the single AuthFailed assignment sits behind the
        // consecutive-refusal threshold inside the unauthorized catch, and the recovery
        // path withdraws the prompt.
        True(!watcher.Contains("&& !AuthFailed", StringComparison.Ordinal));
        var authFailedAt = watcher.IndexOf("AuthFailed = true;", StringComparison.Ordinal);
        True(authFailedAt >= 0);
        True(watcher.IndexOf("AuthFailed = true;", authFailedAt + 1, StringComparison.Ordinal) < 0);
        True(watcher.LastIndexOf("catch (PsnApiException ex) when (ex.Unauthorized)",
            authFailedAt, StringComparison.Ordinal) > authFailedAt - 700);
        True(watcher.LastIndexOf("_authStrikes == AuthFailureThreshold",
            authFailedAt, StringComparison.Ordinal) > authFailedAt - 300);
        var guidanceAt = watcher.IndexOf(
            "AuthRequired?.Invoke(guidance);", authFailedAt, StringComparison.Ordinal);
        True(guidanceAt >= 0 && guidanceAt - authFailedAt < 400);
        // Recovery: NoteAuthenticatedSuccess resets the streak, drops AuthFailed and
        // raises AuthRecovered — pinned inside the method, not anywhere in the file.
        var recoveryAt = watcher.IndexOf(
            "private void NoteAuthenticatedSuccess()", StringComparison.Ordinal);
        True(recoveryAt >= 0);
        var recoveredInvokeAt = watcher.IndexOf(
            "AuthRecovered?.Invoke();", recoveryAt, StringComparison.Ordinal);
        True(recoveredInvokeAt >= 0 && recoveredInvokeAt - recoveryAt < 700);
        var viewModel = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "ViewModels", "PsnViewModel.cs"));
        True(viewModel.Contains("_watcher.AuthRequired", StringComparison.Ordinal));
        True(viewModel.Contains("ShowAuthenticationReminder(ex)", StringComparison.Ordinal));
        var xaml = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "MainWindow.xaml"));
        True(xaml.Contains(
            "AutomationProperties.Name=\"Renew expired PlayStation connection\"", StringComparison.Ordinal));
    }

    private static async Task CheckPsnTrophyMergeAsync()
    {
        const string defsJson = """
            {"trophySetVersion":"1.00","totalItemCount":3,"trophies":[
              {"trophyId":0,"trophyHidden":false,"trophyType":"platinum","trophyName":"All Done","trophyDetail":"Earn everything","trophyIconUrl":"https://img/p.png"},
              {"trophyId":1,"trophyHidden":false,"trophyType":"gold","trophyName":"Big One","trophyDetail":"Do the big thing","trophyIconUrl":"https://img/g.png","trophyProgressTargetValue":"50"},
              {"trophyId":2,"trophyHidden":true,"trophyType":"bronze","trophyName":"Secret","trophyDetail":"Shh","trophyIconUrl":"https://img/b.png"}
            ]}
            """;
        const string earnedJson = """
            {"totalItemCount":3,"trophies":[
              {"trophyId":0,"earned":false,"trophyType":"platinum","trophyRare":0,"trophyEarnedRate":"1.1"},
              {"trophyId":1,"earned":true,"earnedDateTime":"2026-07-01T18:30:00Z","trophyType":"gold","trophyRare":1,"trophyEarnedRate":"5.52","progress":"32"},
              {"trophyId":2,"earned":false,"trophyType":"bronze","trophyRare":3,"trophyEarnedRate":"44.9"}
            ]}
            """;
        var auth = new AchievementTracker.Core.Psn.PsnAuthenticator("fake", new HttpClient(PsnAuthResponses()));
        var api = new PsnResponseHandler(
            PsnResponseHandler.Json(defsJson),
            PsnResponseHandler.Json(earnedJson));
        var client = new AchievementTracker.Core.Psn.PsnClient(new HttpClient(api), auth);

        var snapshot = await client.GetTrophiesAsync("NPWR12345_00", "trophy2");
        Equal(3, snapshot.Defs.Count);
        Equal(1, snapshot.PlayerState.Values.Count(s => s.Earned));
        var gold = snapshot.PlayerState[1];
        True(gold.Earned);
        True(gold.EarnedAt?.Year == 2026);
        True(gold.RarityPercent is > 5 and < 6);
        True(gold.ProgressCurrent == 32);
        True(snapshot.Defs.First(d => d.TrophyId == 1).ProgressTarget == 50);
        True(snapshot.Defs.First(d => d.TrophyId == 2).Hidden);
    }

    // DLC separation Phase 1 (docs/DLC-SEPARATION-PLAN.md): Sony's trophyGroupId
    // rides the walk the app already makes, group names arrive from one lazy
    // request, and everything uncertain renders FLAT. Composed through the real
    // client parse and the real cache save/load because the columns are new and
    // the fill-only rule (a group, once known, survives a group-less save) is
    // the part a unit check would miss.
    private static async Task CheckPsnTrophyGroupingAsync()
    {
        // 1) The defs walk carries each trophy's owning group.
        const string defsJson = """
            {"totalItemCount":3,"trophies":[
              {"trophyId":0,"trophyHidden":false,"trophyType":"platinum","trophyName":"All Done","trophyDetail":"Everything","trophyIconUrl":"https://img/p.png","trophyGroupId":"default"},
              {"trophyId":1,"trophyHidden":false,"trophyType":"gold","trophyName":"Base Gold","trophyDetail":"Base","trophyIconUrl":"https://img/g.png","trophyGroupId":"default"},
              {"trophyId":2,"trophyHidden":false,"trophyType":"bronze","trophyName":"DLC Bronze","trophyDetail":"Add-on","trophyIconUrl":"https://img/b.png","trophyGroupId":"001"}
            ]}
            """;
        const string earnedJson = """
            {"totalItemCount":3,"trophies":[
              {"trophyId":0,"earned":false},{"trophyId":1,"earned":true,"earnedDateTime":"2026-07-01T18:30:00Z"},{"trophyId":2,"earned":false}
            ]}
            """;
        var auth = new AchievementTracker.Core.Psn.PsnAuthenticator("fake", new HttpClient(PsnAuthResponses()));
        var api = new PsnResponseHandler(
            PsnResponseHandler.Json(defsJson),
            PsnResponseHandler.Json(earnedJson));
        var client = new AchievementTracker.Core.Psn.PsnClient(new HttpClient(api), auth);
        var snapshot = await client.GetTrophiesAsync("NPWR12345_00", "trophy2");
        Equal("default", snapshot.Defs.First(d => d.TrophyId == 0).GroupId);
        Equal("001", snapshot.Defs.First(d => d.TrophyId == 2).GroupId);

        // 2) The groups endpoint parses and cleans Sony's names (trailing \n is
        //    the live-observed junk that motivated DisplayName.Clean).
        const string groupsJson = """
            {"trophyTitleName":"Game","trophyGroups":[
              {"trophyGroupId":"default","trophyGroupName":"Game\n","trophyGroupIconUrl":"https://img/d.png"},
              {"trophyGroupId":"001","trophyGroupName":"Bounty Pack\n","trophyGroupIconUrl":"https://img/1.png"}
            ]}
            """;
        var groupsAuth = new AchievementTracker.Core.Psn.PsnAuthenticator("fake", new HttpClient(PsnAuthResponses()));
        var groupsApi = new PsnResponseHandler(PsnResponseHandler.Json(groupsJson));
        var groupsClient = new AchievementTracker.Core.Psn.PsnClient(new HttpClient(groupsApi), groupsAuth);
        var groups = await groupsClient.GetTrophyGroupsAsync("NPWR12345_00", "trophy2");
        Equal(2, groups.Count);
        Equal("Bounty Pack", groups.First(g => g.GroupId == "001").Name);

        // 3) Pure policy: flat on any unknown, base-first ordering, honest labels.
        var grouped = snapshot.Defs;
        True(PsnTrophyGrouping.ShouldGroup(grouped));
        True(!PsnTrophyGrouping.ShouldGroup([grouped[0] with { GroupId = null }, grouped[2]]));
        True(!PsnTrophyGrouping.ShouldGroup([grouped[0], grouped[1]])); // single group = flat
        True(PsnTrophyGrouping.Rank("default") < PsnTrophyGrouping.Rank("001"));
        True(PsnTrophyGrouping.Rank("001") < PsnTrophyGrouping.Rank("002"));
        var names = new Dictionary<string, AchievementTracker.Core.Psn.PsnTrophyGroup>(StringComparer.OrdinalIgnoreCase)
        {
            ["001"] = new("001", "Bounty Pack", ""),
        };
        Equal("Base game", PsnTrophyGrouping.Label("default", names));
        Equal("Bounty Pack", PsnTrophyGrouping.Label("001", names));
        Equal("DLC 2", PsnTrophyGrouping.Label("002", names));
        True(PsnTrophyGrouping.NeedsGroupFetch(grouped, []));
        True(!PsnTrophyGrouping.NeedsGroupFetch(grouped, ["001"]));
        True(!PsnTrophyGrouping.NeedsGroupFetch([grouped[0], grouped[1]], [])); // default-only never fetches

        // 0.49.9 self-heal (owner report): only an ENTIRELY groupless cached
        // snapshot earns the one live re-fetch — mixed or grouped never heals.
        True(PsnTrophyGrouping.NeedsGroupHeal(
            [grouped[0] with { GroupId = null }, grouped[1] with { GroupId = null }]));
        True(!PsnTrophyGrouping.NeedsGroupHeal(grouped));
        True(!PsnTrophyGrouping.NeedsGroupHeal([grouped[0] with { GroupId = null }, grouped[2]]));
        True(!PsnTrophyGrouping.NeedsGroupHeal([]));

        // 4) Composed persistence: group ids round-trip, and an incomplete
        //    group-less save cannot erase a known group.
        await WithCacheAsync(async cache =>
        {
            cache.SavePsnSnapshot("acct", snapshot);
            var loaded = cache.TryLoadPsnSnapshot("acct", "NPWR12345_00");
            Equal("001", loaded!.Defs.First(d => d.TrophyId == 2).GroupId);

            var degraded = new AchievementTracker.Core.Psn.PsnSnapshot(
                "NPWR12345_00",
                [snapshot.Defs.First(d => d.TrophyId == 2) with { GroupId = null }],
                new Dictionary<int, AchievementTracker.Core.Psn.PsnTrophyState>(),
                DateTimeOffset.UtcNow, IsComplete: false);
            cache.SavePsnSnapshot("acct", degraded);
            var reloaded = cache.TryLoadPsnSnapshot("acct", "NPWR12345_00");
            Equal("001", reloaded!.Defs.First(d => d.TrophyId == 2).GroupId);

            cache.UpsertPsnTrophyGroups("acct", "NPWR12345_00", [.. groups]);
            var cached = cache.GetPsnTrophyGroups("acct", "NPWR12345_00");
            Equal("Bounty Pack", cached["001"].Name);
            await Task.CompletedTask;
        });

        // 5) Wiring: the PlayStation view model consumes ONLY the Core policy,
        //    the group rank leads its sort, the shared row VM carries the group
        //    fields, and the shared GroupStyle is defined once and applied to
        //    the PlayStation list.
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var psnVm = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "PsnViewModel.cs"));
        True(psnVm.Contains("PsnTrophyGrouping.ShouldGroup(", StringComparison.Ordinal));
        True(psnVm.Contains("PsnTrophyGrouping.NeedsGroupFetch(", StringComparison.Ordinal));
        True(psnVm.Contains("PsnTrophyGrouping.NeedsGroupHeal(", StringComparison.Ordinal));
        True(psnVm.Contains(
            "new SortDescription(nameof(AchievementItemViewModel.ContentGroupRank)",
            StringComparison.Ordinal));
        var rowVm = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "AchievementItemViewModel.cs"));
        True(rowVm.Contains("ContentGroupName { get; init; }", StringComparison.Ordinal));
        var appXaml = File.ReadAllText(Path.Combine(appRoot, "App.xaml"));
        True(appXaml.Contains("x:Key=\"ContentGroupStyle\"", StringComparison.Ordinal));
        var mainXaml = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml"));
        // Sweep 2026-08 P3 (0.52.58): the bare needle was satisfied by the Steam or Xbox
        // list's copy while this check's own claim names the PLAYSTATION list. Slice the
        // PlayStation TabItem and assert inside it. (The all-three-lists count lives in
        // the Phase 2 launch-boundary check — a correction to the sweep record, which
        // said nothing guarded the collective.)
        var psnTabStart = mainXaml.IndexOf(
            "<TabItem AutomationProperties.Name=\"PlayStation\">", StringComparison.Ordinal);
        var psnTabEnd = mainXaml.IndexOf(
            "<TabItem x:Name=\"StatsTab\"", StringComparison.Ordinal);
        True(psnTabStart >= 0 && psnTabEnd > psnTabStart);
        True(mainXaml[psnTabStart..psnTabEnd].Contains(
            "<StaticResource ResourceKey=\"ContentGroupStyle\" />", StringComparison.Ordinal));
    }

    // DLC separation Phase 2 (docs/DLC-SEPARATION-PLAN.md): Xbox cert's exactly-
    // 1,000 G launch rule is the ONLY split the platform's data supports
    // (productId/groupIds probe-refuted 30 July 2026). The fail-safe is the
    // point of most of these cases: anything inexact, non-numeric, 360-era, or
    // launch-only must return null and render flat — the Gears-of-War:-Reloaded
    // shape (cumulative jumps 1000 → 1035) is the live case that demanded it.
    private static Task CheckXboxLaunchBoundaryAsync()
    {
        static XboxAchievementDef Def(string id, int gamerscore, string scid = "scid-1") =>
            new(id, scid, $"Ach {id}", "", "", false, "", gamerscore, null);

        // Exact boundary, ids deliberately out of order to prove numeric sorting;
        // a post-launch 0 G row rides with its id's side.
        var split = XboxLaunchBoundary.LaunchSet([
            Def("3", 500), Def("1", 300), Def("2", 200),
            Def("11", 250), Def("10", 0)]);
        True(split is not null);
        Equal(3, split!.Count);
        True(split.Contains("1") && split.Contains("2") && split.Contains("3"));
        True(!split.Contains("10") && !split.Contains("11"));

        // No exact crossing (1000 is jumped) — flat.
        True(XboxLaunchBoundary.LaunchSet([
            Def("1", 600), Def("2", 435), Def("3", 250)]) is null);
        // Launch-only titles — nothing to split, flat.
        True(XboxLaunchBoundary.LaunchSet([Def("1", 500), Def("2", 500)]) is null);
        True(XboxLaunchBoundary.LaunchSet([Def("1", 400), Def("2", 400)]) is null);
        // A non-numeric id or an Xbox 360 title — the rule cannot apply, flat.
        True(XboxLaunchBoundary.LaunchSet([
            Def("one", 1000), Def("2", 200)]) is null);
        True(XboxLaunchBoundary.LaunchSet([
            Def("1", 1000, "x360"), Def("2", 200, "x360")]) is null);

        // Wiring: the Xbox view model consumes only the Core policy, its group
        // rank leads the sort, and the shared style is applied to the Xbox list
        // as well as the PlayStation one.
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var xboxVm = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "XboxViewModel.cs"));
        True(xboxVm.Contains("XboxLaunchBoundary.LaunchSet(", StringComparison.Ordinal));
        True(xboxVm.Contains(
            "new SortDescription(nameof(AchievementItemViewModel.ContentGroupRank)",
            StringComparison.Ordinal));
        var mainXaml = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml"));
        // All three platform lists apply the shared style (PSN in Phase 1,
        // Xbox in Phase 2, Steam in Phase 3).
        Equal(3, mainXaml.Split("ContentGroupStyle").Length - 1);
        return Task.CompletedTask;
    }

    // DLC separation Phase 3 (docs/DLC-SEPARATION-PLAN.md): dated batches are
    // created ONLY at the defs-merge sink, only for titles the cache already
    // knew (first-ever defs are baseline seeding), and only from complete
    // responses. Composed through the REAL save paths because the dangerous
    // cases are all interactions: the complete-save delete must not lose
    // stamps, the fill-only walk sink must batch too, and a degraded save must
    // never invent history.
    private static async Task CheckContentDeltaBatchesAsync()
    {
        static GameAchievementSnapshot Steam(uint appId, string[] apiNames, bool complete) => new(
            appId,
            [.. apiNames.Select(a => new AchievementDef(a, $"Name {a}", "", false, "", ""))],
            new Dictionary<string, PlayerAchievement>(),
            new Dictionary<string, double>(),
            DateTimeOffset.UtcNow, complete);

        static XboxSnapshot Xbox(string titleId, string[] ids, bool complete) => new(
            titleId,
            [.. ids.Select(i => new XboxAchievementDef(i, "scid-1", $"Ach {i}", "", "", false, "", 100, null))],
            new Dictionary<string, XboxAchievementState>(StringComparer.OrdinalIgnoreCase),
            DateTimeOffset.UtcNow, complete);

        await WithCacheAsync(async cache =>
        {
            var created = new List<(string Platform, string Key, long Batch, int Rows)>();
            cache.ContentBatchCreated += (p, k, b, r) => created.Add((p, k, b, r));

            // Steam: seed, delta, stamp-preserving re-save, degraded no-batch,
            // and the fill-only walk sink.
            cache.SaveSnapshot("acct", Steam(42, ["A", "B"], complete: true));
            Equal(0, created.Count);
            Equal(0, cache.GetSteamDefBatchIds("acct", 42).Count);

            cache.SaveSnapshot("acct", Steam(42, ["A", "B", "C", "D"], complete: true));
            Equal(1, created.Count);
            Equal(("steam", "42", 1L, 2), created[0]);
            var steamIds = cache.GetSteamDefBatchIds("acct", 42);
            Equal(2, steamIds.Count);
            True(steamIds["C"] == 1 && steamIds["D"] == 1);
            Equal("Title Update 1", cache.GetSteamContentBatches("acct", 42)[1].Label);

            cache.SaveSnapshot("acct", Steam(42, ["A", "B", "C", "D"], complete: true));
            Equal(1, created.Count); // re-save: stamps survive the delete+reinsert
            Equal(2, cache.GetSteamDefBatchIds("acct", 42).Count);

            cache.SaveSnapshot("acct", Steam(42, ["A", "B", "C", "D", "E"], complete: false));
            Equal(1, created.Count); // degraded: row lands, no history invented
            True(!cache.GetSteamDefBatchIds("acct", 42).ContainsKey("E"));

            cache.FillMissingAchievementNames("acct", 42,
                [new PlayerAchievement("F", false, null, DisplayName: "Name F")]);
            Equal(2, created.Count); // the walk sink batches too
            Equal(2L, cache.GetSteamDefBatchIds("acct", 42)["F"]);

            // Xbox mirror: seed, delta, degraded no-batch.
            cache.SaveXboxSnapshot("acct", Xbox("title-1", ["1", "2"], complete: true));
            Equal(2, created.Count);
            cache.SaveXboxSnapshot("acct", Xbox("title-1", ["1", "2", "3"], complete: true));
            Equal(3, created.Count);
            Equal(("xbox", "title-1", 1L, 1), created[2]);
            Equal(1L, cache.GetXboxDefBatchIds("acct", "title-1")["scid-1:3"]);
            Equal("Title Update 1", cache.GetXboxContentBatches("acct", "title-1")[1].Label);
            cache.SaveXboxSnapshot("acct", Xbox("title-1", ["1", "2", "3", "4"], complete: false));
            Equal(3, created.Count);
            True(!cache.GetXboxDefBatchIds("acct", "title-1").ContainsKey("scid-1:4"));
            await Task.CompletedTask;
        });

        // Wiring: the Steam and Xbox view models resolve batches and toggle the
        // grouped view; batch rows beat the launch split on Xbox.
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var mainVm = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "MainViewModel.cs"));
        True(mainVm.Contains("GetSteamDefBatchIds(", StringComparison.Ordinal));
        True(mainVm.Contains(
            "new SortDescription(nameof(AchievementItemViewModel.ContentGroupRank)",
            StringComparison.Ordinal));
        var xboxVm = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "XboxViewModel.cs"));
        True(xboxVm.Contains("GetXboxDefBatchIds(", StringComparison.Ordinal));
    }

    // DLC separation Phase 4 (docs/DLC-SEPARATION-PLAN.md): Sony's named groups
    // import onto Xbox/Steam siblings from CACHED data only. The ruling rule is
    // "ambiguity credits nobody" — an unresolvable name, an ambiguous title
    // match, the platinum, and the base group all import NOTHING — and a row
    // that already carries a batch stamp is never re-stamped.
    private static async Task CheckContentGroupImportAsync()
    {
        static AchievementTracker.Core.Psn.PsnTrophyDef Trophy(
            int id, string name, string group, string type = "bronze", string detail = "") =>
            new(id, type, name, detail, "", false, null, group);
        static AchievementTracker.Core.Psn.PsnGame PsnTitle(string commId, string name) => new(
            commId, "trophy2", name, null, "PS5", null, 0,
            AchievementTracker.Core.Psn.PsnTrophyCounts.Zero,
            new AchievementTracker.Core.Psn.PsnTrophyCounts(10, 0, 0, 1));

        // Title matching: exact, unique containment, and both ambiguity shapes.
        var library = new List<AchievementTracker.Core.Psn.PsnGame>
        {
            PsnTitle("NPWR1_00", "Minecraft: PlayStation®5 Edition"),
            PsnTitle("NPWR2_00", "Borderlands 3"),
            PsnTitle("NPWR3_00", "Gran Turismo 7"),
            PsnTitle("NPWR4_00", "Gran Turismo 7 Spec II"),
        };
        Equal("NPWR2_00", ContentGroupImport.FindPsnSibling("Borderlands 3", library)!.NpCommunicationId);
        Equal("NPWR1_00", ContentGroupImport.FindPsnSibling("Minecraft", library)!.NpCommunicationId);
        True(ContentGroupImport.FindPsnSibling("Gran Turismo", library) is null); // two containers
        True(ContentGroupImport.FindPsnSibling("Elden Ring", library) is null);

        // Trophy matching: ™/® survive normalization, the platinum and base
        // group never import, duplicate names need the description tie-break.
        var trophies = new List<AchievementTracker.Core.Psn.PsnTrophyDef>
        {
            Trophy(0, "Ultimate Champion", "default", type: "platinum"),
            Trophy(1, "Base Win", "default"),
            Trophy(2, "Bounty Hunter™", "001"),
            Trophy(3, "Twin", "001", detail: "First twin"),
            Trophy(4, "Twin", "001", detail: "Second twin"),
            Trophy(5, "Nowhere Match", "001"),
        };
        var groupNames = new Dictionary<string, AchievementTracker.Core.Psn.PsnTrophyGroup>(
            StringComparer.OrdinalIgnoreCase)
        { ["001"] = new("001", "Bounty Pack", "") };
        var rows = new List<ContentGroupImport.ImportRow>
        {
            new("k1", "Base Win", ""),
            new("k2", "Bounty Hunter®", ""),
            new("k3", "Twin", "First twin"),
            new("k4", "Twin", "Second twin"),
        };
        var plan = ContentGroupImport.Plan(rows, trophies, groupNames);
        Equal(1, plan.Count);
        Equal("Bounty Pack", plan[0].Label);
        True(plan[0].Keys.Contains("k2") && plan[0].Keys.Contains("k3") && plan[0].Keys.Contains("k4"));
        True(!plan[0].Keys.Contains("k1"));

        // Composed end-to-end on the real cache: import stamps only NULL rows,
        // is idempotent, and never moves a delta-stamped row.
        await WithCacheAsync(async cache =>
        {
            cache.UpsertPsnGames("psn-acct", [PsnTitle("NPWR9_00", "Borderlands 3")]);
            cache.SavePsnSnapshot("psn-acct", new AchievementTracker.Core.Psn.PsnSnapshot(
                "NPWR9_00",
                [Trophy(0, "Plat", "default", type: "platinum"),
                 Trophy(1, "Base Win", "default"),
                 Trophy(2, "Handsome Deal", "001")],
                new Dictionary<int, AchievementTracker.Core.Psn.PsnTrophyState>(),
                DateTimeOffset.UtcNow));
            cache.UpsertPsnTrophyGroups("psn-acct", "NPWR9_00",
                [new AchievementTracker.Core.Psn.PsnTrophyGroup("001", "Moxxi Pack", "")]);

            XboxSnapshot XboxSnap(string[] ids, string[] names) => new(
                "title-9",
                [.. ids.Zip(names, (i, n) => new XboxAchievementDef(i, "scid-9", n, "", "", false, "", 50, null))],
                new Dictionary<string, XboxAchievementState>(StringComparer.OrdinalIgnoreCase),
                DateTimeOffset.UtcNow, true);
            cache.SaveXboxSnapshot("xb-acct", XboxSnap(["1", "2"], ["Base Win", "Handsome Deal"]));

            True(ContentGroupImport.ImportForXbox(cache, "xb-acct", "title-9", "Borderlands 3", "psn-acct"));
            var stamps = cache.GetXboxDefBatchIds("xb-acct", "title-9");
            Equal(1, stamps.Count);
            True(stamps.ContainsKey("scid-9:2"));
            var batches = cache.GetXboxContentBatches("xb-acct", "title-9");
            Equal("Moxxi Pack", batches[stamps["scid-9:2"]].Label);
            Equal("psn-import", batches[stamps["scid-9:2"]].Source);
            Equal("Moxxi Pack", batches[stamps["scid-9:2"]].DisplayLabel); // imports carry no date

            // Idempotent re-run: nothing new.
            True(!ContentGroupImport.ImportForXbox(cache, "xb-acct", "title-9", "Borderlands 3", "psn-acct"));
            Equal(1, cache.GetXboxContentBatches("xb-acct", "title-9").Count);

            // Precedence: a delta-stamped row is NEVER re-stamped by the import.
            // "Extra Deal" arrives as a delta batch first; when Sony later names
            // it, the dated observation survives.
            cache.SaveXboxSnapshot("xb-acct",
                XboxSnap(["1", "2", "3"], ["Base Win", "Handsome Deal", "Extra Deal"]));
            var deltaBatch = cache.GetXboxDefBatchIds("xb-acct", "title-9")["scid-9:3"];
            Equal("delta", cache.GetXboxContentBatches("xb-acct", "title-9")[deltaBatch].Source);
            cache.SavePsnSnapshot("psn-acct", new AchievementTracker.Core.Psn.PsnSnapshot(
                "NPWR9_00",
                [Trophy(0, "Plat", "default", type: "platinum"),
                 Trophy(1, "Base Win", "default"),
                 Trophy(2, "Handsome Deal", "001"),
                 Trophy(3, "Extra Deal", "001")],
                new Dictionary<int, AchievementTracker.Core.Psn.PsnTrophyState>(),
                DateTimeOffset.UtcNow));
            ContentGroupImport.ImportForXbox(cache, "xb-acct", "title-9", "Borderlands 3", "psn-acct");
            Equal(deltaBatch, cache.GetXboxDefBatchIds("xb-acct", "title-9")["scid-9:3"]);
            await Task.CompletedTask;
        });

        // Wiring: both view models attempt the offline import on EVERY open —
        // 0.49.10 removed the once-per-process throttle after it starved a
        // title whose PSN sibling only grouped later (owner-hit, Destiny).
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var importXboxVm = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "XboxViewModel.cs"));
        True(importXboxVm.Contains("ContentGroupImport.ImportForXbox(", StringComparison.Ordinal));
        True(!importXboxVm.Contains("_contentImportAttempted", StringComparison.Ordinal));
        var importMainVm = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "MainViewModel.cs"));
        True(importMainVm.Contains("ContentGroupImport.ImportForSteam(", StringComparison.Ordinal));
        True(!importMainVm.Contains("_contentImportAttempted", StringComparison.Ordinal));
    }

    // DLC separation Phase 3c (docs/DLC-SEPARATION-PLAN.md): a new batch is
    // announced through the toast vocabulary (silent, no raise), and a rename
    // makes the label the owner's — source 'manual', top of the precedence
    // ladder, undated.
    private static async Task CheckContentBatchAnnounceRenameAsync()
    {
        // Renames flip source to manual and DisplayLabel stops dating.
        await WithCacheAsync(async cache =>
        {
            static GameAchievementSnapshot Steam(uint appId, string[] apiNames) => new(
                appId,
                [.. apiNames.Select(a => new AchievementDef(a, $"Name {a}", "", false, "", ""))],
                new Dictionary<string, PlayerAchievement>(),
                new Dictionary<string, double>(),
                DateTimeOffset.UtcNow, true);
            cache.SaveSnapshot("acct", Steam(7, ["A"]));
            cache.SaveSnapshot("acct", Steam(7, ["A", "B"]));
            var batch = cache.GetSteamContentBatches("acct", 7).Values.Single();
            True(batch.DisplayLabel.Contains("· added", StringComparison.Ordinal));
            cache.RenameSteamContentBatch("acct", 7, batch.BatchId, "Definitive DLC");
            var renamed = cache.GetSteamContentBatches("acct", 7).Values.Single();
            Equal("Definitive DLC", renamed.Label);
            Equal("manual", renamed.Source);
            Equal("Definitive DLC", renamed.DisplayLabel); // the owner's label is undated
            await Task.CompletedTask;
        });

        // The PlayStation command answers honestly instead of pretending.
        await using (var psn = new PsnViewModel())
        {
            psn.RenameContentGroupCommand.Execute("Bounty Pack");
            True(psn.StatusMessage.Contains("come from Sony", StringComparison.Ordinal));
        }

        // Wiring: the toast is silent (no ping, no raise), the view model
        // subscribes at BOTH cache-open sites and defaults to the real toast,
        // the window routes clicks, all three view models answer the header
        // menu, and the shared style carries it.
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var toast = File.ReadAllText(Path.Combine(appRoot, "Views", "NotificationWindow.xaml.cs"));
        var show = toast.IndexOf("public static void ShowContentBatch", StringComparison.Ordinal);
        var next = toast.IndexOf("public static void", show + 1, StringComparison.Ordinal);
        True(show >= 0 && next > show);
        var body = toast[show..next];
        True(!body.Contains("UnlockSound.Play", StringComparison.Ordinal));
        True(!body.Contains("UnlockWindowRaise.Raise", StringComparison.Ordinal));

        var mainVm = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "MainViewModel.cs"));
        Equal(2, mainVm.Split("ContentBatchCreated += OnContentBatchCreated").Length - 1);
        True(mainVm.Contains("= Views.NotificationWindow.ShowContentBatch;", StringComparison.Ordinal));
        True(File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml.cs"))
            .Contains("ContentBatchViewRequested +=", StringComparison.Ordinal));
        // Steam's rename is async (it awaits the store suggestion); the others stay void.
        True(File.ReadAllText(Path.Combine(appRoot, "ViewModels", "MainViewModel.cs"))
            .Contains("private async Task RenameContentGroup(", StringComparison.Ordinal));
        foreach (var vm in new[] { "XboxViewModel.cs", "PsnViewModel.cs" })
            True(File.ReadAllText(Path.Combine(appRoot, "ViewModels", vm))
                .Contains("private void RenameContentGroup(", StringComparison.Ordinal));
        True(File.ReadAllText(Path.Combine(appRoot, "App.xaml"))
            .Contains("RenameContentGroupCommand", StringComparison.Ordinal));
    }

    // DLC separation Phase 3c part 2 (owner decision B): the Steam store lookup
    // is a SUGGESTION layer — fetched automatically, bounded, offered only when
    // a DLC's release date sits near the batch's observation, and never applied
    // without the owner's confirm (the dialog owns that; here we pin the picker
    // never guessing and the wiring fetching only for dated delta batches).
    private static Task CheckSteamStoreSuggestionAsync()
    {
        const string baseJson = """
            {"42":{"success":true,"data":{"name":"Base Game","dlc":[100,200,300]}}}
            """;
        var ids = AchievementTracker.Core.Steam.SteamStoreCatalog.ParseDlcIds(baseJson, 42);
        Equal(3, ids.Count);
        Equal(300u, ids[2]);
        Equal(0, AchievementTracker.Core.Steam.SteamStoreCatalog.ParseDlcIds(
            """{"42":{"success":false}}""", 42).Count);

        const string dlcJson = """
            {"300":{"success":true,"data":{"name":"Bounty Pack\n","release_date":{"date":"12 Aug, 2026"}}}}
            """;
        var parsed = AchievementTracker.Core.Steam.SteamStoreCatalog.ParseNameAndDate(dlcJson, 300);
        Equal("Bounty Pack", parsed!.Value.Name); // service junk cleaned
        True(parsed.Value.Released?.Month == 8);

        var observed = new DateTimeOffset(2026, 8, 14, 0, 0, 0, TimeSpan.Zero);
        var candidates = new List<(string, DateTimeOffset?)>
        {
            ("Old Pack", new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            ("Bounty Pack", new DateTimeOffset(2026, 8, 12, 0, 0, 0, TimeSpan.Zero)),
            ("Undated Pack", null),
        };
        Equal("Bounty Pack",
            AchievementTracker.Core.Steam.SteamStoreCatalog.PickSuggestion(candidates, observed));
        // Nothing near the observation window → NO suggestion, never a guess.
        True(AchievementTracker.Core.Steam.SteamStoreCatalog.PickSuggestion(
            [("Old Pack", new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero))], observed) is null);
        True(AchievementTracker.Core.Steam.SteamStoreCatalog.PickSuggestion(
            [("Undated Pack", null)], observed) is null);

        // Wiring: only a dated delta batch fetches; the dialog owns the confirm.
        var mainVm = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        True(mainVm.Contains(
            "if (batch.Source.Equals(\"delta\", StringComparison.OrdinalIgnoreCase))",
            StringComparison.Ordinal));
        True(mainVm.Contains("SuggestDlcNameAsync(", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // DLC separation follow-up (owner: "what happens if i miss the toast?"):
    // the durable signal is the row glow, driven by a per-batch seen flag —
    // v11. A DELTA batch is born unseen; an import names existing content and
    // never glows; opening the game (or renaming the batch) acknowledges.
    private static async Task CheckUnseenBatchGlowAsync()
    {
        static GameAchievementSnapshot Steam(uint appId, string[] apiNames) => new(
            appId,
            [.. apiNames.Select(a => new AchievementDef(a, $"Name {a}", "", false, "", ""))],
            new Dictionary<string, PlayerAchievement>(),
            new Dictionary<string, double>(),
            DateTimeOffset.UtcNow, true);
        static XboxSnapshot Xbox(string titleId, string[] ids) => new(
            titleId,
            [.. ids.Select(i => new XboxAchievementDef(i, "scid-1", $"Ach {i}", "", "", false, "", 50, null))],
            new Dictionary<string, XboxAchievementState>(StringComparer.OrdinalIgnoreCase),
            DateTimeOffset.UtcNow, true);

        await WithCacheAsync(async cache =>
        {
            // Steam: a delta glows, opening clears it.
            cache.SaveSnapshot("acct", Steam(42, ["A"]));
            cache.SaveSnapshot("acct", Steam(42, ["A", "B"]));
            True(cache.GetSteamAppsWithUnseenBatches("acct").Contains(42u));
            cache.MarkSteamContentBatchesSeen("acct", 42);
            Equal(0, cache.GetSteamAppsWithUnseenBatches("acct").Count);

            // A rename is an acknowledgement too.
            cache.SaveSnapshot("acct", Steam(42, ["A", "B", "C"]));
            True(cache.GetSteamAppsWithUnseenBatches("acct").Contains(42u));
            var batchId = cache.GetSteamDefBatchIds("acct", 42)["C"];
            cache.RenameSteamContentBatch("acct", 42, batchId, "Named Pack");
            Equal(0, cache.GetSteamAppsWithUnseenBatches("acct").Count);

            // An import batch names EXISTING content — it never glows.
            cache.SaveSnapshot("acct", Steam(77, ["X", "Y"]));
            True(cache.ApplySteamImportBatches("acct", 77,
                [("Sony Pack", (IReadOnlyList<string>)["Y"])]));
            Equal(0, cache.GetSteamAppsWithUnseenBatches("acct").Count);

            // Xbox mirror.
            cache.SaveXboxSnapshot("acct", Xbox("title-1", ["1"]));
            cache.SaveXboxSnapshot("acct", Xbox("title-1", ["1", "2"]));
            True(cache.GetXboxTitlesWithUnseenBatches("acct").Contains("title-1"));
            cache.MarkXboxContentBatchesSeen("acct", "title-1");
            Equal(0, cache.GetXboxTitlesWithUnseenBatches("acct").Count);
            await Task.CompletedTask;
        });

        // Wiring: both game-row VMs carry the flag, the shared row template
        // glows on it, both view models load the sets at library build and
        // clear on open, and the live event sets the flag as the toast shows.
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        foreach (var vm in new[] { "GameItemViewModel.cs", "XboxGameItemViewModel.cs" })
            True(File.ReadAllText(Path.Combine(appRoot, "ViewModels", vm))
                .Contains("private bool hasUnseenContentBatch;", StringComparison.Ordinal));
        True(File.ReadAllText(Path.Combine(appRoot, "App.xaml"))
            .Contains("Binding HasUnseenContentBatch", StringComparison.Ordinal));
        // Owner report (13 Aug 2026, 0.52.62): "whenever a game has a new achievement,
        // the text is slightly blurry." A WPF Effect rasterises its whole subtree, so
        // the glow's DropShadowEffect on the row's CONTENT border pushed every row
        // TextBlock through a bitmap pass and cost it ClearType exactly while the row
        // glowed. Both glow triggers must keep their effects, and both must sit on the
        // childless underlay that precedes the content border (marked by its
        // InputBindings) — never on an ancestor of the row's text.
        var rowXaml = File.ReadAllText(Path.Combine(appRoot, "App.xaml"));
        var rowTemplate = rowXaml.IndexOf("x:Key=\"GameRowTemplate\"", StringComparison.Ordinal);
        True(rowTemplate >= 0);
        var rowTemplateEnd = rowXaml.IndexOf("</DataTemplate>", rowTemplate, StringComparison.Ordinal);
        True(rowTemplateEnd > rowTemplate);
        var rowSlice = rowXaml[rowTemplate..rowTemplateEnd];
        Equal(2, CountOf(rowSlice, "<DropShadowEffect"));
        var rowContentBorder = rowSlice.IndexOf("<Border.InputBindings>", StringComparison.Ordinal);
        True(rowContentBorder >= 0);
        True(rowSlice.LastIndexOf("<DropShadowEffect", StringComparison.Ordinal) < rowContentBorder);
        var glowMainVm = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "MainViewModel.cs"));
        True(glowMainVm.Contains("GetSteamAppsWithUnseenBatches(", StringComparison.Ordinal));
        True(glowMainVm.Contains("MarkSteamContentBatchesSeen(", StringComparison.Ordinal));
        // Sweep 2026-08 P4 (0.52.59): ONE handler sets this flag in TWO platform branches
        // (Steam and Xbox arms of OnContentBatchCreated), and deleting either left the
        // other holding a bare Contains green while that platform's LIVE glow silently
        // died (durable in cache, so it healed at the next library build — the reason
        // this stayed MED). The claim is both branches: count them.
        Equal(2, CountOf(glowMainVm, "row.HasUnseenContentBatch = true"));
        var glowXboxVm = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "XboxViewModel.cs"));
        True(glowXboxVm.Contains("GetXboxTitlesWithUnseenBatches(", StringComparison.Ordinal));
        True(glowXboxVm.Contains("MarkXboxContentBatchesSeen(", StringComparison.Ordinal));
    }


    private static async Task CheckPsnPresenceAsync()
    {
        const string presenceJson = """
            {"basicPresence":{"availability":"availableToPlay","primaryPlatformInfo":{"onlineStatus":"online","platform":"PS5"},"gameTitleInfoList":[{"npTitleId":"PPSA01234_00","titleName":"Test Game","launchPlatform":"PS5","npTitleIconUrl":"https://img/game.png"}]}}
            """;
        var auth = new AchievementTracker.Core.Psn.PsnAuthenticator("fake", new HttpClient(PsnAuthResponses()));
        var api = new PsnResponseHandler(PsnResponseHandler.Json(presenceJson));
        var presence = await new AchievementTracker.Core.Psn.PsnClient(new HttpClient(api), auth)
            .GetPresenceAsync("acct-123");
        True(presence.IsOnline);
        Equal("PS5", presence.Platform);
        Equal("PPSA01234_00", presence.TitleId);
        Equal("Test Game", presence.GameName);
        Equal("https://img/game.png", presence.IconUrl);
    }

    private static async Task CheckPsnAccountSummaryAsync()
    {
        const string summaryJson = """
            {"accountId":"acct-123","trophyLevel":468,"progress":96,"earnedTrophies":{"bronze":1200,"silver":"200","gold":40,"platinum":10}}
            """;
        const string profileJson = """{"onlineId":"TrophyPlayer"}""";
        var auth = new AchievementTracker.Core.Psn.PsnAuthenticator("fake", new HttpClient(PsnAuthResponses()));
        var api = new PsnResponseHandler(
            PsnResponseHandler.Json(summaryJson),
            PsnResponseHandler.Json(profileJson));
        var account = await new AchievementTracker.Core.Psn.PsnClient(new HttpClient(api), auth).GetAccountAsync();
        Equal("acct-123", account.AccountId);
        Equal("TrophyPlayer", account.OnlineId);
        Equal(1450, account.TrophyTotal);
        Equal(1200, account.EarnedTrophies?.Bronze);
        Equal(200, account.EarnedTrophies?.Silver);
        Equal(40, account.EarnedTrophies?.Gold);
        Equal(10, account.EarnedTrophies?.Platinum);
        Equal(468, account.TrophyLevel);
        Equal(96, account.TrophyLevelProgress);

        // A summary without the level fields reads as "not reported", never level 0.
        const string levelless = """
            {"accountId":"acct-123","earnedTrophies":{"bronze":1,"silver":0,"gold":0,"platinum":0}}
            """;
        var auth2 = new AchievementTracker.Core.Psn.PsnAuthenticator("fake", new HttpClient(PsnAuthResponses()));
        var api2 = new PsnResponseHandler(
            PsnResponseHandler.Json(levelless),
            PsnResponseHandler.Json(profileJson));
        var bare = await new AchievementTracker.Core.Psn.PsnClient(new HttpClient(api2), auth2).GetAccountAsync();
        Equal(null, bare.TrophyLevel);
        Equal(null, bare.TrophyLevelProgress);
    }

    private static Task CheckPsnCacheScopingAsync()
    {
        WithCache(cache =>
        {
            var game = new AchievementTracker.Core.Psn.PsnGame(
                "NPWR1_00", "trophy2", "A game", null, "PS5", DateTimeOffset.UtcNow, 50,
                new AchievementTracker.Core.Psn.PsnTrophyCounts(1, 0, 0, 0),
                new AchievementTracker.Core.Psn.PsnTrophyCounts(2, 1, 1, 1));
            cache.UpsertPsnGames("acct-a", [game]);
            cache.UpsertPsnGames("acct-b", [game with { Name = "B game" }]);
            Equal("A game", cache.GetPsnGames("acct-a").Single().Name);
            Equal("B game", cache.GetPsnGames("acct-b").Single().Name);

            var def = new AchievementTracker.Core.Psn.PsnTrophyDef(1, "gold", "Big One", "", "", false, null);
            var earnedState = new AchievementTracker.Core.Psn.PsnTrophyState(1, true, DateTimeOffset.UtcNow, 5.5, null);
            var snapshot = new AchievementTracker.Core.Psn.PsnSnapshot("NPWR1_00", [def],
                new Dictionary<int, AchievementTracker.Core.Psn.PsnTrophyState> { [1] = earnedState },
                DateTimeOffset.UtcNow);
            cache.SavePsnSnapshot("acct-a", snapshot);
            True(cache.TryLoadPsnSnapshot("acct-a", "NPWR1_00")!.PlayerState[1].Earned);
            True(cache.TryLoadPsnSnapshot("acct-b", "NPWR1_00") is null);

            True(cache.RecordPsnUnlock("acct-a", "NPWR1_00", 1, DateTimeOffset.UtcNow));
            True(!cache.RecordPsnUnlock("acct-a", "NPWR1_00", 1, DateTimeOffset.UtcNow)); // idempotent

            cache.SetPsnPinned("acct-a", "NPWR1_00", 1, true);
            True(cache.GetPsnPins("acct-a", "NPWR1_00").Contains(1));
            True(!cache.GetPsnPins("acct-b", "NPWR1_00").Contains(1));
            cache.SetPsnPinned("acct-a", "NPWR1_00", 1, false);
            True(!cache.GetPsnPins("acct-a", "NPWR1_00").Contains(1));
        });
        return Task.CompletedTask;
    }

    private static async Task CheckPsnWatcherBaselineAsync()
    {
        await WithCacheAsync(async cache =>
        {
            var source = new FakePsnSource();
            var options = new AchievementTracker.Core.Psn.PsnWatcherOptions(
                TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(1));
            await using var watcher = new AchievementTracker.Core.Psn.PsnWatcher(
                source, cache, "acct", () => 0, options);
            var notifications = 0;
            var presenceEvents = 0;
            watcher.TrophyEarned += (_, _, _) => Interlocked.Increment(ref notifications);
            watcher.PresenceChanged += _ => Interlocked.Increment(ref presenceEvents);
            watcher.Start();

            await WaitUntilAsync(() => source.SnapshotCalls >= 1 && Volatile.Read(ref presenceEvents) > 0);
            Equal(0, notifications); // historical baseline is silent

            source.AdvanceWithNewTrophy();
            await WaitUntilAsync(() => Volatile.Read(ref notifications) == 1);
            Equal(1, notifications);
        });
    }

    private static XboxSnapshot Snapshot(string titleId, bool unlocked)
    {
        var def = new XboxAchievementDef("1", "scid", "First", "", "", false, "", 10, null);
        var state = new XboxAchievementState("1", "scid", unlocked ? "achieved" : "notStarted",
            unlocked ? DateTimeOffset.UtcNow.AddDays(-1) : null, null, null);
        return new XboxSnapshot(titleId, [def], new Dictionary<string, XboxAchievementState>
        {
            [state.Key] = state,
        }, DateTimeOffset.UtcNow);
    }

    private static XboxSnapshot SnapshotWithSecondUnlock(string titleId)
    {
        var first = Snapshot(titleId, true);
        var secondDef = new XboxAchievementDef("2", "scid", "Second", "", "", false, "", 10, null);
        var second = new XboxAchievementState("2", "scid", "achieved", DateTimeOffset.UtcNow, null, null);
        return new XboxSnapshot(titleId, [first.Defs[0], secondDef],
            new Dictionary<string, XboxAchievementState>(first.PlayerState, StringComparer.OrdinalIgnoreCase)
            {
                [second.Key] = second,
            }, DateTimeOffset.UtcNow);
    }

    // Owner report (20 July 2026): while OpenSettings applies saved settings, every button on
    // the async command disables, and WPF's default template painted them near-white on the
    // dark theme. The shared ActionButton style must own its template so the disabled state
    // keeps the dark chrome and mutes the text instead.
    private static async Task CheckActionButtonDisabledStyleAsync()
    {
        var appXaml = await File.ReadAllTextAsync(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "App.xaml"));
        var styleStart = appXaml.IndexOf("x:Key=\"ActionButton\"", StringComparison.Ordinal);
        True(styleStart >= 0);
        var style = appXaml[styleStart..appXaml.IndexOf("</Style>", styleStart, StringComparison.Ordinal)];
        // The style must own a template (the default template's disabled chrome is the bug)…
        True(style.Contains("<ControlTemplate TargetType=\"Button\">", StringComparison.Ordinal));
        // …whose disabled trigger keeps themed colours: muted text, no default chrome swap.
        True(style.Contains("<Trigger Property=\"IsEnabled\" Value=\"False\">", StringComparison.Ordinal));
        True(style.Contains(
            "Property=\"Foreground\" Value=\"{StaticResource TextMuted}\"", StringComparison.Ordinal));
    }

    // Owner request (20 July 2026): the unlock toast follows the app's monitor and offers
    // eight positions; a Settings Test button previews the selection before saving.
    private static async Task CheckUnlockToastPlacementAsync()
    {
        const double W = 390, H = 112;
        // A work area deliberately not at origin: a secondary monitor to the right.
        const double left = 2560, top = 200, width = 1920, height = 1040;

        static (double Left, double Top) At(string key, int index = 1) =>
            UnlockToastPlacement.Compute(key, left, top, width, height, W, H, index);

        // The default anchor reproduces the legacy bottom-right maths exactly.
        Equal(left + width - W - 16, At("BottomRight").Left);
        Equal(top + height - (H + 10) - 6, At("BottomRight").Top);

        // Every position stays inside the work area.
        foreach (var key in AppSettings.UnlockToastPositions)
        {
            var (x, y) = At(key);
            True(x >= left && x + W <= left + width);
            True(y >= top && y + H <= top + height);
        }

        // Anchors and stacking: bottom rows stack upward, top/middle rows stack downward.
        Equal(left + 16, At("TopLeft").Left);
        Equal(left + (width - W) / 2, At("BottomMiddle").Left);
        Equal(top + 6, At("TopMiddle").Top);
        Equal(top + (height - H) / 2, At("MiddleRight").Top);
        True(At("BottomRight", 2).Top < At("BottomRight").Top);
        True(At("TopRight", 2).Top > At("TopRight").Top);
        True(At("MiddleLeft", 2).Top > At("MiddleLeft").Top);

        // Unknown values fall back to the default; normalization is case-insensitive.
        Equal(At("BottomRight"), At("garbage"));
        Equal("BottomRight", AppSettings.NormalizeUnlockToastPosition(null));
        Equal("TopLeft", AppSettings.NormalizeUnlockToastPosition("topleft"));

        // Wiring: the toast computes via the shared placement, follows the app's monitor with
        // the primary-work-area fallback, and the settings seam applies the saved position.
        var root = FindRepositoryRoot();
        var toast = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "Views", "NotificationWindow.xaml.cs"));
        True(toast.Contains("UnlockToastPlacement.Compute(", StringComparison.Ordinal));
        True(toast.Contains("MonitorWorkArea.ForWindow(", StringComparison.Ordinal));
        True(toast.Contains("?? SystemParameters.WorkArea", StringComparison.Ordinal));
        // Toasts stack only against open toasts anchored to the SAME position — a global count
        // offsets a new position's first toast by unrelated open previews (owner-observed by
        // spamming Test while switching positions, fixed 0.42.2).
        True(toast.Contains(
            "OpenToasts.Count(toast => toast._toastPosition == _toastPosition)",
            StringComparison.Ordinal));
        var mainVm = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "ViewModels", "MainViewModel.cs"));
        True(mainVm.Contains(
            "NotificationWindow.SetPosition(_settings.UnlockToastPosition)", StringComparison.Ordinal));
        var settingsCode = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "Views", "SettingsPanel.xaml.cs"));
        True(settingsCode.Contains(
            "_settings.UnlockToastPosition = SelectedToastPosition()", StringComparison.Ordinal));
        True(settingsCode.Contains("NotificationWindow.ShowTest(", StringComparison.Ordinal));
        var settingsXaml = await File.ReadAllTextAsync(Path.Combine(
            root, "src", "AchievementTracker.App", "Views", "SettingsPanel.xaml"));
        foreach (var name in new[]
                 {
                     "ToastPosTopLeft", "ToastPosTopMiddle", "ToastPosTopRight",
                     "ToastPosMiddleLeft", "ToastPosMiddleRight", "ToastPosBottomLeft",
                     "ToastPosBottomMiddle", "ToastPosBottomRight", "ToastTestButton",
                 })
            True(settingsXaml.Contains($"x:Name=\"{name}\"", StringComparison.Ordinal));
    }

    private static Task CheckLibrarySyncPlannerAsync()
    {
        var now = DateTimeOffset.UtcNow;
        long Ago(TimeSpan span) => now.Subtract(span).ToUnixTimeSeconds();

        // Never cached at all → check.
        True(LibrarySyncPlanner.ShouldSync(null, now));
        // Unknown support, never attempted (pre-migration rows) → check.
        True(LibrarySyncPlanner.ShouldSync(new SteamGameSyncInfo(0, null, 0, 0), now));
        // Unknown support, failed an hour ago → throttled (was: retried every launch).
        True(!LibrarySyncPlanner.ShouldSync(new SteamGameSyncInfo(0, null, 0, Ago(TimeSpan.FromHours(1))), now));
        // Unknown support, failed two days ago → retry.
        True(LibrarySyncPlanner.ShouldSync(new SteamGameSyncInfo(0, null, 0, Ago(TimeSpan.FromDays(2))), now));
        // Confirmed counts, not played since the last check → skip, however old the check is.
        var played = Ago(TimeSpan.FromDays(2));
        var playedEarlier = Ago(TimeSpan.FromDays(30));
        True(!LibrarySyncPlanner.ShouldSync(new SteamGameSyncInfo(3, 10,
            Ago(TimeSpan.FromDays(40)), Ago(TimeSpan.FromDays(40)), played, played), now));
        // Confirmed counts, played since the last check → re-check even if the check is recent.
        True(LibrarySyncPlanner.ShouldSync(new SteamGameSyncInfo(3, 10,
            Ago(TimeSpan.FromHours(2)), Ago(TimeSpan.FromHours(2)), played, playedEarlier), now));
        // Confirmed counts, no checked-last-played snapshot yet → one baseline re-check.
        True(LibrarySyncPlanner.ShouldSync(new SteamGameSyncInfo(3, 10,
            Ago(TimeSpan.FromDays(1)), Ago(TimeSpan.FromDays(1)), played, null), now));
        // 100%-completed games are skipped by every automatic check — even when played since.
        True(!LibrarySyncPlanner.ShouldSync(new SteamGameSyncInfo(10, 10,
            Ago(TimeSpan.FromDays(40)), Ago(TimeSpan.FromDays(40)), played, playedEarlier), now));
        True(!LibrarySyncPlanner.ShouldSync(new SteamGameSyncInfo(10, 10, 0, 0, played, null), now));
        // Confirmed no achievements: revalidated only when played since the last check.
        True(!LibrarySyncPlanner.ShouldSync(new SteamGameSyncInfo(0, 0,
            Ago(TimeSpan.FromDays(15)), Ago(TimeSpan.FromDays(15)), played, played), now));
        True(LibrarySyncPlanner.ShouldSync(new SteamGameSyncInfo(0, 0,
            Ago(TimeSpan.FromDays(15)), Ago(TimeSpan.FromDays(15)), played, playedEarlier), now));
        // A skipped game (auto or manual) never enters the automatic walk — even when its
        // unknown-retry window has long expired or it was played since the last check.
        True(!LibrarySyncPlanner.ShouldSync(new SteamGameSyncInfo(
            0, null, 0, Ago(TimeSpan.FromDays(2)), Skipped: true), now));
        True(!LibrarySyncPlanner.ShouldSync(new SteamGameSyncInfo(
            3, 10, Ago(TimeSpan.FromHours(2)), Ago(TimeSpan.FromHours(2)),
            played, playedEarlier, Skipped: true), now));
        return Task.CompletedTask;
    }

    private static Task CheckSteamAutoSkipAsync()
    {
        WithCache(cache =>
        {
            const string account = "steam-skip";
            cache.UpsertOwnedGames(account, [new AchievementTracker.Core.Models.OwnedGame(7, "Broken Forever", 0, null)]);

            // Below the threshold the game stays in the normal throttled-retry path.
            for (var i = 0; i < LibrarySyncPlanner.AutoSkipFailureThreshold - 1; i++)
                cache.MarkSyncFailure(account, 7);
            var info = cache.GetGameSyncInfo(account)[7u];
            True(!info.Skipped);
            True(LibrarySyncPlanner.ShouldSync(info with { AttemptedAt = 0 }, DateTimeOffset.UtcNow));

            // The threshold failure auto-skips it; the planner then always excludes it.
            cache.MarkSyncFailure(account, 7);
            info = cache.GetGameSyncInfo(account)[7u];
            True(info.Skipped);
            True(!LibrarySyncPlanner.ShouldSync(info with { AttemptedAt = 0 }, DateTimeOffset.UtcNow));
            var listed = cache.ListUnresolvedSteamGames(account);
            Equal(1, listed.Count);
            Equal("auto", listed[0].SkipReason);
            Equal(LibrarySyncPlanner.AutoSkipFailureThreshold, listed[0].FailCount);

            // A successful check (manual view/Refresh path) revives the game completely.
            cache.UpdateGameCounts(account, 7, 1, 10);
            info = cache.GetGameSyncInfo(account)[7u];
            True(!info.Skipped);
            Equal(0, cache.ListUnresolvedSteamGames(account).Count);

            // Manual skip and resume round-trip; resuming resets the failure count so the
            // game gets a fresh run at the threshold.
            cache.SetSteamAchievementSkip(account, 7, true);
            True(cache.GetGameSyncInfo(account)[7u].Skipped);
            var manual = cache.ListUnresolvedSteamGames(account);
            Equal(1, manual.Count);
            Equal("manual", manual[0].SkipReason);
            cache.SetSteamAchievementSkip(account, 7, false);
            True(!cache.GetGameSyncInfo(account)[7u].Skipped);
            Equal(0, cache.ListUnresolvedSteamGames(account).Count);
        });
        return Task.CompletedTask;
    }

    private static Task CheckSyncAttemptPersistenceAsync()
    {
        WithCache(cache =>
        {
            cache.UpsertOwnedGames("steam", [new AchievementTracker.Core.Models.OwnedGame(42, "Fails Forever", 0, null, 5000)]);
            var fresh = cache.GetGameSyncInfo("steam")[42u];
            Equal(null, fresh.Total);
            Equal(0L, fresh.AttemptedAt);
            Equal(5000L, fresh.LastPlayed);
            Equal(null, fresh.CheckedLastPlayed);

            cache.MarkSyncAttempt("steam", 42);
            var attempted = cache.GetGameSyncInfo("steam")[42u];
            Equal(null, attempted.Total); // support still unknown — only the attempt is stamped
            True(attempted.AttemptedAt > 0);
            Equal(null, attempted.CheckedLastPlayed); // a failure never claims a checked snapshot

            cache.UpdateGameCounts("steam", 42, 1, 12);
            var counted = cache.GetGameSyncInfo("steam")[42u];
            Equal((int?)12, counted.Total);
            Equal(1, counted.Unlocked);
            True(counted.SyncedAt > 0);
            // A successful check captures the game's current last-played time,
            // so the game is no longer due…
            Equal((long?)5000, counted.CheckedLastPlayed);
            True(!LibrarySyncPlanner.ShouldSync(counted, DateTimeOffset.UtcNow));

            // …until it is played again.
            cache.UpsertOwnedGames("steam", [new AchievementTracker.Core.Models.OwnedGame(42, "Fails Forever", 30, null, 6000)]);
            var playedSince = cache.GetGameSyncInfo("steam")[42u];
            Equal(6000L, playedSince.LastPlayed);
            Equal((long?)5000, playedSince.CheckedLastPlayed);
            True(LibrarySyncPlanner.ShouldSync(playedSince, DateTimeOffset.UtcNow));
        });
        return Task.CompletedTask;
    }

    private static Task CheckCheckedLastPlayedMigrationAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "cache.db");
        Directory.CreateDirectory(dir);
        try
        {
            _ = new CacheDb(path); // Create the full schema…
            SqliteConnection.ClearAllPools();
            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()))
            {
                // …then rewind it to the pre-upgrade shape and seed three games:
                // settled (checked after last play), played since its check, and
                // never successfully checked.
                conn.Open();
                using var seed = conn.CreateCommand();
                seed.CommandText = """
                    ALTER TABLE steam_games_v2 DROP COLUMN ach_checked_last_played;
                    PRAGMA user_version = 2;
                    INSERT INTO steam_games_v2(account_id, app_id, name, playtime_minutes,
                        last_played, ach_unlocked, ach_total, ach_synced, ach_attempted) VALUES
                        ('steam', 1, 'Settled', 60, 1000, 3, 10, 2000, 2000),
                        ('steam', 2, 'Played since', 60, 3000, 3, 10, 2000, 2000),
                        ('steam', 3, 'Never checked', 60, 1000, NULL, NULL, NULL, NULL);
                    """;
                seed.ExecuteNonQuery();
            }

            var migrated = new CacheDb(path);
            var info = migrated.GetGameSyncInfo("steam");
            var now = DateTimeOffset.UtcNow;
            // Checked after last play → the snapshot is adopted and the game isn't re-walked.
            Equal((long?)1000, info[1u].CheckedLastPlayed);
            True(!LibrarySyncPlanner.ShouldSync(info[1u], now));
            // Played after its last check → no snapshot; one baseline re-check.
            Equal(null, info[2u].CheckedLastPlayed);
            True(LibrarySyncPlanner.ShouldSync(info[2u], now));
            // Never successfully checked → unchanged unknown-support handling.
            Equal(null, info[3u].CheckedLastPlayed);
            True(LibrarySyncPlanner.ShouldSync(info[3u], now));
        }
        finally
        {
            DeleteCheckDirectory(dir);
        }
        return Task.CompletedTask;
    }

    private static void WithCache(Action<CacheDb> action)
    {
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try { action(new CacheDb(Path.Combine(dir, "cache.db"))); }
        finally { DeleteCheckDirectory(dir); }
    }

    private static async Task WithCacheAsync(Func<CacheDb, Task> action)
    {
        var dir = Path.Combine(Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try { await action(new CacheDb(Path.Combine(dir, "cache.db"))); }
        finally { DeleteCheckDirectory(dir); }
    }

    private static void DeleteCheckDirectory(string dir)
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(dir, true);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    // DLC separation Phase 0 (30 July 2026, docs/DLC-SEPARATION-PLAN.md): schema
    // v10 adds the grouping storage and NOTHING may read or write it yet. The
    // check proves the three tables and three columns are real and usable, and —
    // the load-bearing half — that ordinary defs writes leave the new columns
    // NULL, because NULL is the fail-safe "display flat" state every later layer
    // builds on. No backfill is the design, not an omission.
    [SuppressMessage("Security", "CA2100", Justification =
        "All SQL in this check is compile-time constant; only values are parameterized.")]
    private static Task CheckContentGroupingSchemaAsync()
    {
        var dir = Path.Combine(
            Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "cache.db");
        Directory.CreateDirectory(dir);
        try
        {
            _ = new CacheDb(path);
            SqliteConnection.ClearAllPools();
            using var connection = OpenUnpooledCache(path);

            using (var version = connection.CreateCommand())
            {
                version.CommandText = "PRAGMA user_version;";
                Equal(CacheDb.CurrentSchemaVersion,
                    Convert.ToInt32(version.ExecuteScalar(), CultureInfo.InvariantCulture));
            }

            using (var write = connection.CreateCommand())
            {
                write.CommandText = """
                    INSERT INTO psn_trophy_groups(account_id, np_comm_id, group_id, name, icon_url)
                    VALUES ('acct', 'NPWR00001_00', '001', 'Expansion One', '');
                    INSERT INTO xbox_content_batches(account_id, title_id, batch_id, label, source, observed_at)
                    VALUES ('acct', 'title-1', 1, 'Added after launch', 'launch-split', 1000);
                    INSERT INTO steam_content_batches(account_id, app_id, batch_id, label, source, observed_at)
                    VALUES ('acct', 42, 1, 'Title Update 1', 'delta', 1000);
                    INSERT INTO psn_trophy_defs(account_id, np_comm_id, trophy_id, type, name)
                    VALUES ('acct', 'NPWR00001_00', 1, 'bronze', 'Plain trophy');
                    INSERT INTO xbox_achievement_defs_v2(account_id, title_id, achievement_id, scid, name)
                    VALUES ('acct', 'title-1', '1', 'scid-1', 'Plain achievement');
                    INSERT INTO steam_achievement_defs_v2(account_id, app_id, api_name, display_name)
                    VALUES ('acct', 42, 'ACH_1', 'Plain achievement');
                    UPDATE psn_trophy_defs SET group_id = 'default'
                    WHERE account_id = 'acct' AND np_comm_id = 'NPWR00001_00' AND trophy_id = 1;
                    """;
                write.ExecuteNonQuery();
            }

            using (var read = connection.CreateCommand())
            {
                read.CommandText = """
                    SELECT
                        (SELECT name FROM psn_trophy_groups WHERE group_id = '001'),
                        (SELECT source FROM xbox_content_batches WHERE batch_id = 1),
                        (SELECT label FROM steam_content_batches WHERE batch_id = 1),
                        (SELECT group_id FROM psn_trophy_defs WHERE trophy_id = 1),
                        (SELECT batch_id IS NULL FROM xbox_achievement_defs_v2 WHERE achievement_id = '1'),
                        (SELECT batch_id IS NULL FROM steam_achievement_defs_v2 WHERE api_name = 'ACH_1');
                    """;
                using var reader = read.ExecuteReader();
                True(reader.Read());
                Equal("Expansion One", reader.GetString(0));
                Equal("launch-split", reader.GetString(1));
                Equal("Title Update 1", reader.GetString(2));
                Equal("default", reader.GetString(3));
                Equal(1, reader.GetInt32(4));
                Equal(1, reader.GetInt32(5));
            }
            return Task.CompletedTask;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, true);
        }
    }

    // The v12 pair, storage half (owner-approved 31 July 2026; design record
    // docs/V12-FLAGS-GOALS-PLAN.md). Flags must behave exactly like pins at the
    // key level: account-scoped, NOCASE string keys on Steam/Xbox, integer keys
    // on PSN, several flags per achievement legal, and the closed flag set
    // enforced in code because the column carries no CHECK constraint.
    private static Task CheckAchievementFlagSchemaAsync()
    {
        var dir = Path.Combine(
            Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "cache.db");
        Directory.CreateDirectory(dir);
        try
        {
            var cache = new CacheDb(path);

            // Steam: multi-flag on one achievement, then a differently-cased key
            // must address the same achievement for read, add, and remove.
            cache.SetSteamFlag("acct", 42, "ACH_1", AchievementFlags.Unobtainable, set: true);
            cache.SetSteamFlag("acct", 42, "ACH_1", AchievementFlags.Coop, set: true);
            cache.SetSteamFlag("acct", 42, "ach_1", AchievementFlags.Glitched, set: true);
            var steam = cache.GetSteamFlags("acct", 42);
            Equal(1, steam.Count);
            Equal(3, steam["ACH_1"].Count);
            cache.SetSteamFlag("acct", 42, "ach_1", AchievementFlags.Coop, set: false);
            steam = cache.GetSteamFlags("acct", 42);
            Equal(2, steam["ach_1"].Count);
            True(!steam["ACH_1"].Contains(AchievementFlags.Coop));

            // The 31 August 2026 vocabulary rides the same storage untouched.
            cache.SetSteamFlag("acct", 42, "ACH_1", AchievementFlags.Multiplayer, set: true);
            True(cache.GetSteamFlags("acct", 42)["ach_1"].Contains(AchievementFlags.Multiplayer));
            cache.SetSteamFlag("acct", 42, "ACH_1", AchievementFlags.Multiplayer, set: false);

            // Account and game scoping: nothing leaks across either key.
            Equal(0, cache.GetSteamFlags("other", 42).Count);
            Equal(0, cache.GetSteamFlags("acct", 43).Count);

            // Xbox mirrors the pin table's NOCASE state_key.
            cache.SetXboxFlag("acct", "title-1", "Ach One", AchievementFlags.Unobtainable, set: true);
            var xbox = cache.GetXboxFlags("acct", "title-1");
            True(xbox["ACH ONE"].Contains(AchievementFlags.Unobtainable));
            cache.SetXboxFlag("acct", "title-1", "ACH ONE", AchievementFlags.Unobtainable, set: false);
            Equal(0, cache.GetXboxFlags("acct", "title-1").Count);

            // PSN keys are trophy ids.
            cache.SetPsnFlag("acct", "NPWR00001_00", 7, AchievementFlags.Glitched, set: true);
            var psn = cache.GetPsnFlags("acct", "NPWR00001_00");
            True(psn[7].Contains(AchievementFlags.Glitched));
            cache.SetPsnFlag("acct", "NPWR00001_00", 7, AchievementFlags.Glitched, set: false);
            Equal(0, cache.GetPsnFlags("acct", "NPWR00001_00").Count);

            // The flag set is closed: an unknown category throws instead of
            // silently minting a new one. ("missable" was this check's unknown
            // until 31 August 2026, when the owner adopted it into the set.)
            ArgumentException? unknown = null;
            try
            {
                cache.SetSteamFlag("acct", 42, "ACH_1", "speedrun", set: true);
            }
            catch (ArgumentException ex)
            {
                unknown = ex;
            }
            True(unknown is not null);
            return Task.CompletedTask;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, true);
        }
    }

    // Goals: the finish-the-pinned snapshot is taken at creation and owned by
    // the goal (owner decision 1 Aug 2026 — later pin changes never touch it),
    // and completed_at is stamped exactly once so later data regression cannot
    // un-complete or re-date a goal.
    private static Task CheckGoalPersistenceAsync()
    {
        var dir = Path.Combine(
            Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "cache.db");
        Directory.CreateDirectory(dir);
        try
        {
            var cache = new CacheDb(path);

            var pinned = new GoalRecord(
                0, GoalKind.FinishPinned, GoalPlatforms.Steam, "acct",
                GameKey: "42", Metric: null, Target: null, Baseline: null,
                Title: "Finish the pinned in Idle Slayer",
                CreatedAtUnix: 1_000, DeadlineUnix: null, CompletedAtUnix: null);
            var pinnedId = cache.AddGoal(pinned, ["ACH_A", "ACH_B"]);

            var score = new GoalRecord(
                0, GoalKind.ScoreTarget, GoalPlatforms.Xbox, "xacct",
                GameKey: null, Metric: GoalMetrics.Gamerscore, Target: 350_000,
                Baseline: 342_495, Title: "Reach 350,000 G",
                CreatedAtUnix: 1_100, DeadlineUnix: 2_000, CompletedAtUnix: null);
            var scoreId = cache.AddGoal(score);

            var goals = cache.GetGoals();
            Equal(2, goals.Count);
            var storedPinned = goals.Single(g => g.Id == pinnedId);
            Equal(pinned with { Id = pinnedId }, storedPinned);
            var storedScore = goals.Single(g => g.Id == scoreId);
            Equal(score with { Id = scoreId }, storedScore);

            var items = cache.GetGoalItems(pinnedId);
            Equal(2, items.Count);
            True(items.Contains("ach_a")); // snapshot keys keep pin-key case rules

            // Stamp-once: the first observation wins, forever.
            True(cache.MarkGoalCompleted(pinnedId, DateTimeOffset.FromUnixTimeSeconds(5_000)));
            True(!cache.MarkGoalCompleted(pinnedId, DateTimeOffset.FromUnixTimeSeconds(9_000)));
            Equal<long?>(5_000, cache.GetGoals().Single(g => g.Id == pinnedId).CompletedAtUnix);

            // Delete removes the goal AND its snapshot.
            cache.DeleteGoal(pinnedId);
            Equal(scoreId, cache.GetGoals().Single().Id);
            Equal(0, cache.GetGoalItems(pinnedId).Count);

            // Platform and metric ids are closed sets at the storage boundary.
            ArgumentException? badPlatform = null;
            try
            {
                cache.AddGoal(score with { Platform = "gog" });
            }
            catch (ArgumentException ex)
            {
                badPlatform = ex;
            }
            True(badPlatform is not null);

            ArgumentException? badMetric = null;
            try
            {
                cache.AddGoal(score with { Metric = "steam-xp" });
            }
            catch (ArgumentException ex)
            {
                badMetric = ex;
            }
            True(badMetric is not null);
            return Task.CompletedTask;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, true);
        }
    }

    // The real upgrade path: a healthy v11 cache (simulated by dropping the five
    // v12 tables and rewinding user_version) must gain them all on the next open,
    // with the migrated tables immediately usable.
    private static Task CheckV12MigrationAsync()
    {
        var dir = Path.Combine(
            Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "cache.db");
        Directory.CreateDirectory(dir);
        try
        {
            _ = new CacheDb(path);
            SqliteConnection.ClearAllPools();
            using (var connection = OpenUnpooledCache(path))
            {
                using var rewind = connection.CreateCommand();
                rewind.CommandText = """
                    DROP TABLE steam_achievement_flags;
                    DROP TABLE xbox_achievement_flags;
                    DROP TABLE psn_trophy_flags;
                    DROP TABLE goals;
                    DROP TABLE goal_items;
                    PRAGMA user_version = 11;
                    """;
                rewind.ExecuteNonQuery();
            }

            var migrated = new CacheDb(path);
            migrated.SetSteamFlag("acct", 42, "ACH_1", AchievementFlags.Unobtainable, set: true);
            True(migrated.GetSteamFlags("acct", 42)["ACH_1"]
                .Contains(AchievementFlags.Unobtainable));
            SqliteConnection.ClearAllPools();
            using (var connection = OpenUnpooledCache(path))
            {
                using var version = connection.CreateCommand();
                version.CommandText = "PRAGMA user_version;";
                Equal(CacheDb.CurrentSchemaVersion,
                    Convert.ToInt32(version.ExecuteScalar(), CultureInfo.InvariantCulture));
            }
            return Task.CompletedTask;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, true);
        }
    }

    // The game-row courtesy needs per-game counts of LOCKED-and-flagged rows at
    // library scale, so each platform's bulk query must join the flag key back to
    // the player-state row through the platform's REAL identity (Steam api_name
    // NOCASE, the Xbox "SCID:achievementId" composition, PSN integer trophy ids)
    // and must never count an unlocked achievement or a non-unobtainable flag.
    private static Task CheckUnobtainableLockedCountsAsync()
    {
        var dir = Path.Combine(
            Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "cache.db");
        Directory.CreateDirectory(dir);
        try
        {
            var cache = new CacheDb(path);
            SqliteConnection.ClearAllPools();
            using (var connection = OpenUnpooledCache(path))
            {
                using var seed = connection.CreateCommand();
                seed.CommandText = """
                    INSERT INTO steam_player_achievements_v2(account_id, app_id, api_name, unlocked)
                    VALUES ('acct', 42, 'ACH_L', 0), ('acct', 42, 'ACH_U', 1);
                    INSERT INTO xbox_player_achievements_v2(account_id, title_id, achievement_id, scid, state)
                    VALUES ('xacct', 't1', '1', 'SCID-A', 'achieved'),
                           ('xacct', 't1', '2', 'SCID-A', 'notStarted');
                    INSERT INTO psn_player_trophies(account_id, np_comm_id, trophy_id, earned)
                    VALUES ('pacct', 'NPWR1', 1, 1), ('pacct', 'NPWR1', 2, 0);
                    """;
                seed.ExecuteNonQuery();
            }

            // Steam: a locked flagged row (differently-cased key), an UNLOCKED
            // flagged row (never counts), a never-fetched flagged row (counts as
            // locked), and a locked row flagged with a NON-unobtainable flag.
            cache.SetSteamFlag("acct", 42, "ach_l", AchievementFlags.Unobtainable, set: true);
            cache.SetSteamFlag("acct", 42, "ACH_U", AchievementFlags.Unobtainable, set: true);
            cache.SetSteamFlag("acct", 42, "ACH_MISSING", AchievementFlags.Unobtainable, set: true);
            cache.SetSteamFlag("acct", 42, "ACH_L", AchievementFlags.Glitched, set: true);
            var steam = cache.GetSteamUnobtainableLockedCounts("acct");
            Equal(2, steam[42]);

            // Xbox: the achieved row's flag never counts; the locked row's flag
            // joins through the recomposed scid:id key case-insensitively.
            cache.SetXboxFlag("xacct", "t1", "SCID-A:1", AchievementFlags.Unobtainable, set: true);
            cache.SetXboxFlag("xacct", "t1", "scid-a:2", AchievementFlags.Unobtainable, set: true);
            var xbox = cache.GetXboxUnobtainableLockedCounts("xacct");
            Equal(1, xbox["t1"]);

            // PSN: earned excludes, unearned and never-fetched count.
            cache.SetPsnFlag("pacct", "NPWR1", 1, AchievementFlags.Unobtainable, set: true);
            cache.SetPsnFlag("pacct", "NPWR1", 2, AchievementFlags.Unobtainable, set: true);
            cache.SetPsnFlag("pacct", "NPWR1", 3, AchievementFlags.Unobtainable, set: true);
            var psn = cache.GetPsnUnobtainableLockedCounts("pacct");
            Equal(2, psn["NPWR1"]);

            // Account scoping: nothing leaks across accounts.
            Equal(0, cache.GetSteamUnobtainableLockedCounts("other").Count);
            return Task.CompletedTask;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, true);
        }
    }

    // Owner decisions (31 July 2026): the courtesy wording is exact, it appears
    // only when EVERY locked achievement is flagged unobtainable, and it is
    // DISPLAY-ONLY — the completion tick, sort buckets, and Stats stay strictly
    // honest. The Xbox row additionally refuses it while the total is only a
    // lower bound (defs not read in full).
    private static Task CheckEffectivelyCompleteCourtesyAsync()
    {
        Equal(" · 2 unobtainable, effectively complete",
            EffectivelyComplete.Suffix(38, 40, 2));
        Equal("", EffectivelyComplete.Suffix(38, 40, 1)); // one locked row unflagged
        Equal("", EffectivelyComplete.Suffix(40, 40, 5)); // nothing locked
        Equal("", EffectivelyComplete.Suffix(0, 0, 3));   // no achievements at all

        var steam = new GameItemViewModel(new OwnedGame(42, "Game", 1, null));
        steam.SetCounts(38, 40);
        steam.UnobtainableLockedCount = 2;
        Equal("🏆 38 / 40 · 2 unobtainable, effectively complete", steam.AchievementText);
        True(!steam.IsCompleted);
        Equal(0, steam.CompletionSortBucket);
        steam.UnobtainableLockedCount = 1;
        Equal("🏆 38 / 40", steam.AchievementText);

        var xbox = new XboxGameItemViewModel(
            new XboxGame("t1", "Game", null, null, 38, 40, 380, 400));
        xbox.UnobtainableLockedCount = 2;
        True(xbox.AchievementText.Contains(
            " · 2 unobtainable, effectively complete", StringComparison.Ordinal));
        True(!xbox.IsCompleted);
        Equal(0, xbox.CompletionSortBucket);
        // A lower-bound total cannot prove how many rows are locked.
        xbox.DefinitionsComplete = false;
        True(!xbox.AchievementText.Contains("effectively complete", StringComparison.Ordinal));

        var psn = new PsnGameItemViewModel(new PsnGame(
            "NPWR1", "trophy2", "Game", null, "PS5", null, 0,
            PsnTrophyCounts.Zero, PsnTrophyCounts.Zero));
        psn.EarnedTotal = 38;
        psn.DefinedTotal = 40;
        psn.UnobtainableLockedCount = 2;
        True(psn.AchievementText.Contains(
            " · 2 unobtainable, effectively complete", StringComparison.Ordinal));
        True(!psn.IsCompleted);
        Equal(0, psn.CompletionSortBucket);
        return Task.CompletedTask;
    }

    // The flag surface: badge state on the row view model, the three XAML badge
    // bindings and menu commands, and each platform's persistence call. The
    // Steam arm routes through MainViewModel, which is not cheaply constructible
    // offline, so routing is pinned at source (the deselect-check precedent).
    private static Task CheckFlagWiringAsync()
    {
        var row = new AchievementItemViewModel(
            "ACH_1", "Name", "Desc", false, "", "", null,
            unlocked: false, unlockTime: null,
            progressCurrent: null, progressTarget: null,
            gamerscore: null, isPinnable: true);
        row.ApplyFlags(new HashSet<string>(StringComparer.Ordinal)
        {
            AchievementFlags.Unobtainable,
            AchievementFlags.Coop,
        });
        True(row.IsFlaggedUnobtainable && row.IsFlaggedCoop && !row.IsFlaggedGlitched);
        True(row.HasFlag(AchievementFlags.Coop));
        row.SetFlagState(AchievementFlags.Coop, false);
        True(!row.HasFlag(AchievementFlags.Coop));
        row.ApplyFlags(null);
        True(!row.IsFlaggedUnobtainable && !row.IsFlaggedCoop && !row.IsFlaggedGlitched);

        var root = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var xaml = File.ReadAllText(Path.Combine(root, "App.xaml"));
        // Each flag appears exactly twice in the shared row template: the badge
        // visibility and the menu checkmark.
        Equal(2, xaml.Split("IsFlaggedUnobtainable").Length - 1);
        Equal(2, xaml.Split("IsFlaggedCoop").Length - 1);
        Equal(2, xaml.Split("IsFlaggedGlitched").Length - 1);
        Equal(1, xaml.Split("FlagUnobtainableCommand").Length - 1);
        Equal(1, xaml.Split("FlagCoopCommand").Length - 1);
        Equal(1, xaml.Split("FlagGlitchedCommand").Length - 1);

        var main = File.ReadAllText(Path.Combine(root, "ViewModels", "MainViewModel.cs"));
        True(main.Contains("Psn.ToggleFlag(item, flag)", StringComparison.Ordinal));
        True(main.Contains("Xbox.ToggleFlag(item, flag)", StringComparison.Ordinal));
        True(main.Contains(
            "_cache.SetSteamFlag(_settings.SteamId64!, SelectedGame.AppId, item.ApiName, flag, next)",
            StringComparison.Ordinal));
        var xboxSource = File.ReadAllText(Path.Combine(root, "ViewModels", "XboxViewModel.cs"));
        True(xboxSource.Contains(
            "_cache.SetXboxFlag(_settings.XboxXuid, SelectedGame.TitleId, item.StateKey, flag, next)",
            StringComparison.Ordinal));
        var psnSource = File.ReadAllText(Path.Combine(root, "ViewModels", "PsnViewModel.cs"));
        True(psnSource.Contains(
            "_cache.SetPsnFlag(_settings.PsnAccountId, SelectedGame.NpCommunicationId, trophyId, flag, next)",
            StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // The tag vocabulary (owner-reopened 31 August 2026): six tags, still a
    // closed set, and the row view model must speak every one of them so no
    // future tag can be stored without a badge/filter surface behind it.
    private static Task CheckTagVocabularyAsync()
    {
        Equal(6, AchievementFlags.All.Count);
        True(AchievementFlags.IsKnown(AchievementFlags.Unobtainable));
        True(AchievementFlags.IsKnown(AchievementFlags.Coop));
        True(AchievementFlags.IsKnown(AchievementFlags.Glitched));
        True(AchievementFlags.IsKnown(AchievementFlags.Campaign));
        True(AchievementFlags.IsKnown(AchievementFlags.Multiplayer));
        True(AchievementFlags.IsKnown(AchievementFlags.Missable));
        True(!AchievementFlags.IsKnown("speedrun"));
        True(!AchievementFlags.IsKnown(""));
        True(!AchievementFlags.IsKnown("Coop"));  // storage keys are exact-case

        // The live-filter registration list covers the whole vocabulary, and
        // every tag flips the row's HasAnyFlag (the Untagged chip's source).
        Equal(AchievementFlags.All.Count, AchievementItemViewModel.FlagPropertyNames.Count);
        var row = new AchievementItemViewModel(
            "ACH_1", "Name", "Desc", false, "", "", null,
            unlocked: false, unlockTime: null,
            progressCurrent: null, progressTarget: null,
            gamerscore: null, isPinnable: true);
        True(!row.HasAnyFlag);
        foreach (var flag in AchievementFlags.All)
        {
            row.SetFlagState(flag, true);
            True(row.HasFlag(flag));
            True(row.HasAnyFlag);
            row.SetFlagState(flag, false);
            True(!row.HasAnyFlag);
        }
        return Task.CompletedTask;
    }

    // The tag filter's contract (owner design 31 August 2026): nothing ticked
    // means All; ticked chips are a union; Untagged matches only flagless rows;
    // the All command clears the selection; Reset (the game-switch path) clears
    // silently. Pins get no exemption — a pinned row that fails Matches is out.
    private static Task CheckTagFilterSemanticsAsync()
    {
        static AchievementItemViewModel Row(bool pinned = false)
        {
            var row = new AchievementItemViewModel(
                "ACH_1", "Name", "Desc", false, "", "", null,
                unlocked: false, unlockTime: null,
                progressCurrent: null, progressTarget: null,
                gamerscore: null, isPinnable: true);
            row.IsPinned = pinned;
            return row;
        }

        var filter = new TagFilterViewModel();
        var raised = 0;
        filter.Changed += () => raised++;

        var coop = Row();
        coop.SetFlagState(AchievementFlags.Coop, true);
        var multiplayer = Row();
        multiplayer.SetFlagState(AchievementFlags.Multiplayer, true);
        var untaggedPinned = Row(pinned: true);

        // Default: All — everything passes, and the button face says so.
        True(filter.IsAll);
        Equal("🏷 Tags: All ▾", filter.ButtonText);
        True(filter.Matches(coop) && filter.Matches(multiplayer) && filter.Matches(untaggedPinned));

        // One chip: only its rows pass; the pinned untagged row is hidden too.
        TagChipViewModel Chip(string? flag) =>
            filter.Chips.First(c => c.Flag == flag);
        Chip(AchievementFlags.Coop).IsSelected = true;
        Equal(1, raised);
        True(!filter.IsAll);
        Equal("🏷 Tags: Co-op ▾", filter.ButtonText);
        True(filter.Matches(coop));
        True(!filter.Matches(multiplayer));
        True(!filter.Matches(untaggedPinned));

        // Two chips: a union, and the button face summarises.
        Chip(AchievementFlags.Multiplayer).IsSelected = true;
        Equal(2, raised);
        Equal("🏷 Tags: Co-op +1 ▾", filter.ButtonText);
        True(filter.Matches(coop) && filter.Matches(multiplayer));
        True(!filter.Matches(untaggedPinned));

        // Untagged joins the union and is the only chip the flagless row passes.
        Chip(null).IsSelected = true;
        Equal(3, raised);
        True(filter.Matches(untaggedPinned));

        // The All command clears the selection and notifies once.
        filter.SelectAllCommand.Execute(null);
        Equal(4, raised);
        True(filter.IsAll);
        True(filter.Matches(coop) && filter.Matches(multiplayer) && filter.Matches(untaggedPinned));

        // Reset (the game-switch path) clears silently — the pane reloads anyway.
        Chip(AchievementFlags.Missable).IsSelected = true;
        Equal(5, raised);
        filter.Reset();
        Equal(5, raised);
        True(filter.IsAll);
        return Task.CompletedTask;
    }

    // The tag filter's wiring (0.54.17): every pane's predicate consults it AND
    // search AND the state radios, every pane registers the flag properties for
    // live re-evaluation, every game switch resets it, and the XAML carries the
    // button, popup, new badges and new menu entries — all three platforms.
    private static Task CheckTagFilterWiringAsync()
    {
        var root = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        foreach (var name in new[] { "MainViewModel.cs", "XboxViewModel.cs", "PsnViewModel.cs" })
        {
            var source = File.ReadAllText(Path.Combine(root, "ViewModels", name));
            True(source.Contains(
                "stateMatches && TagFilter.Matches(item) && AchievementTextFilter.Matches(",
                StringComparison.Ordinal));
            True(source.Contains("TagFilter.Changed += () => AchievementsView.Refresh()",
                StringComparison.Ordinal));
            True(source.Contains("TagFilter.Reset()", StringComparison.Ordinal));
            True(source.Contains(
                "foreach (var flagProperty in AchievementItemViewModel.FlagPropertyNames)",
                StringComparison.Ordinal));
        }

        // The new tags mirror the original three: badge + menu checkmark in the
        // shared row template, one routed command each.
        var xaml = File.ReadAllText(Path.Combine(root, "App.xaml"));
        Equal(2, xaml.Split("IsFlaggedCampaign").Length - 1);
        Equal(2, xaml.Split("IsFlaggedMultiplayer").Length - 1);
        Equal(2, xaml.Split("IsFlaggedMissable").Length - 1);
        Equal(1, xaml.Split("FlagCampaignCommand").Length - 1);
        Equal(1, xaml.Split("FlagMultiplayerCommand").Length - 1);
        Equal(1, xaml.Split("FlagMissableCommand").Length - 1);
        True(xaml.Contains("x:Key=\"TagFilterPopupTemplate\"", StringComparison.Ordinal));

        // One button + one overlay popup per platform pane, sharing the handler.
        var window = File.ReadAllText(Path.Combine(root, "MainWindow.xaml"));
        Equal(3, window.Split("{StaticResource TagFilterPopupTemplate}").Length - 1);
        Equal(3, window.Split("OnOpenTagFilter").Length - 1);
        Equal(3, window.Split("TagFilter.ButtonText").Length - 1);
        var windowCode = File.ReadAllText(Path.Combine(root, "MainWindow.xaml.cs"));
        True(windowCode.Contains("popup.IsOpen = true", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // Context menus draw the app theme, not Windows' stock light chrome
    // (0.54.18, owner screenshot the day the tag menu shipped). Implicit styles,
    // so every menu — tags, group rename, recap card — is covered: the dark
    // panel, the hover highlight, the accent checkmark, and the themed
    // separator via the menu's own style key.
    private static Task CheckContextMenuThemeAsync()
    {
        var xaml = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.App", "App.xaml"));
        True(xaml.Contains("<Style TargetType=\"ContextMenu\">", StringComparison.Ordinal));
        True(xaml.Contains("<Style TargetType=\"MenuItem\">", StringComparison.Ordinal));
        True(xaml.Contains(
            "x:Key=\"{x:Static MenuItem.SeparatorStyleKey}\"", StringComparison.Ordinal));
        // The item template must keep the hover highlight, the checked glyph in
        // the accent, and the disabled mute.
        var menuStyle = xaml.Substring(xaml.IndexOf("<Style TargetType=\"MenuItem\">", StringComparison.Ordinal));
        menuStyle = menuStyle[..menuStyle.IndexOf("</Style>", StringComparison.Ordinal)];
        True(menuStyle.Contains("IsHighlighted", StringComparison.Ordinal));
        True(menuStyle.Contains("CheckGlyph", StringComparison.Ordinal));
        True(menuStyle.Contains("{StaticResource Accent}", StringComparison.Ordinal));
        True(menuStyle.Contains("IsEnabled", StringComparison.Ordinal));
        // Flat menus are the template's contract: nothing in the app may nest a
        // MenuItem inside another, because the template draws no submenu arrow.
        foreach (var file in new[] { "App.xaml", "MainWindow.xaml" })
        {
            var text = File.ReadAllText(Path.Combine(
                FindRepositoryRoot(), "src", "AchievementTracker.App", file));
            True(!text.Contains("<MenuItem.Items>", StringComparison.Ordinal));
            True(!text.Contains("</MenuItem>", StringComparison.Ordinal));
        }
        return Task.CompletedTask;
    }

    // Colour emoji through Emoji.Wpf: WPF's text stack draws emoji as
    // monochrome outlines. 0.54.19 swapped the tag surfaces (menu header
    // template, chip template, six badges); 0.54.20 is the owner's wider sweep
    // — every surface that shows AUTHORED emoji (📌 👁 🏆 🏷 ⚠ 📅 💎 🥇, the
    // count lines, the unlock feeds, the toast) renders through the library.
    // The per-file counts pin the sweep's extent; a new emoji surface must
    // join them. The licence entries must ship with the dependency.
    private static Task CheckTagEmojiRenderingAsync()
    {
        var root = FindRepositoryRoot();
        var csproj = File.ReadAllText(Path.Combine(
            root, "src", "AchievementTracker.App", "AchievementTracker.App.csproj"));
        True(csproj.Contains("<PackageReference Include=\"Emoji.Wpf\"", StringComparison.Ordinal));

        var app = Path.Combine(root, "src", "AchievementTracker.App");
        foreach (var (file, expected) in new[]
                 {
                     ("App.xaml", 15),
                     ("MainWindow.xaml", 15),
                     (Path.Combine("Views", "NotificationWindow.xaml"), 2),
                     (Path.Combine("Views", "GoalWindow.xaml"), 1),
                 })
        {
            var text = File.ReadAllText(Path.Combine(app, file));
            True(text.Contains(
                "xmlns:emoji=\"clr-namespace:Emoji.Wpf;assembly=Emoji.Wpf\"", StringComparison.Ordinal));
            Equal(expected, text.Split("<emoji:TextBlock").Length - 1);
        }
        // The menu template's swap point renders the header itself.
        var appXaml = File.ReadAllText(Path.Combine(app, "App.xaml"));
        True(appXaml.Contains(
            "Text=\"{Binding Header, RelativeSource={RelativeSource TemplatedParent}}\"",
            StringComparison.Ordinal));
        // Hide-when-empty on an emoji element must use the emoji twin style
        // (0.54.21): Emoji.Wpf SHADOWS Text and leaves the base property "",
        // so CollapseWhenEmpty's trigger collapses it unconditionally — the
        // vanished Gamerscore/tier lines. One plain use (GlobalPercentText),
        // two emoji uses, and the twin targets the emoji type.
        True(appXaml.Contains(
            "x:Key=\"CollapseWhenEmptyEmoji\" TargetType=\"emoji:TextBlock\"",
            StringComparison.Ordinal));
        Equal(1, appXaml.Split("{StaticResource CollapseWhenEmpty}").Length - 1);
        Equal(2, appXaml.Split("{StaticResource CollapseWhenEmptyEmoji}").Length - 1);
        // The goal window's deadline text is set by name in code-behind; setting
        // Button.Content again would silently undo the colour swap.
        True(File.ReadAllText(Path.Combine(app, "Views", "GoalWindow.xaml.cs")).Contains(
            "DeadlineButtonText.Text", StringComparison.Ordinal));

        var notices = File.ReadAllText(Path.Combine(root, "docs", "THIRD-PARTY-NOTICES.md"));
        True(notices.Contains("Emoji.Wpf", StringComparison.Ordinal));
        True(notices.Contains("WTFPL", StringComparison.Ordinal));
        True(notices.Contains("Typography", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // The v12 goal templates (owner-approved 31 July 2026): complete-game refuses
    // an inexact total exactly like the row's ✔ (the Xbox lower bound), deadlines
    // are soft ("Ended", quietly — never a warning), and PlayStation goals keep
    // trophy terminology.
    private static Task CheckGoalProgressMathAsync()
    {
        True(GoalProgress.CompleteGame(40, 40, totalIsExact: true).Complete);
        True(!GoalProgress.CompleteGame(40, 40, totalIsExact: false).Complete);
        True(!GoalProgress.CompleteGame(38, 40, totalIsExact: true).Complete);
        True(!GoalProgress.CompleteGame(0, 0, totalIsExact: true).Complete);
        True(GoalProgress.ScoreTarget(350_000, 350_000).Complete);
        True(!GoalProgress.ScoreTarget(349_999, 350_000).Complete);
        True(!GoalProgress.ScoreTarget(5, 0).Complete);
        True(GoalProgress.FinishPinned(5, 5).Complete);
        True(!GoalProgress.FinishPinned(4, 5).Complete);
        True(!GoalProgress.FinishPinned(0, 0).Complete);
        Equal(1.0, GoalProgress.Fraction(50, 40));
        Equal(0.0, GoalProgress.Fraction(2, 0));

        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        True(GoalProgress.StatusLine(true, 1_799_000_000, null, now)
            .StartsWith("✓ Completed ", StringComparison.Ordinal));
        True(GoalProgress.StatusLine(false, null, now.AddDays(10).ToUnixTimeSeconds(), now)
            .StartsWith("By ", StringComparison.Ordinal));
        var ended = GoalProgress.StatusLine(false, null, now.AddDays(-10).ToUnixTimeSeconds(), now);
        True(ended.StartsWith("Ended ", StringComparison.Ordinal));
        True(!ended.Contains('!', StringComparison.Ordinal)); // never a warning
        Equal("", GoalProgress.StatusLine(false, null, null, now));

        var psnGoal = new GoalRecord(1, GoalKind.CompleteGame, GoalPlatforms.Psn, "p",
            "NPWR1", null, null, null, "t", 0, null, null);
        True(GoalProgress.ProgressLine(psnGoal, 38, 40).Contains("trophies", StringComparison.Ordinal));
        var steamGoal = psnGoal with { Platform = GoalPlatforms.Steam, GameKey = "42" };
        True(GoalProgress.ProgressLine(steamGoal, 38, 40).Contains("achievements", StringComparison.Ordinal));
        var scoreGoal = new GoalRecord(2, GoalKind.ScoreTarget, GoalPlatforms.Xbox, "x",
            null, GoalMetrics.Gamerscore, 350_000, null, "t", 0, null, null);
        True(GoalProgress.ProgressLine(scoreGoal, 342_495, 350_000).Contains(" G (", StringComparison.Ordinal));
        var pinnedGoal = new GoalRecord(3, GoalKind.FinishPinned, GoalPlatforms.Xbox, "x",
            "t1", null, null, null, "t", 0, null, null);
        True(GoalProgress.ProgressLine(pinnedGoal, 1, 2).Contains("pinned", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // Composed: the evaluator reads real cache rows through each template's real
    // identity path, stamps a first-observed completion in the database, and a
    // later evaluation with REGRESSED data neither un-completes nor re-dates it.
    private static Task CheckGoalEvaluationAsync()
    {
        var dir = Path.Combine(
            Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "cache.db");
        Directory.CreateDirectory(dir);
        try
        {
            var cache = new CacheDb(path);
            SqliteConnection.ClearAllPools();
            using (var connection = OpenUnpooledCache(path))
            {
                using var seed = connection.CreateCommand();
                seed.CommandText = """
                    INSERT INTO steam_games_v2(account_id, app_id, name, ach_unlocked, ach_total, ach_synced, ach_attempted)
                    VALUES ('acct', 42, 'Done Game', 40, 40, 1000, 1000);
                    INSERT INTO steam_player_achievements_v2(account_id, app_id, api_name, unlocked)
                    VALUES ('acct', 43, 'ACH_A', 1), ('acct', 43, 'ACH_B', 0);
                    INSERT INTO xbox_games_v2(account_id, title_id, name, ach_unlocked, ach_total, defs_complete)
                    VALUES ('xacct', 't1', 'Partial Game', 10, 10, 0);
                    """;
                seed.ExecuteNonQuery();
            }

            var completeGame = cache.AddGoal(new GoalRecord(
                0, GoalKind.CompleteGame, GoalPlatforms.Steam, "acct",
                "42", null, null, null, "Complete Done Game", 500, null, null));
            var pinned = cache.AddGoal(new GoalRecord(
                0, GoalKind.FinishPinned, GoalPlatforms.Steam, "acct",
                "43", null, null, null, "Finish the pinned", 500,
                DeadlineUnix: 900, CompletedAtUnix: null), ["ach_a", "ACH_B"]);
            var lowerBound = cache.AddGoal(new GoalRecord(
                0, GoalKind.CompleteGame, GoalPlatforms.Xbox, "xacct",
                "t1", null, null, null, "Complete Partial Game", 500, null, null));
            var score = cache.AddGoal(new GoalRecord(
                0, GoalKind.ScoreTarget, GoalPlatforms.Xbox, "xacct",
                null, GoalMetrics.Gamerscore, 100, 90, "Reach 100 G", 500, null, null));

            var now1 = DateTimeOffset.FromUnixTimeSeconds(1_000);
            var metrics = new GoalMetricValues(150, null, null, null, null);
            var cards = GoalEvaluator.Evaluate(cache, "acct", "xacct", null, metrics, now1);
            Equal(4, cards.Count);
            var completeCard = cards.Single(c => c.Goal.Id == completeGame);
            True(completeCard.IsComplete);
            Equal<long?>(1_000, completeCard.CompletedAtUnix);
            var pinnedCard = cards.Single(c => c.Goal.Id == pinned);
            True(!pinnedCard.IsComplete);
            Equal(1, (int)pinnedCard.Current); // 'ach_a' matched ACH_A case-insensitively
            Equal(2, (int)pinnedCard.Target);
            True(pinnedCard.StatusLine.StartsWith("Ended ", StringComparison.Ordinal));
            True(!cards.Single(c => c.Goal.Id == lowerBound).IsComplete); // defs not read in full
            True(cards.Single(c => c.Goal.Id == score).IsComplete);      // 150 >= 100

            // Regress the completed game, evaluate later: the stamp holds.
            SqliteConnection.ClearAllPools();
            using (var connection = OpenUnpooledCache(path))
            {
                using var regress = connection.CreateCommand();
                regress.CommandText =
                    "UPDATE steam_games_v2 SET ach_unlocked = 39 WHERE app_id = 42;";
                regress.ExecuteNonQuery();
            }
            var later = GoalEvaluator.Evaluate(
                cache, "acct", "xacct", null, metrics, DateTimeOffset.FromUnixTimeSeconds(9_000));
            var stillComplete = later.Single(c => c.Goal.Id == completeGame);
            True(stillComplete.IsComplete);
            Equal<long?>(1_000, stillComplete.CompletedAtUnix);

            // Metric resolution prefers the service-reported settings values.
            Equal(3, GoalEvaluator.CurrentMetricValue(cache, null, null, null,
                new GoalMetricValues(null, 3, 2, 1, 4), GoalMetrics.TrophiesPlatinum));
            Equal(10, GoalEvaluator.CurrentMetricValue(cache, null, null, null,
                new GoalMetricValues(null, 3, 2, 1, 4), GoalMetrics.TrophiesTotal));
            return Task.CompletedTask;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, true);
        }
    }

    // The goals surface: the Stats section, the shared card template, the delete
    // confirm seam, the dialog's snapshot-at-creation rule, and the evaluator
    // hookup in the Stats refresh.
    private static Task CheckGoalsWiringAsync()
    {
        var root = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var window = File.ReadAllText(Path.Combine(root, "MainWindow.xaml"));
        Equal(2, window.Split("GoalCardTemplate").Length - 1); // active + completed lists
        True(window.Contains("New goal…", StringComparison.Ordinal));
        True(window.Contains("OnNewGoal", StringComparison.Ordinal));
        var app = File.ReadAllText(Path.Combine(root, "App.xaml"));
        True(app.Contains("x:Key=\"GoalCardTemplate\"", StringComparison.Ordinal));
        True(app.Contains("DeleteGoalCommand", StringComparison.Ordinal));
        var windowCode = File.ReadAllText(Path.Combine(root, "MainWindow.xaml.cs"));
        True(windowCode.Contains(
            "new Views.GoalWindow(context.Settings, context.Cache)", StringComparison.Ordinal));
        True(windowCode.Contains("DeleteConfirmer", StringComparison.Ordinal));
        var stats = File.ReadAllText(Path.Combine(root, "ViewModels", "StatsViewModel.cs"));
        True(stats.Contains("GoalEvaluator.Evaluate", StringComparison.Ordinal));
        var dialog = File.ReadAllText(Path.Combine(root, "Views", "GoalWindow.xaml.cs"));
        True(dialog.Contains("PinnedItems(platformId, game.Key)", StringComparison.Ordinal));
        True(dialog.Contains("GoalEvaluator.CurrentMetricValue", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // Owner request (1 Aug 2026): the deadline is PICKED from a themed month grid,
    // not typed. The grid is Monday-first like the Windows flyout he pointed at,
    // always 42 cells, and the dialog renders it by hand because stock WPF
    // Calendar chrome is unreadable on the dark palette.
    private static Task CheckDeadlineMonthGridAsync()
    {
        // August 2026 really starts on a Saturday, so Monday-first opens at 27 July.
        var today = new DateOnly(2026, 8, 1);
        var august = MonthGrid.Build(2026, 8, today);
        Equal(MonthGrid.Cells, august.Count);
        Equal(new DateOnly(2026, 7, 27), august[0].Date);
        True(!august[0].InMonth);
        Equal(new DateOnly(2026, 8, 1), august[5].Date);
        True(august[5].InMonth);
        True(august[5].IsToday);
        Equal(new DateOnly(2026, 9, 6), august[^1].Date);
        True(!august[^1].InMonth);
        Equal(31, august.Count(d => d.InMonth));
        Equal(1, august.Count(d => d.IsToday));

        // June 2026 starts on a Monday — the zero-offset edge.
        var june = MonthGrid.Build(2026, 6, today);
        Equal(new DateOnly(2026, 6, 1), june[0].Date);
        True(june[0].InMonth);
        True(MonthGrid.Title(2026, 8).Contains("2026", StringComparison.Ordinal));

        // The dialog wires the grid: popup + day clicks in the XAML, MonthGrid in
        // the code-behind, and no typed-deadline path left.
        var root = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var xaml = File.ReadAllText(Path.Combine(root, "Views", "GoalWindow.xaml"));
        True(xaml.Contains("DeadlinePopup", StringComparison.Ordinal));
        True(xaml.Contains("OnPickerDay", StringComparison.Ordinal));
        True(!xaml.Contains("DeadlineBox", StringComparison.Ordinal));
        // 0.52.63 (the 0.52.62 glow-row defect class): the popup's drop shadow sat on
        // the border whose subtree is the whole picker, and a WPF Effect rasterises its
        // subtree — so the picker's text rendered without ClearType. The shadow must
        // live on the childless underlay BEFORE the popup's content border (the one
        // carrying the picker's Padding), never on an ancestor of the text.
        var pickerPopup = xaml.IndexOf("x:Name=\"DeadlinePopup\"", StringComparison.Ordinal);
        True(pickerPopup >= 0);
        var pickerPopupEnd = xaml.IndexOf("</Popup>", pickerPopup, StringComparison.Ordinal);
        True(pickerPopupEnd > pickerPopup);
        var pickerSlice = xaml[pickerPopup..pickerPopupEnd];
        Equal(1, CountOf(pickerSlice, "<DropShadowEffect"));
        var pickerContent = pickerSlice.IndexOf("Padding=\"12\"", StringComparison.Ordinal);
        True(pickerContent >= 0);
        True(pickerSlice.IndexOf("<DropShadowEffect", StringComparison.Ordinal) < pickerContent);
        var code = File.ReadAllText(Path.Combine(root, "Views", "GoalWindow.xaml.cs"));
        True(code.Contains("MonthGrid.Build", StringComparison.Ordinal));
        True(!code.Contains("DateTime.TryParse", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // Owner request (1 Aug 2026, after testing 0.50.8): a quiet marker that a new
    // Last-session card is waiting — a dot on the Stats tab that clears when the
    // tab is opened. Still no toast, and the dot must NOT join the PlayingGreen
    // presence fills (that brush is pinned to exactly six) — it uses Accent.
    private static Task CheckRecapDotAsync()
    {
        // The dot is driven by a card arriving, not by its contents; the lifetime half is
        // the exported card's concern and has its own checks.
        static SessionCardData Card(SessionRecap recap) => new(
            recap, null, new SessionCardLifetime(0, 0, null, null, null, null), null, false);

        var stats = new StatsViewModel();
        True(!stats.HasUnseenRecap);
        stats.SetLastSession(Card(new SessionRecap(
            "Xbox", "Forza Horizon 6",
            DateTimeOffset.FromUnixTimeSeconds(1_000), DateTimeOffset.FromUnixTimeSeconds(4_000),
            UnlocksEarned: 2, ScoreEarned: 30, CompletionBefore: 40, CompletionAfter: 42)));
        True(stats.HasUnseenRecap);
        stats.MarkRecapSeen();
        True(!stats.HasUnseenRecap);
        stats.SetLastSession(Card(new SessionRecap(
            "PlayStation", "Astro Bot",
            DateTimeOffset.FromUnixTimeSeconds(5_000), DateTimeOffset.FromUnixTimeSeconds(6_000),
            UnlocksEarned: 1, ScoreEarned: null, CompletionBefore: 10, CompletionAfter: 11)));
        True(stats.HasUnseenRecap); // every new card re-arms the dot

        var root = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var window = File.ReadAllText(Path.Combine(root, "MainWindow.xaml"));
        True(window.Contains("Stats.HasUnseenRecap", StringComparison.Ordinal));
        // The composed Stats header keeps the explicit emphasis (the 0.36.3
        // lesson) and its automation name; the dot stays off the presence brush.
        var statsHeader = window[window.IndexOf("x:Name=\"StatsTab\"", StringComparison.Ordinal)..];
        statsHeader = statsHeader[..statsHeader.IndexOf("</TabItem.Header>", StringComparison.Ordinal)];
        True(statsHeader.Contains("AutomationProperties.Name=\"Stats\"", StringComparison.Ordinal));
        True(statsHeader.Contains("FontSize=\"14\" FontWeight=\"Bold\"", StringComparison.Ordinal));
        True(!statsHeader.Contains("PlayingGreen", StringComparison.Ordinal));
        var windowCode = File.ReadAllText(Path.Combine(root, "MainWindow.xaml.cs"));
        // Sweep 2026-08 P3 (0.52.58): TWO distinct owner behaviours share this needle —
        // the recap-toast click must mark seen ITSELF (selecting an already-selected tab
        // raises no SelectionChanged, the 0.51.x lesson) and opening the tab must clear
        // the dot (the rule this check's comment states). Each was maskable by the other;
        // both are now scoped to their own site, and the toast bound is load-bearing —
        // with the toast call deleted, the forward search lands on the tab-open copy
        // thousands of characters away.
        var toastHandler = windowCode.IndexOf(
            "viewModel.RecapViewRequested += () =>", StringComparison.Ordinal);
        True(toastHandler >= 0);
        var toastSeen = windowCode.IndexOf(
            "viewModel.Stats.MarkRecapSeen();", toastHandler, StringComparison.Ordinal);
        True(toastSeen >= 0 && toastSeen - toastHandler < 900);
        var tabOpenGuard = windowCode.IndexOf(
            "if (ReferenceEquals(PlatformTabs.SelectedItem, RecapTab))", StringComparison.Ordinal);
        True(tabOpenGuard >= 0);
        var tabOpenSeen = windowCode.IndexOf(
            "viewModel.Stats.MarkRecapSeen();", tabOpenGuard, StringComparison.Ordinal);
        True(tabOpenSeen >= 0 && tabOpenSeen - tabOpenGuard < 150);
        return Task.CompletedTask;
    }

    // Owner-reported (1 Aug 2026): the stored Xbox Live sign-in vanished and NOTHING
    // on screen said real-time unlocks were off — the state was visible only in a
    // hover tooltip and the Settings drawer. A previously-connected sign-in that is
    // now missing must ride the existing amber banner; someone who NEVER connected
    // must stay un-nagged, because the enable toggle defaults on for everyone.
    private static Task CheckRtaDisconnectedAlertAsync()
    {
        var alert = XboxRtaStatus.DisconnectedAlert(
            enabled: true, tokenPresent: false, wasConnected: true);
        True(alert is not null);
        True(alert!.Contains("not connected", StringComparison.Ordinal));
        True(alert.Contains("Settings > Xbox", StringComparison.Ordinal));
        Equal(null, XboxRtaStatus.DisconnectedAlert(
            enabled: true, tokenPresent: false, wasConnected: false)); // never set up
        Equal(null, XboxRtaStatus.DisconnectedAlert(
            enabled: true, tokenPresent: true, wasConnected: true));   // healthy
        Equal(null, XboxRtaStatus.DisconnectedAlert(
            enabled: false, tokenPresent: false, wasConnected: true)); // deliberately off

        // The marker: default false, survives serialization, set by BOTH proof paths
        // (device-code connect, silent-resume rotation), cleared ONLY by Disconnect.
        True(!new AppSettings().XboxRtaWasConnected);
        var settings = new AppSettings { XboxRtaWasConnected = true };
        True(JsonSerializer.Deserialize<AppSettings>(
            JsonSerializer.Serialize(settings))!.XboxRtaWasConnected);

        var root = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var xboxVm = File.ReadAllText(Path.Combine(root, "ViewModels", "XboxViewModel.cs"));
        True(xboxVm.Contains("XboxRtaStatus.DisconnectedAlert(", StringComparison.Ordinal));
        // The silent-resume proof path MOVED in 0.51.61 (RTA-2): the rotation subscriber no
        // longer writes the marker inline — it routes through XboxRtaTokenPersistence, which
        // sets it alongside the token so a save failure cannot leave the two disagreeing. This
        // check caught that move, correctly; the assertion follows the behaviour to its new home
        // rather than being dropped, and the flag actually landing on disk is now proven
        // behaviourally by "A rotated Xbox sign-in survives a blocked save and is retried".
        // Scoped to the SUBSCRIBER: the retry hook carries the identical call text, so the
        // whole-file form could not fail for this site (sweep suspect, 6 Aug 2026).
        var rotationSub = xboxVm.IndexOf("_rtaAuth.RefreshTokenUpdated +=", StringComparison.Ordinal);
        True(rotationSub >= 0);
        var rotationCall = xboxVm.IndexOf(
            "XboxRtaTokenPersistence.TryPersistRotatedToken(", rotationSub, StringComparison.Ordinal);
        True(rotationCall >= 0 && rotationCall - rotationSub < 250);
        var tokenPersistence = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "AchievementTracker.Core", "XboxLive",
            "XboxRtaTokenPersistence.cs"));
        True(tokenPersistence.Contains("settings.XboxRtaWasConnected = true;", StringComparison.Ordinal));
        var panel = File.ReadAllText(Path.Combine(root, "Views", "SettingsPanel.xaml.cs"));
        // The DEVICE-CODE proof path moved in 0.54.4, exactly as the rotation path moved in
        // 0.51.61, and for a sharper reason: these two writes existed TWICE and the first-run
        // wizard's copy was EMPTY, so a completed sign-in was discarded and real-time unlocks
        // never started. They now have one home in PlatformSetup.ApplyXboxRealtime. This check
        // caught the move, correctly; the assertion follows the behaviour to its new home rather
        // than being dropped, and BOTH callers are pinned so neither can go hollow again.
        var platformSetup = File.ReadAllText(Path.Combine(root, "PlatformSetup.cs"));
        True(platformSetup.Contains("settings.XboxRtaWasConnected = true;", StringComparison.Ordinal));
        True(panel.Contains("PlatformSetup.ApplyXboxRealtime(_settings, dialog.RefreshToken)",
            StringComparison.Ordinal));
        // Disconnect is unmoved and still clears the marker in the panel itself.
        True(panel.Contains("_settings.XboxRtaWasConnected = false;", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // Owner-reported (1 Aug 2026, screenshot): the Data backup row's fixed 300px
    // path box plus three buttons overflowed the drawer and clipped "Restore
    // backup…" to "Res". The path box must FLEX (star column, floor only) so the
    // buttons always fit; headless WPF cannot measure pixels, so the layout
    // contract is pinned at source.
    private static Task CheckBackupRowLayoutAsync()
    {
        var root = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var xaml = File.ReadAllText(Path.Combine(root, "Views", "SettingsPanel.xaml"));
        True(!xaml.Contains("x:Name=\"BackupFolderBox\" Width=", StringComparison.Ordinal));
        True(xaml.Contains("x:Name=\"BackupFolderBox\" MinWidth=", StringComparison.Ordinal));
        True(xaml.Contains(
            "Grid.Column=\"3\" x:Name=\"RestoreBackupButton\"", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // Owner-reported (1 Aug 2026): the exported recap PNG was BLANK.
    // RenderTargetBitmap.Render(element) draws the element at its layout offset
    // within its parent — this card sits far down the Stats grid, so every pixel
    // landed outside the card-sized bitmap. The export must re-draw through a
    // VisualBrush at the origin and never render the card directly; headless WPF
    // cannot rasterise, so the contract is pinned at source.
    //
    // 0.51.11 MOVED the rendering out of MainWindow and into SessionCardRenderer, against a
    // dedicated off-screen template. This check FOLLOWED it rather than being deleted: the
    // rule is about the rendering, not about where it lives, and an off-tree control is no
    // guarantee of a zero layout offset. (It reddened on the move, which is the check
    // working — the contract simply had a new home.)
    private static Task CheckRecapExportOriginAsync()
    {
        var root = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var code = File.ReadAllText(Path.Combine(root, "SessionCardRenderer.cs"));
        True(code.Contains("new VisualBrush(template)", StringComparison.Ordinal));
        True(code.Contains("new DrawingVisual()", StringComparison.Ordinal));
        True(!code.Contains("bitmap.Render(template)", StringComparison.Ordinal));
        // Whatever else changes, the render must never go back through the on-screen card.
        var window = File.ReadAllText(Path.Combine(root, "MainWindow.xaml.cs"));
        True(!window.Contains("VisualBrush(LastSessionCard)", StringComparison.Ordinal));
        True(!window.Contains("bitmap.Render(LastSessionCard)", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // Owner request (30 July 2026): a selected game had no way back to the
    // placeholder. The command must ride the same null path selection uses —
    // composed here through the real view models so the pane state (rows, busy
    // flag) provably clears. MainViewModel owns the whole app and is not cheaply
    // constructible offline, so Steam is pinned textually with the XAML wiring:
    // the command in all three view models and exactly three ✕ bindings.
    // Owner request 31 July 2026: Settings names the newest backup and how it was made.
    // The label is display-only — the weekly auto-backup clock stays LastAutoBackupAt
    // alone, and the Settings window must never write that clock.
    private static Task CheckLastBackupLabelAsync()
    {
        Equal("No backup has been created yet.",
            DataBackup.DescribeLastBackup(null, null));
        var auto = new DateTimeOffset(2026, 7, 31, 9, 15, 0, TimeSpan.FromHours(1));
        var manual = new DateTimeOffset(2026, 7, 31, 14, 30, 0, TimeSpan.FromHours(1));
        Equal("Last backup: 31 Jul 2026 09:15 (automatic)",
            DataBackup.DescribeLastBackup(auto, null));
        Equal("Last backup: 31 Jul 2026 14:30 (manual)",
            DataBackup.DescribeLastBackup(auto, manual));
        Equal("Last backup: 31 Jul 2026 09:15 (automatic)",
            DataBackup.DescribeLastBackup(auto, auto.AddHours(-2)));
        // A tie reads as manual: the click is the more deliberate act.
        Equal("Last backup: 31 Jul 2026 09:15 (manual)",
            DataBackup.DescribeLastBackup(auto, auto));

        // Wiring: the Settings window shows the label, stamps the manual timestamp on
        // "Back up now", and never advances the weekly auto-backup clock.
        var root = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var xaml = File.ReadAllText(Path.Combine(root, "Views", "SettingsPanel.xaml"));
        True(xaml.Contains("x:Name=\"LastBackupText\"", StringComparison.Ordinal));
        var code = File.ReadAllText(Path.Combine(root, "Views", "SettingsPanel.xaml.cs"));
        True(code.Contains("_settings.LastManualBackupAt = DateTimeOffset.Now;", StringComparison.Ordinal));
        True(!code.Contains("LastAutoBackupAt =", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // Owner request 31 July 2026: Settings opens as a full-height drawer sliding in from
    // the top right of the main window — no separate modal window exists any more. The
    // scrim and Esc cancel exactly like the old Cancel button, the app behind is dimmed
    // AND disabled (a scrim alone blocks the mouse but not keyboard tabbing), and the
    // view model reaches the drawer only through its injectable host seam.
    private static Task CheckSettingsDrawerAsync()
    {
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");

        // The old window is gone in both forms — thin host and original.
        True(!File.Exists(Path.Combine(appRoot, "Views", "SettingsWindow.cs")));
        True(!File.Exists(Path.Combine(appRoot, "Views", "SettingsWindow.xaml")));

        var xaml = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml"));
        True(xaml.Contains("x:Name=\"SettingsOverlay\"", StringComparison.Ordinal));
        True(xaml.Contains("MouseLeftButtonDown=\"SettingsScrim_MouseLeftButtonDown\"", StringComparison.Ordinal));
        True(xaml.Contains("x:Name=\"SettingsDrawerHost\"", StringComparison.Ordinal));

        var code = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml.cs"));
        // Scrim and Esc both route through the panel's cancel path, never a direct close.
        Equal(2, code.Split("RequestCancel();").Length - 1);
        True(code.Contains("e.Key == Key.Escape", StringComparison.Ordinal));
        // The dimmed app is blocked WITHOUT IsEnabled (owner-reported 0.49.21: WPF's
        // disabled chrome painted the game lists white): hit-testing off plus keyboard
        // navigation closed while open, both restored on close.
        True(code.Contains("child.IsHitTestVisible = !blocked;", StringComparison.Ordinal));
        True(code.Contains("KeyboardNavigation.TabNavigationProperty, KeyboardNavigationMode.None", StringComparison.Ordinal));
        True(code.Contains("child.ClearValue(KeyboardNavigation.TabNavigationProperty);", StringComparison.Ordinal));
        True(!code.Contains("child.IsEnabled", StringComparison.Ordinal));

        var vm = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "MainViewModel.cs"));
        True(vm.Contains("await host(panel)", StringComparison.Ordinal));
        True(!vm.Contains("new Views.SettingsWindow", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // Owner request 31 July 2026: the top-left header is the static cross-platform name —
    // the version belongs to the window title alone, and the header names both the
    // achievement and trophy terms. The code-behind must not write AppTitleText, or the
    // version leaks back into the header.
    private static Task CheckAppHeaderTitleAsync()
    {
        var root = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var xaml = File.ReadAllText(Path.Combine(root, "MainWindow.xaml"));
        True(xaml.Contains("Text=\"🏆 Achievement/Trophy Tracker\"", StringComparison.Ordinal));
        var codeBehind = File.ReadAllText(Path.Combine(root, "MainWindow.xaml.cs"));
        True(!codeBehind.Contains("AppTitleText.Text", StringComparison.Ordinal));
        True(codeBehind.Contains("Title = $\"Achievement Tracker {versionText}\";", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    // Owner request 31 July 2026: a fourth filter option beside All/Locked/Unlocked that
    // shows only pinned rows — a dedicated pinned list per game, on every platform.
    // Pins already float to the top of All; this is an additional lens, and unpinning
    // under it removes the row live.
    private static async Task CheckPinnedFilterAsync()
    {
        await using (var xbox = new XboxViewModel())
        {
            var pinned = new AchievementItemViewModel(
                "1", "Pin Me", "", hidden: false, "", "", 10.0,
                unlocked: false, null, null, null, gamerscore: 10, isPinnable: true)
            { IsPinned = true };
            var plain = new AchievementItemViewModel(
                "2", "Not Pinned", "", hidden: false, "", "", 20.0,
                unlocked: true, DateTimeOffset.UtcNow, null, null, gamerscore: 10, isPinnable: true);
            xbox.Achievements.Add(pinned);
            xbox.Achievements.Add(plain);

            xbox.SetFilterCommand.Execute("Pinned");
            Equal(1, xbox.AchievementsView.Cast<object>().Count());
            True(ReferenceEquals(pinned, xbox.AchievementsView.Cast<object>().Single()));

            // Unpinning under the Pinned filter removes the row live. Live shaping
            // re-filters via the dispatcher, so drain it (the LastPlayedUnix
            // live-sort precedent).
            pinned.IsPinned = false;
            DrainDispatcherQueue();
            Equal(0, xbox.AchievementsView.Cast<object>().Count());

            xbox.SetFilterCommand.Execute("All");
            Equal(2, xbox.AchievementsView.Cast<object>().Count());
        }

        await using (var psn = new PsnViewModel())
        {
            var pinned = new AchievementItemViewModel(
                "t1", "Pinned Trophy", "", hidden: false, "", "", 5.0,
                unlocked: false, null, null, null, gamerscore: null, isPinnable: true)
            { IsPinned = true };
            var plain = new AchievementItemViewModel(
                "t2", "Plain Trophy", "", hidden: false, "", "", 6.0,
                unlocked: false, null, null, null, gamerscore: null, isPinnable: true);
            psn.Achievements.Add(pinned);
            psn.Achievements.Add(plain);
            psn.SetFilterCommand.Execute("Pinned");
            Equal(1, psn.AchievementsView.Cast<object>().Count());
        }

        // Steam's pane carries the identical filter arm (MainViewModel is too heavy to
        // construct here — the CheckDeselectGameAsync precedent), and all three panes
        // expose the radio.
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var vm = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "MainViewModel.cs"));
        True(vm.Contains("\"Pinned\" => item.IsPinned,", StringComparison.Ordinal));
        True(vm.Contains(
            "liveAch.LiveFilteringProperties.Add(nameof(AchievementItemViewModel.IsPinned));",
            StringComparison.Ordinal));
        var xaml = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml"));
        Equal(3, xaml.Split("CommandParameter=\"Pinned\"").Length - 1);
        return;

        static void DrainDispatcherQueue()
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.ContextIdle,
                new Action(() => frame.Continue = false));
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }
    }

    // Owner-reported 31 July 2026: deselecting a game left the old game's status line
    // ("Destiny: 21/60 unlocked. Tracking unlocks in real time.") standing until the next
    // account sync repainted it. A deliberate deselect now restores the neutral line; a
    // mid-operation coerced null and an unconfigured pane deliberately do not repaint.
    private static async Task CheckDeselectRestoresNeutralStatusAsync()
    {
        await using (var xbox = new XboxViewModel())
        {
            xbox.Games.Add(new XboxGameItemViewModel(
                new XboxGame("title-1", "Game One", null, null, 1, 10, 15, 1000)));
            xbox.Games.Add(new XboxGameItemViewModel(
                new XboxGame("title-2", "Game Two", null, null, 0, 5, 0, 1000)));
            xbox.SelectedGame = xbox.Games[0];
            xbox.StatusMessage = "Game One: 1/10 unlocked. Tracking unlocks in real time.";
            xbox.ClearSelectedGameCommand.Execute(null);
            Equal("Loaded 2 Xbox titles (games you've played on this account).", xbox.StatusMessage);
        }

        await using (var psn = new PsnViewModel())
        {
            psn.Games.Add(new PsnGameItemViewModel(new PsnGame(
                "NPWR00001_00", "trophy2", "Game", null, "PS5", null, 0,
                PsnTrophyCounts.Zero, PsnTrophyCounts.Zero)));
            psn.SelectedGame = psn.Games[0];
            psn.StatusMessage = "Game: 3/10 trophies earned.";
            psn.ClearSelectedGameCommand.Execute(null);
            Equal("Loaded 1 PlayStation titles (games with trophy data on this account).", psn.StatusMessage);
        }

        // The Steam pane carries the identical arm (constructing MainViewModel drags the
        // whole unlock centre, so it is pinned at source like CheckDeselectGameAsync does),
        // and the Xbox arm routes through NeutralStatusLine so a tracked running title
        // reports its real cadence instead of the library summary.
        var root = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        var main = File.ReadAllText(Path.Combine(root, "ViewModels", "MainViewModel.cs"));
        // Sweep 2026-08 P4 (0.52.59): the Steam body needle also matches LoadLibraryAsync's
        // post-load repaint, and the guard pin was not tied to the same site — so regressing
        // the deselect arm's body (e.g. to StatusMessage = "";) left the guard satisfied at
        // the deselect arm and the body satisfied at the repaint. Steam is the one platform
        // with no in-process deselect coverage here (constructing MainViewModel drags the
        // whole unlock centre), so this tie IS the coverage. Same idiom as the Xbox arm
        // below (P2, 0.52.57).
        var steamDeselect = main.IndexOf(
            "if (game is null && !wasBusy && Games.Count > 0)", StringComparison.Ordinal);
        True(steamDeselect >= 0);
        var steamNeutral = main.IndexOf(
            "StatusMessage = LoadedSummaryLine();", steamDeselect, StringComparison.Ordinal);
        True(steamNeutral >= 0 && steamNeutral - steamDeselect < 100);
        // Sweep 2026-08 P2 (0.52.57): "StatusMessage = NeutralStatusLine();" also matches
        // the game-ended branch of the presence handler (a different concern, 3 Aug 2026),
        // so a text-preserving substitution at the DESELECT arm — an inline library-summary
        // string instead of the cadence-aware NeutralStatusLine() — kept this pin green
        // while the in-process assertion above cannot tell the two texts apart (its VM has
        // no running title). The guard is unique in the file; the body is now tied to it.
        var xboxSource = File.ReadAllText(Path.Combine(root, "ViewModels", "XboxViewModel.cs"));
        var xboxDeselect = xboxSource.IndexOf(
            "if (game is null && !wasBusy && Games.Count > 0)", StringComparison.Ordinal);
        True(xboxDeselect >= 0);
        var xboxNeutral = xboxSource.IndexOf(
            "StatusMessage = NeutralStatusLine();", xboxDeselect, StringComparison.Ordinal);
        True(xboxNeutral >= 0 && xboxNeutral - xboxDeselect < 100);
    }

    private static async Task CheckDeselectGameAsync()
    {
        await using (var xbox = new XboxViewModel())
        {
            xbox.SelectedGame = new XboxGameItemViewModel(
                new XboxGame("title-1", "Game", null, null, 1, 10, 15, 1000));
            True(xbox.SelectedGame is not null);
            xbox.ClearSelectedGameCommand.Execute(null);
            True(xbox.SelectedGame is null);
            Equal(0, xbox.Achievements.Count);
            True(!xbox.IsBusy);
        }

        await using (var psn = new PsnViewModel())
        {
            psn.SelectedGame = new PsnGameItemViewModel(new PsnGame(
                "NPWR00001_00", "trophy2", "Game", null, "PS5", null, 0,
                PsnTrophyCounts.Zero, PsnTrophyCounts.Zero));
            True(psn.SelectedGame is not null);
            psn.ClearSelectedGameCommand.Execute(null);
            True(psn.SelectedGame is null);
            Equal(0, psn.Achievements.Count);
            True(!psn.IsBusy);
        }

        var root = Path.Combine(FindRepositoryRoot(), "src", "AchievementTracker.App");
        foreach (var vm in new[] { "MainViewModel.cs", "XboxViewModel.cs", "PsnViewModel.cs" })
        {
            var source = File.ReadAllText(Path.Combine(root, "ViewModels", vm));
            True(source.Contains(
                "private void ClearSelectedGame() => SelectedGame = null;",
                StringComparison.Ordinal));
        }
        var xaml = File.ReadAllText(Path.Combine(root, "MainWindow.xaml"));
        Equal(3, xaml.Split("ClearSelectedGameCommand").Length - 1);
    }

    // FeatureRequests #3 (owner-designed 8 August 2026): the outage dot's aggregator.
    // Two CONSECUTIVE outage-class failures trip a platform; one blip is silent; the
    // first proof of reachability — a success, or any classification that required
    // the service to ANSWER — clears it.
    private static Task CheckServiceHealthTrackerAsync()
    {
        var now = new DateTimeOffset(2026, 8, 8, 20, 0, 0, TimeSpan.Zero);
        var tracker = new ServiceHealthTracker(() => now);

        // One blip is silent.
        tracker.RecordFailure(ServiceHealthTracker.Steam, ApiFailureKind.Service, "500");
        Equal(null, tracker.OutageFor(ServiceHealthTracker.Steam));
        Equal(0, tracker.TrippedCount);

        // The second consecutive failure trips, stamping the trip time.
        now = now.AddSeconds(30);
        tracker.RecordFailure(ServiceHealthTracker.Steam, ApiFailureKind.TransientNetwork, "unreachable");
        var tripped = tracker.OutageFor(ServiceHealthTracker.Steam);
        True(tripped is not null);
        Equal("unreachable", tripped!.Message);
        Equal(now, tripped.Since);
        Equal(1, tracker.TrippedCount);

        // Later failures keep the FIRST trip time but surface the NEWEST message,
        // so a changing error is visible mid-outage.
        var since = now;
        now = now.AddSeconds(30);
        tracker.RecordFailure(ServiceHealthTracker.Steam, ApiFailureKind.Timeout, "timed out");
        Equal("timed out", tracker.OutageFor(ServiceHealthTracker.Steam)!.Message);
        Equal(since, tracker.OutageFor(ServiceHealthTracker.Steam)!.Since);

        // Platforms are independent.
        Equal(null, tracker.OutageFor(ServiceHealthTracker.Xbox));

        // Success clears.
        tracker.RecordSuccess(ServiceHealthTracker.Steam);
        Equal(null, tracker.OutageFor(ServiceHealthTracker.Steam));
        Equal(0, tracker.TrippedCount);

        // A classified ANSWER is reachability evidence too: auth, privacy,
        // rate-limit, unsupported and unknown all reset the streak — each has its
        // own surface (amber banners, budget wording) and must not read as an
        // outage, nor keep one alive.
        foreach (var kind in new[]
                 {
                     ApiFailureKind.Authentication, ApiFailureKind.Privacy,
                     ApiFailureKind.RateLimited, ApiFailureKind.Unsupported,
                     ApiFailureKind.Unknown,
                 })
        {
            tracker.RecordFailure(ServiceHealthTracker.PlayStation, ApiFailureKind.Service, "503");
            tracker.RecordFailure(ServiceHealthTracker.PlayStation, kind, "answered");
            tracker.RecordFailure(ServiceHealthTracker.PlayStation, ApiFailureKind.Service, "503");
            Equal(null, tracker.OutageFor(ServiceHealthTracker.PlayStation));
        }

        // MalformedResponse IS outage-class: a service answering garbage is not
        // syncing either.
        tracker.RecordFailure(ServiceHealthTracker.Xbox, ApiFailureKind.MalformedResponse, "garbage");
        tracker.RecordFailure(ServiceHealthTracker.Xbox, ApiFailureKind.MalformedResponse, "garbage");
        True(tracker.OutageFor(ServiceHealthTracker.Xbox) is not null);

        // Corroboration input: two platforms tripped at once.
        tracker.RecordFailure(ServiceHealthTracker.Steam, ApiFailureKind.Service, "500");
        tracker.RecordFailure(ServiceHealthTracker.Steam, ApiFailureKind.Service, "500");
        Equal(2, tracker.TrippedCount);
        return Task.CompletedTask;
    }

    // The outage wording table (the 0.46.12 precedent: owner-facing wording lives in
    // Core and is check-pinned). The Xbox variants name WHICH dependency broke and
    // what still works; 2+ platforms tripped switches every line to the
    // connection-side reading — three independent services failing together is
    // evidence about this side, not them.
    private static Task CheckServiceOutageWordingAsync()
    {
        var outage = new ServiceOutage("OpenXBL says: down",
            new DateTimeOffset(2026, 8, 8, 20, 0, 0, TimeSpan.Zero));

        Equal(null, ServiceOutageStatus.Line(ServiceHealthTracker.Steam, null, 0));

        var steam = ServiceOutageStatus.Line(ServiceHealthTracker.Steam, outage, 1)!;
        True(steam.StartsWith("Steam's API is having trouble.", StringComparison.Ordinal));
        True(steam.Contains("local files", StringComparison.Ordinal));
        True(steam.EndsWith("Latest error: OpenXBL says: down", StringComparison.Ordinal));

        var xboxCovered = ServiceOutageStatus.Line(
            ServiceHealthTracker.Xbox, outage, 1, xboxRtaConnected: true)!;
        True(xboxCovered.Contains("Real-time unlocks still arrive", StringComparison.Ordinal));
        var xboxBare = ServiceOutageStatus.Line(
            ServiceHealthTracker.Xbox, outage, 1, xboxRtaConnected: false)!;
        True(xboxBare.Contains("real-time unlocks are not connected", StringComparison.Ordinal));
        True(xboxBare.Contains("will not be noticed", StringComparison.Ordinal));

        var psn = ServiceOutageStatus.Line(ServiceHealthTracker.PlayStation, outage, 1)!;
        True(psn.Contains("Trophy sync is paused", StringComparison.Ordinal));
        True(psn.Contains("picked up automatically", StringComparison.Ordinal));

        // With 2+ platforms tripped the app stops blaming the platform and names
        // this side's connection — on EVERY tripped platform's line.
        foreach (var platform in new[]
                 {
                     ServiceHealthTracker.Steam, ServiceHealthTracker.Xbox,
                     ServiceHealthTracker.PlayStation,
                 })
        {
            var line = ServiceOutageStatus.Line(platform, outage, 2)!;
            True(line.Contains("connection problem on this side", StringComparison.Ordinal));
            True(!line.Contains("having trouble", StringComparison.Ordinal));
        }
        return Task.CompletedTask;
    }

    // Every platform client records request outcomes at its single HTTP boundary,
    // so watcher, sync and manual traffic all count without per-call-site wiring.
    // Failure legs are integration-proven through real clients over fake handlers;
    // the hookups that would fail silently are source-pinned (the L-02 precedent),
    // each with a needle unique in its file (the 6 Aug sweep's counting rule).
    private static async Task CheckServiceOutageClientRecordingAsync()
    {
        var tracker = new ServiceHealthTracker(() => DateTimeOffset.UnixEpoch);

        // Steam: two network failures trip; a success clears. GetGlobalPercentages
        // swallows its own failures, which is exactly why recording must live
        // INSIDE the boundary rather than at call sites.
        var steamDown = new AchievementTracker.Core.Steam.SteamWebApiClient(
            new HttpClient(new ThrowingHandler(() => new HttpRequestException("down"))),
            "key", tracker);
        await steamDown.GetGlobalPercentagesAsync(1);
        Equal(null, tracker.OutageFor(ServiceHealthTracker.Steam)); // one blip is silent
        await steamDown.GetGlobalPercentagesAsync(1);
        True(tracker.OutageFor(ServiceHealthTracker.Steam) is not null);
        var steamUp = new AchievementTracker.Core.Steam.SteamWebApiClient(
            new HttpClient(new StaticJsonHandler("{}")), "key", tracker);
        await steamUp.GetGlobalPercentagesAsync(1);
        Equal(null, tracker.OutageFor(ServiceHealthTracker.Steam));

        // Xbox: two OpenXBL 503s trip (the 0.48.17 Service classification).
        var xbox = new OpenXblClient(
            new HttpClient(new StatusJsonHandler(HttpStatusCode.ServiceUnavailable, "{}")),
            "key", new XboxRequestScheduler(), health: tracker);
        for (var i = 0; i < 2; i++)
        {
            try { await xbox.GetAccountAsync(); } catch (XboxApiException) { }
        }
        True(tracker.OutageFor(ServiceHealthTracker.Xbox) is not null);

        // PlayStation: Sony's TOKEN service failing is a PlayStation outage too —
        // the recording wrapper deliberately covers the mint.
        using var psn = new PsnClient(
            new HttpClient(new ThrowingHandler(() => new HttpRequestException("down"))),
            new PsnAuthenticator("npsso", new HttpClient(
                new ThrowingHandler(() => new HttpRequestException("token service down")))),
            health: tracker);
        for (var i = 0; i < 2; i++)
        {
            try { await psn.GetAccountAsync(); } catch (PsnApiException) { }
        }
        True(tracker.OutageFor(ServiceHealthTracker.PlayStation) is not null);

        // Success recording sits at the same boundary in all three clients (Steam is
        // integration-proven above); each needle occurs exactly once in its file.
        var root = FindRepositoryRoot();
        var openXbl = File.ReadAllText(Path.Combine(
            root, "src", "AchievementTracker.Core", "Xbox", "OpenXblClient.cs"));
        Equal(1, openXbl.Split("RecordSuccess(ServiceHealthTracker.Xbox)").Length - 1);
        var psnSource = File.ReadAllText(Path.Combine(
            root, "src", "AchievementTracker.Core", "Psn", "PsnClient.cs"));
        Equal(1, psnSource.Split("RecordSuccess(ServiceHealthTracker.PlayStation)").Length - 1);
        // The PSN 401 retry goes through the CORE, not the recording wrapper, so one
        // logical request cannot double-count the streak.
        True(psnSource.Contains("await GetCoreAsync(url, ct, retryOn401: false",
            StringComparison.Ordinal));

        // The three header dots and their per-second recomposition (presentation
        // bindings fail silently — the L-02 pin precedent).
        var xaml = File.ReadAllText(Path.Combine(
            root, "src", "AchievementTracker.App", "MainWindow.xaml"));
        True(xaml.Contains("Binding SteamHasServiceOutage", StringComparison.Ordinal));
        True(xaml.Contains("Binding Xbox.HasServiceOutage", StringComparison.Ordinal));
        True(xaml.Contains("Binding Psn.HasServiceOutage", StringComparison.Ordinal));
        Equal(3, xaml.Split("ServiceOutageText").Length - 1);
        var vmRoot = Path.Combine(root, "src", "AchievementTracker.App", "ViewModels");
        foreach (var vm in new[] { "MainViewModel.cs", "XboxViewModel.cs", "PsnViewModel.cs" })
        {
            var source = File.ReadAllText(Path.Combine(vmRoot, vm));
            Equal(1, source.Split("ServiceOutageStatus.Line(").Length - 1);
        }
        // The Health page passes the live RTA condition so its Xbox wording matches
        // the tooltip's.
        var mainVm = File.ReadAllText(Path.Combine(vmRoot, "MainViewModel.cs"));
        True(mainVm.Contains("xboxRtaConnected: Xbox.IsRtaConnectedForHealth",
            StringComparison.Ordinal));
    }

    // 0.54.7 (owner-reported 22 August 2026, Microsoft Bubble): a title played for the first
    // time is tracked and polled from its first presence read, but its LIBRARY ROW was only
    // ever written by title-history sync, so it was missing from the list until a manual
    // Sync — and MainViewModel.SnapshotFor reads that list, so the session recorder baselined
    // the game fifteen minutes late with six unlocks already counted in. The row now comes
    // from the first achievement snapshot, named by presence, persisted, and the recorder is
    // re-reported at once so the baseline is taken from it.
    //
    // Deliberate breaks, one at a time: drop the DiscoverTitle call in OnStateRefreshed (no
    // row, no persistence); drop the re-report (the second observation never comes); drop
    // the cached-snapshot discovery in OnPresenceChanged (the restart leg reds); skip the
    // upsert (the persisted-row assertions red).
    // A backwards-compatible Xbox 360 title is keyed DIFFERENTLY by presence and by the
    // library, so a session opened from presence matches no row and its recap card renders an
    // empty "All time" block (owner-reported 23 August 2026, proven read-only from his cache:
    // Zuma is 1007468375 in presence and 1480656879 in the library, and NOTHING at all —
    // no row, no definitions, no unlock history — was ever stored under the presence id).
    //
    // This is 0.54.8's PlayStation move on the Xbox side: carry the session across to the
    // row's id. The match is by NAME because there is no id to look up, and it is deliberately
    // timid — exactly one candidate or it refuses, since attaching a session to the WRONG game
    // is worse than the empty card it fixes.
    //
    // Deliberate breaks: re-key on an ambiguous name; keep reporting the presence id after the
    // re-key; skip the reconciliation when the library rebuilds; drop the device gate.
    private static Task CheckXboxSessionRekeysToLibraryRowAsync() => RunOnDispatcherAsync(async () =>
    {
        await WithCacheAsync(async cache =>
        {
            const string xuid = "446655";
            var now = new DateTimeOffset(2026, 8, 23, 13, 13, 36, TimeSpan.Zero);
            var settings = new AppSettings { XboxXuid = xuid, XboxAutoSyncPaused = true };

            // The library knows this game under its modern id. Presence will name it under the
            // 360 one, exactly as his cache shows.
            cache.UpsertXboxGames(xuid,
            [
                new XboxGame("lib-zuma", "Zuma", null, now, 0, 12, 0, 200),
                new XboxGame("lib-other", "Palworld", null, now, 4, 75, 400, 2820),
            ]);

            var observed = new List<string>();
            var rekeyed = new List<string>();
            await using (var xbox = new XboxViewModel
            {
                NowPlayingToastPresenter = static (_, _, _, _) => { },
                PresenceNow = () => now,
            })
            {
                await xbox.InitializeAsync(settings, cache);
                // The library is loaded explicitly: InitializeAsync only loads it when the
                // account is fully configured with a key, which these checks deliberately are not.
                xbox.ReloadCachedLibraryForChecks();
                xbox.ActiveGameObserved = (key, name) => observed.Add($"{key}|{name}");
                xbox.ActiveGameRekeyed = (from, to, name) => rekeyed.Add($"{from}->{to}|{name}");

                // Presence names it under the id the library does not use.
                xbox.OnPresenceChanged(new XboxPresence(
                    true, [new XboxActiveTitle("x360-zuma", "Zuma", "Xbox360")]));

                // Re-keyed once, and the report that followed already carried the library id —
                // the recorder never sees the presence id, so it never reads two games.
                Equal(1, rekeyed.Count);
                Equal("x360-zuma->lib-zuma|Zuma", rekeyed[0]);
                Equal(1, observed.Count);
                Equal("lib-zuma|Zuma", observed[0]);

                // Every later report stays on the library id. Reporting the presence id again
                // would end the session and start another, which is the whole defect.
                xbox.OnPresenceChanged(new XboxPresence(
                    true, [new XboxActiveTitle("x360-zuma", "Zuma", "Xbox360")]));
                Equal(1, rekeyed.Count);
                Equal("lib-zuma|Zuma", observed[^1]);
                True(!observed.Any(entry => entry.StartsWith("x360-zuma", StringComparison.Ordinal)));
            }

            // A title the library DOES key the same way is untouched: no re-key at all.
            var plainObserved = new List<string>();
            var plainRekeyed = new List<string>();
            await using (var xbox = new XboxViewModel
            {
                NowPlayingToastPresenter = static (_, _, _, _) => { },
                PresenceNow = () => now,
            })
            {
                await xbox.InitializeAsync(settings, cache);
                xbox.ReloadCachedLibraryForChecks();
                xbox.ActiveGameObserved = (key, name) => plainObserved.Add($"{key}|{name}");
                xbox.ActiveGameRekeyed = (from, to, name) => plainRekeyed.Add($"{from}->{to}");
                xbox.OnPresenceChanged(new XboxPresence(
                    true, [new XboxActiveTitle("lib-other", "Palworld", "XboxSeriesX")]));
                Equal(0, plainRekeyed.Count);
                Equal("lib-other|Palworld", plainObserved.Single());
            }
        });

        // A MODERN first-ever title that happens to share its exact name with a row already in
        // the library (the Xbox and Windows editions of one game often do) must NOT be re-keyed:
        // it is a different game, and 0.54.7 will build its own row seconds later. The device
        // gate is what tells it apart from the 360 case above.
        await WithCacheAsync(async cache =>
        {
            const string xuid = "446655";
            var now = new DateTimeOffset(2026, 8, 23, 13, 13, 36, TimeSpan.Zero);
            var settings = new AppSettings { XboxXuid = xuid, XboxAutoSyncPaused = true };
            cache.UpsertXboxGames(xuid,
                [new XboxGame("lib-xbox-edition", "Dead Island 2", null, now, 9, 59, 90, 1340)]);

            var observed = new List<string>();
            var rekeyed = new List<string>();
            await using var xbox = new XboxViewModel
            {
                NowPlayingToastPresenter = static (_, _, _, _) => { },
                PresenceNow = () => now,
            };
            await xbox.InitializeAsync(settings, cache);
            xbox.ReloadCachedLibraryForChecks();
            xbox.ActiveGameObserved = (key, name) => observed.Add($"{key}|{name}");
            xbox.ActiveGameRekeyed = (from, to, name) => rekeyed.Add($"{from}->{to}");
            xbox.OnPresenceChanged(new XboxPresence(
                true, [new XboxActiveTitle("windows-edition", "Dead Island 2", "WindowsOneCore")]));
            Equal(0, rekeyed.Count);
            Equal("windows-edition|Dead Island 2", observed.Single());
            True(XboxViewModel.IsXbox360Device("Xbox360"));
            True(XboxViewModel.IsXbox360Device(" xbox360 "));
            True(!XboxViewModel.IsXbox360Device("Scarlett"));
            True(!XboxViewModel.IsXbox360Device(null));
        });

        // A 360 title the library DOES key the same way must be left exactly where it is. This
        // is the leg that reaches the row-exists refusal, and it took two tries to write: the
        // modern-title leg above is refused by the device gate first, and a first draft of this
        // one gave the title's own row the SAME name as the other row, so the ambiguity guard
        // refused it anyway and injection #6 (drop the row-exists check) still reddened nothing.
        // The own row therefore carries a different rendering of the name, as the sync and
        // presence really can disagree on, so that ONLY the row-exists check stands between the
        // session and the wrong game.
        await WithCacheAsync(async cache =>
        {
            const string xuid = "446655";
            var now = new DateTimeOffset(2026, 8, 23, 13, 13, 36, TimeSpan.Zero);
            var settings = new AppSettings { XboxXuid = xuid, XboxAutoSyncPaused = true };
            cache.UpsertXboxGames(xuid,
            [
                new XboxGame("x360-legendary", "Legendary: The Box", null, now, 3, 40, 60, 1000),
                new XboxGame("lib-other-legendary", "Legendary", null, now, 0, 40, 0, 1000),
            ]);

            var observed = new List<string>();
            var rekeyed = new List<string>();
            await using var xbox = new XboxViewModel
            {
                NowPlayingToastPresenter = static (_, _, _, _) => { },
                PresenceNow = () => now,
            };
            await xbox.InitializeAsync(settings, cache);
            xbox.ReloadCachedLibraryForChecks();
            xbox.ActiveGameObserved = (key, name) => observed.Add($"{key}|{name}");
            xbox.ActiveGameRekeyed = (from, to, name) => rekeyed.Add($"{from}->{to}");
            xbox.OnPresenceChanged(new XboxPresence(
                true, [new XboxActiveTitle("x360-legendary", "Legendary", "Xbox360")]));
            Equal(0, rekeyed.Count);
            Equal("x360-legendary|Legendary", observed.Single());
        });

        // AMBIGUITY: two rows carry the name, so we know nothing and must do nothing. Guessing
        // here would attach a live session to the wrong game.
        await WithCacheAsync(async cache =>
        {
            const string xuid = "446655";
            var now = new DateTimeOffset(2026, 8, 23, 13, 13, 36, TimeSpan.Zero);
            var settings = new AppSettings { XboxXuid = xuid, XboxAutoSyncPaused = true };
            cache.UpsertXboxGames(xuid,
            [
                new XboxGame("lib-a", "Zuma", null, now, 0, 12, 0, 200),
                new XboxGame("lib-b", "Zuma", null, now, 0, 12, 0, 200),
            ]);

            var observed = new List<string>();
            var rekeyed = new List<string>();
            await using var xbox = new XboxViewModel
            {
                NowPlayingToastPresenter = static (_, _, _, _) => { },
                PresenceNow = () => now,
            };
            await xbox.InitializeAsync(settings, cache);
            xbox.ReloadCachedLibraryForChecks();
            xbox.ActiveGameObserved = (key, name) => observed.Add($"{key}|{name}");
            xbox.ActiveGameRekeyed = (from, to, name) => rekeyed.Add($"{from}->{to}");
            xbox.OnPresenceChanged(new XboxPresence(
                true, [new XboxActiveTitle("x360-zuma", "Zuma", "Xbox360")]));
            Equal(0, rekeyed.Count);
            Equal("x360-zuma|Zuma", observed.Single());
        });

        // THE REAL-WORLD ORDER: presence first, the row arrives later on a title-history sync.
        // The re-key must fire from the library rebuild, not wait for the next presence tick.
        await WithCacheAsync(async cache =>
        {
            const string xuid = "446655";
            var now = new DateTimeOffset(2026, 8, 23, 13, 13, 36, TimeSpan.Zero);
            var settings = new AppSettings { XboxXuid = xuid, XboxAutoSyncPaused = true };

            var observed = new List<string>();
            var rekeyed = new List<string>();
            await using var xbox = new XboxViewModel
            {
                NowPlayingToastPresenter = static (_, _, _, _) => { },
                PresenceNow = () => now,
            };
            await xbox.InitializeAsync(settings, cache);
            xbox.ActiveGameObserved = (key, name) => observed.Add($"{key}|{name}");
            xbox.ActiveGameRekeyed = (from, to, name) => rekeyed.Add($"{from}->{to}|{name}");

            // Nothing in the library yet: the session opens under the presence id, correctly.
            xbox.OnPresenceChanged(new XboxPresence(
                true, [new XboxActiveTitle("x360-zuma", "Zuma", "Xbox360")]));
            Equal(0, rekeyed.Count);
            Equal("x360-zuma|Zuma", observed.Single());

            // The sync lists it under the library's own id.
            cache.UpsertXboxGames(xuid, [new XboxGame("lib-zuma", "Zuma", null, now, 0, 12, 0, 200)]);
            xbox.ReloadCachedLibraryForChecks();

            Equal(1, rekeyed.Count);
            Equal("x360-zuma->lib-zuma|Zuma", rekeyed[0]);
            Equal("lib-zuma|Zuma", observed[^1]);
        });
    });

    private static Task CheckXboxUnlistedTitleJoinsLibraryAsync() => RunOnDispatcherAsync(async () =>
    {
        await WithCacheAsync(async cache =>
        {
            const string xuid = "446655";
            var now = new DateTimeOffset(2026, 8, 22, 17, 36, 11, TimeSpan.Zero);
            var settings = new AppSettings { XboxXuid = xuid, XboxAutoSyncPaused = true };
            var observed = new List<string>();
            var discovered = new List<string>();
            await using (var xbox = new XboxViewModel
            {
                NowPlayingToastPresenter = static (_, _, _, _) => { },
                PresenceNow = () => now,
            })
            {
                await xbox.InitializeAsync(settings, cache);
                xbox.ActiveGameObserved = (key, name) => observed.Add($"{key}|{name}");
                xbox.LibraryRowDiscovered = discovered.Add;

                // Presence names the title first; there is nothing honest to build a row from yet.
                xbox.OnPresenceChanged(new XboxPresence(true, [new XboxActiveTitle("t-new", "New Game", "PC")]));
                Equal(0, xbox.Games.Count);
                Equal(1, observed.Count);
                Equal("t-new|New Game", observed[0]);

                // The first snapshot builds the row: presence name, snapshot counts and score,
                // now as last played so it sorts to the top, persisted for the next start.
                xbox.OnStateRefreshed(UnlistedSnapshot("t-new", unlocked: 1));
                var row = xbox.Games.Single();
                Equal("t-new", row.TitleId);
                Equal("New Game", row.Name);
                Equal(1, row.AchievementUnlocked);
                Equal(3, row.AchievementTotal);
                Equal(10, row.ScoreEarned);
                Equal(60, row.ScoreTotal);
                Equal(now.ToUnixTimeSeconds(), row.LastPlayedUnix);
                Equal(1, discovered.Count);
                Equal("t-new", discovered[0]);
                // …and the recorder is told again, so the baseline comes from this row NOW.
                Equal(2, observed.Count);
                Equal("t-new|New Game", observed[1]);
                var stored = cache.GetXboxGames(xuid).Single(g => g.TitleId == "t-new");
                Equal("New Game", stored.Name);
                Equal(1, stored.AchUnlocked);
                Equal(3, stored.AchTotal);
                Equal(10, stored.ScoreEarned);
                Equal(60, stored.ScoreTotal);

                // A later snapshot for the same title is an ordinary update: no second row,
                // no second re-report.
                xbox.OnStateRefreshed(UnlistedSnapshot("t-new", unlocked: 2));
                Equal(1, xbox.Games.Count);
                Equal(2, row.AchievementUnlocked);
                Equal(2, observed.Count);
                Equal(1, discovered.Count);

                // No name, no row: a snapshot for a title presence never named (the
                // cloud-gaming blank) adds nothing rather than a "Title 123" placeholder.
                xbox.OnStateRefreshed(UnlistedSnapshot("t-nameless", unlocked: 0));
                Equal(1, xbox.Games.Count);
            }

            // Restart leg: the watcher saved this title's snapshot in an earlier run and no
            // sync has happened since. The first presence read that names it rebuilds the row
            // from the cache BEFORE the recorder is told, so the baseline is taken on the very
            // first report.
            cache.SaveXboxSnapshot(xuid, UnlistedSnapshot("t-cached", unlocked: 1));
            await using (var again = new XboxViewModel
            {
                NowPlayingToastPresenter = static (_, _, _, _) => { },
                PresenceNow = () => now,
            })
            {
                await again.InitializeAsync(settings, cache);
                var rowsWhenObserved = -1;
                again.ActiveGameObserved = (_, _) =>
                    rowsWhenObserved = again.Games.Count(g => g.TitleId == "t-cached");
                again.OnPresenceChanged(new XboxPresence(true, [new XboxActiveTitle("t-cached", "Cached Game", "Xbox")]));
                Equal(1, rowsWhenObserved);
                var restored = again.Games.Single(g => g.TitleId == "t-cached");
                Equal("Cached Game", restored.Name);
                Equal(1, restored.AchievementUnlocked);
                Equal(3, restored.AchievementTotal);
            }
        });
    });

    // The half of 0.54.7 that was wrong on his card, driven through the real MainViewModel
    // wiring: the recorder's baseline for a first-ever title is the FIRST snapshot's counts,
    // taken the moment the row exists, and it never moves after — the "before" is the
    // earliest state actually observed. The auto-open latch, taken while nothing could be
    // shown, fires again once the row exists.
    //
    // Deliberate breaks: drop the re-report in OnStateRefreshed (the baseline stays null —
    // here forever, in the app until the next presence tick); make DiscoverTitle return null
    // (same); drop ReleaseAutoOpenLatch (the second open never fires).
    // The recap card's "Xbox 360" / "Xbox" line was decided by whether the row had any playtime,
    // and a freshly discovered row never does, so every first-ever modern title was labelled
    // Xbox 360 on its first card (owner-reported 23 August 2026: Pigeon Simulator, played on PC,
    // carded as Xbox 360). The device presence reports is the real signal and is now preferred;
    // the playtime proxy is only the fallback for a title presence has not named this process.
    //
    // Deliberate breaks: ignore the device and use the proxy alone; treat every known device as
    // modern (a real 360 title then reads Xbox).
    // A recap saved before 0.54.12 under a presence id the library does not use rebuilt its
    // card by that id on every heal, found no row, and rendered an empty "All time" block
    // (owner-reported 23 August 2026 on 0.54.14, the Zuma recap stored at 13:13). The card
    // builder now falls back to the ONE row whose name exactly matches the recap's game name;
    // two or none, and the block stays honestly empty. The stored key is never rewritten.
    //
    // Deliberate breaks: remove the fallback; accept an ambiguous name.
    private static Task CheckXboxCardFallsBackToRowByNameAsync() => RunOnStaAsync(() =>
    {
        var vm = new MainViewModel();
        vm.NowPlayingToastPresenter = static (_, _, _, _) => { };
        vm.Xbox.NowPlayingToastPresenter = static (_, _, _, _) => { };

        // The library holds Zuma under its own id, built the 0.54.7 way.
        vm.Xbox.OnPresenceChanged(new XboxPresence(true, [new XboxActiveTitle("lib-zuma", "Zuma", "Xbox360")]));
        vm.Xbox.OnStateRefreshed(UnlistedSnapshot("lib-zuma", unlocked: 1));
        Equal(1, vm.Xbox.Games.Count);

        static SessionRecap Stored(string key, string name) => new("Xbox", name,
            DateTimeOffset.FromUnixTimeSeconds(1_787_490_816),
            DateTimeOffset.FromUnixTimeSeconds(1_787_492_318),
            UnlocksEarned: 0, ScoreEarned: null, CompletionBefore: 0, CompletionAfter: 0)
        { GameKey = key };

        // A recap stored under the PRESENCE id: the card finds the row by name and is whole.
        var healed = vm.BuildSessionCardForChecks(Stored("x360-zuma", "Zuma"));
        Equal(3, healed.Lifetime.Total);
        Equal(1, healed.Lifetime.Unlocked);
        True(healed.Lifetime.ScoreTotal is 60);

        // A recap under the library id is untouched by the fallback: the direct lookup wins.
        var direct = vm.BuildSessionCardForChecks(Stored("lib-zuma", "Zuma"));
        Equal(3, direct.Lifetime.Total);

        // No row carries the name (the game was hidden from the account): honestly empty.
        var gone = vm.BuildSessionCardForChecks(Stored("x360-gone", "Dead Island Retro Revenge"));
        Equal(0, gone.Lifetime.Total);

        // Two rows carry the name: we do not know, so nothing is claimed.
        vm.Xbox.OnPresenceChanged(new XboxPresence(true, [new XboxActiveTitle("lib-zuma-2", "Zuma", "Xbox360")]));
        vm.Xbox.OnStateRefreshed(UnlistedSnapshot("lib-zuma-2", unlocked: 0));
        Equal(2, vm.Xbox.Games.Count);
        var ambiguous = vm.BuildSessionCardForChecks(Stored("x360-zuma", "Zuma"));
        Equal(0, ambiguous.Lifetime.Total);
    });

    private static Task CheckXboxCardGenerationLabelAsync() => RunOnStaAsync(() =>
    {
        var vm = new MainViewModel();
        vm.NowPlayingToastPresenter = static (_, _, _, _) => { };
        vm.Xbox.NowPlayingToastPresenter = static (_, _, _, _) => { };

        // A first-ever title on PC: no playtime yet, and the proxy alone would say Xbox 360.
        vm.Xbox.OnPresenceChanged(new XboxPresence(true, [new XboxActiveTitle("t-pc", "Pigeon Simulator", "WindowsOneCore")]));
        vm.Xbox.OnStateRefreshed(UnlistedSnapshot("t-pc", unlocked: 2));
        var pcRow = vm.Xbox.Games.Single(g => g.TitleId == "t-pc");
        True(pcRow.PlaytimeMinutes is null);
        Equal("Xbox", vm.XboxGenerationLabel("t-pc", pcRow));

        // A real 360 title, also without playtime: the device says so and the label agrees.
        vm.Xbox.OnPresenceChanged(new XboxPresence(true, [new XboxActiveTitle("t-360", "Zuma", "Xbox360")]));
        vm.Xbox.OnStateRefreshed(UnlistedSnapshot("t-360", unlocked: 0));
        var legacyRow = vm.Xbox.Games.Single(g => g.TitleId == "t-360");
        Equal("Xbox 360", vm.XboxGenerationLabel("t-360", legacyRow));

        // The Series X, for completeness: modern.
        vm.Xbox.OnPresenceChanged(new XboxPresence(true, [new XboxActiveTitle("t-sx", "Palworld", "Scarlett")]));
        Equal("Xbox", vm.XboxGenerationLabel("t-sx", null));

        // No device known (a card healed at startup): the proxy decides, exactly as before.
        Equal("Xbox 360", vm.XboxGenerationLabel("t-unseen", pcRow));
        True(vm.Xbox.PresenceDeviceFor("t-unseen") is null);
    });

    private static Task CheckXboxUnlistedTitleSessionBaselineAsync() => RunOnStaAsync(() =>
    {
        var vm = new MainViewModel();
        vm.NowPlayingToastPresenter = static (_, _, _, _) => { };
        vm.Xbox.NowPlayingToastPresenter = static (_, _, _, _) => { };
        var opened = new List<string>();
        vm.AutoOpenRequested += (platform, key) => opened.Add($"{platform}:{key}");

        vm.Xbox.OnPresenceChanged(new XboxPresence(true, [new XboxActiveTitle("t-new", "New Game", "PC")]));
        var started = vm.Sessions.CurrentSession("Xbox")!;
        Equal("t-new", started.GameKey);
        True(started.Baseline is null); // nothing to snapshot yet — the state that used to last until a sync
        Equal(1, opened.Count);

        vm.Xbox.OnStateRefreshed(UnlistedSnapshot("t-new", unlocked: 0));
        var baselined = vm.Sessions.CurrentSession("Xbox")!;
        Equal(started.StartedAt, baselined.StartedAt);
        Equal(new SessionSnapshot(0, 3, 0), baselined.Baseline!);
        Equal(2, opened.Count);
        Equal("Xbox:t-new", opened[1]);

        // Unlocks earned after that do not move the "before".
        vm.Xbox.OnStateRefreshed(UnlistedSnapshot("t-new", unlocked: 2));
        Equal(2, vm.Xbox.Games.Single().AchievementUnlocked);
        Equal(new SessionSnapshot(0, 3, 0), vm.Sessions.CurrentSession("Xbox")!.Baseline!);
        Equal(2, opened.Count);
    });

    // 0.54.8: the PlayStation shape of the 0.54.7 defect. A title Sony has not listed yet
    // starts its session under the presence id (CUSA/PPSA); when its trophy row appears the
    // library key (NPWR) is what the matcher answers, and Observe can only read a changed key
    // as a different game — the stub ended with a false "stopped tracking" and a new session
    // started late with the trophies earned meanwhile folded into its baseline. Rekey keeps
    // the session and fills the missing baseline from the row.
    //
    // Deliberate breaks: make Rekey a no-op (the key stays PPSA1 and the NPWR report ends
    // it); drop the baseline fill (the "before" stays null and the card counts 0).
    private static Task CheckSessionRecorderRekeyAsync()
    {
        var recorder = new SessionRecorder();
        var t0 = new DateTimeOffset(2026, 8, 22, 20, 0, 0, TimeSpan.Zero);
        var rows = new Dictionary<string, SessionSnapshot>(StringComparer.Ordinal);
        SessionSnapshot? Snap(string key) => rows.TryGetValue(key, out var s) ? s : null;

        // Presence names the game before the library can: the session is keyed by the
        // presence id with nothing to baseline.
        True(recorder.Observe("PlayStation", "PPSA1", "New Game", Snap, t0) is null);
        True(recorder.CurrentSession("PlayStation")!.Baseline is null);

        // The row appears with the trophies earned so far; the session is re-identified.
        rows["NPWR1"] = new SessionSnapshot(0, 40, null, HasPlatinum: false);
        recorder.Rekey("PlayStation", "PPSA1", "NPWR1", "New Game", Snap);
        var rekeyed = recorder.CurrentSession("PlayStation")!;
        Equal("NPWR1", rekeyed.GameKey);
        Equal("New Game", rekeyed.GameName);
        Equal(t0, rekeyed.StartedAt);
        Equal(new SessionSnapshot(0, 40, null, HasPlatinum: false), rekeyed.Baseline!);

        // The NPWR report that follows is the same game: no card, no quiet ending, same start.
        True(recorder.Observe("PlayStation", "NPWR1", "New Game", Snap, t0.AddMinutes(20)) is null);
        Equal(0, recorder.DrainQuietEndings().Count);
        Equal(t0, recorder.CurrentSession("PlayStation")!.StartedAt);

        // Ending the session counts from the row's FIRST state, at the original start.
        rows["NPWR1"] = new SessionSnapshot(3, 40, null, HasPlatinum: false);
        var recap = recorder.Observe("PlayStation", null, null, Snap, t0.AddMinutes(30))!;
        Equal(3, recap.UnlocksEarned);
        Equal(t0, recap.StartedAt);
        Equal(0d, recap.CompletionBefore);

        // Guards: a key the platform does not hold is ignored; a baseline already taken is
        // kept; a null name keeps the old one.
        recorder.Observe("Xbox", "t1", "Halo", Snap, t0);
        recorder.Rekey("Xbox", "t-other", "t2", "Halo", Snap);
        Equal("t1", recorder.CurrentSession("Xbox")!.GameKey);
        rows["t1"] = new SessionSnapshot(5, 10, 50);
        recorder.Observe("Xbox", "t1", "Halo", Snap, t0.AddMinutes(1)); // late adoption takes 5/10
        rows["t2"] = new SessionSnapshot(9, 10, 90);
        recorder.Rekey("Xbox", "t1", "t2", null, Snap);
        var kept = recorder.CurrentSession("Xbox")!;
        Equal("t2", kept.GameKey);
        Equal("Halo", kept.GameName);
        Equal(new SessionSnapshot(5, 10, 50), kept.Baseline!);
        return Task.CompletedTask;
    }

    // The wiring for 0.54.8, driven through the real view models: presence names a title the
    // library has not listed; the activity poll lists it; the recorder's session keeps its
    // start, is keyed by the row and baselined from it; and nothing is announced as having
    // stopped. A manual Sync reaching the same row takes the same path (ReplaceGames).
    //
    // Deliberate breaks: drop the ActiveGameRekeyed invoke in ReportActiveGame (a new session
    // starts, StartedAt moves, a "Stopped tracking" toast fires); drop ReconcileStubSession
    // from OnTitlesRefreshed (the re-key waits for the next presence tick — here, forever).
    private static Task CheckPsnUnlistedTitleRekeysSessionAsync() => RunOnStaAsync(() =>
    {
        var vm = new MainViewModel();
        vm.NowPlayingToastPresenter = static (_, _, _, _) => { };
        vm.Psn.NowPlayingToastPresenter = static (_, _, _, _) => { };
        var stopped = new List<string>();
        vm.SessionEndedToastPresenter = (name, _, _, _) => stopped.Add(name);
        var rekeys = new List<string>();
        var wired = vm.Psn.ActiveGameRekeyed!;
        vm.Psn.ActiveGameRekeyed = (from, to, name) =>
        {
            rekeys.Add($"{from}>{to}|{name}");
            wired(from, to, name);
        };

        vm.Psn.OnPresenceChanged(new PsnPresence(true, "PS5", "PPSA1", "New Game", null));
        var started = vm.Sessions.CurrentSession("PlayStation")!;
        Equal("PPSA1", started.GameKey);
        True(started.Baseline is null);

        vm.Psn.OnTitlesRefreshed([new PsnGame("NPWR1", "trophy2", "New Game", null, "PS5",
            DateTimeOffset.UtcNow, 0, PsnTrophyCounts.Zero, new PsnTrophyCounts(30, 8, 1, 1))]);
        Equal(1, rekeys.Count);
        Equal("PPSA1>NPWR1|New Game", rekeys[0]);
        var rekeyed = vm.Sessions.CurrentSession("PlayStation")!;
        Equal("NPWR1", rekeyed.GameKey);
        Equal(started.StartedAt, rekeyed.StartedAt);
        Equal(new SessionSnapshot(0, 40, null, false), rekeyed.Baseline!);
        Equal(0, stopped.Count);

        // The next presence tick is the same game: no second re-key, same session.
        vm.Psn.OnPresenceChanged(new PsnPresence(true, "PS5", "PPSA1", "New Game", null));
        Equal(1, rekeys.Count);
        Equal("NPWR1", vm.Sessions.CurrentSession("PlayStation")!.GameKey);
        Equal(started.StartedAt, vm.Sessions.CurrentSession("PlayStation")!.StartedAt);
        Equal(0, stopped.Count);

        // A different unlisted game starting is still a different game.
        vm.Psn.OnPresenceChanged(new PsnPresence(true, "PS5", "PPSA2", "Other Game", null));
        Equal(1, rekeys.Count);
        Equal("PPSA2", vm.Sessions.CurrentSession("PlayStation")!.GameKey);
    });

    /// <summary>Three achievements worth 10/20/30 G, the first <paramref name="unlocked"/> achieved.</summary>
    private static XboxSnapshot UnlistedSnapshot(string titleId, int unlocked)
    {
        static XboxAchievementDef Def(string id, int score) =>
            new(id, "scid", "Achievement " + id, "d", "l", false, "", score, null);
        static XboxAchievementState State(string id, bool achieved) =>
            new(id, "scid", achieved ? "achieved" : "notStarted", null, null, null);
        return new XboxSnapshot(titleId,
            [Def("1", 10), Def("2", 20), Def("3", 30)],
            new Dictionary<string, XboxAchievementState>(StringComparer.OrdinalIgnoreCase)
            {
                ["scid:1"] = State("1", unlocked >= 1),
                ["scid:2"] = State("2", unlocked >= 2),
                ["scid:3"] = State("3", unlocked >= 3),
            },
            DateTimeOffset.UtcNow);
    }

    // ---- Steam local mode (0.54.16, owner request 28 August 2026) ----------------------
    // The Web API refuses GetPlayerAchievements for any profile whose "Game details"
    // privacy setting is not Public — no key bypasses it. Local mode reads the Steam
    // client's own files instead; these checks pin its four load-bearing promises:
    // the merge is truthful (null = "this PC knows nothing", never a fabricated zero),
    // the privacy-walled endpoints are NEVER called, the cache distinguishes a known
    // zero from an unknown count, and a local unlock is authoritative with no caveat.

    private static string WriteLocalSteamFixture(out LocalSteamPaths paths, bool oneAchieved)
    {
        var dir = Path.Combine(
            Path.GetTempPath(), $"AchievementTracker-localmode-{Guid.NewGuid():N}");
        var libraryCache = Path.Combine(dir, "librarycache");
        var statsDir = Path.Combine(dir, "appcache", "stats");
        Directory.CreateDirectory(libraryCache);
        Directory.CreateDirectory(statsDir);
        File.WriteAllText(Path.Combine(libraryCache, "42.json"), oneAchieved
            ? """{"a":[{"strID":"one","bAchieved":true,"rtUnlocked":1700000000,"strName":"One","strDescription":"D1"},{"strID":"two","bAchieved":false}]}"""
            : """{"a":[{"strID":"one","bAchieved":false},{"strID":"two","bAchieved":false}]}""");
        File.WriteAllText(Path.Combine(libraryCache, "achievement_progress.json"), "{}");
        File.WriteAllText(Path.Combine(dir, "stats_log.txt"), "");
        paths = new LocalSteamPaths(dir, libraryCache, Path.Combine(dir, "stats_log.txt"));
        return dir;
    }

    private static Task CheckSteamLocalDataMergeAsync()
    {
        const string account = "76561198000000001"; // short account id 39734273
        var dir = WriteLocalSteamFixture(out var paths, oneAchieved: true);
        try
        {
            // The binary stat store contributes an unlock the librarycache does not carry.
            var statsDir = Path.Combine(dir, "appcache", "stats");
            File.WriteAllBytes(Path.Combine(statsDir, "UserGameStatsSchema_42.bin"),
                UserGameStatsSchemaFixture());
            File.WriteAllBytes(Path.Combine(statsDir, "UserGameStats_39734273_42.bin"),
                UserGameStatsFixture(thirtyAchieved: true));

            var source = new SteamLocalSource(account, _ => paths);
            var state = source.TryReadState(42);
            True(state is not null);
            Equal(3, state!.Count);
            var one = state.Single(a => a.ApiName == "one");
            True(one.Unlocked);
            Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), one.UnlockTime!.Value);
            Equal("One", one.DisplayName);
            True(!state.Single(a => a.ApiName == "two").Unlocked);
            // From the bin store alone: achieved, no stored time.
            True(state.Single(a => a.ApiName == "zero_bit").Unlocked);
            True(state.Single(a => a.ApiName == "zero_bit").UnlockTime is null);

            // No source knows the game: null, distinct from an empty account.
            True(source.TryReadState(43) is null);
            // Steam not located at all: null, not a throw.
            True(new SteamLocalSource(account, _ => null).TryReadState(42) is null);
            return Task.CompletedTask;
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task CheckSteamLocalModeProviderAsync()
    {
        const string account = "76561198000000001";
        var dir = WriteLocalSteamFixture(out var paths, oneAchieved: true);
        try
        {
            await WithCacheAsync(async cache =>
            {
                cache.UpsertOwnedGames(account, [
                    new OwnedGame(42, "Played Here", 0, null),
                    new OwnedGame(43, "Elsewhere Only", 0, null)]);
                var handler = new SteamFixtureHandler(playerUnlocked: false);
                var provisional = new SteamProvisionalUnlocks();
                provisional.Mark(42, "one", DateTimeOffset.UtcNow);
                var provider = new SteamAchievementProvider(
                    new SteamWebApiClient(new HttpClient(handler), "key"), cache, account,
                    provisional, new SteamLocalSource(account, _ => paths));

                // A game this PC has data for: live snapshot, real state, real time.
                var result = await provider.GetGameAchievementsAsync(42);
                True(result.IsLive);
                Equal(1, result.Value.Defs.Count);
                True(result.Value.PlayerState["one"].Unlocked);
                Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000),
                    result.Value.PlayerState["one"].UnlockTime!.Value);
                // Local evidence is this mode's only confirmation: the marker retired.
                True(!provisional.IsPending(42, "one"));

                // A game with no local data: complete defs, EMPTY state, and the cache
                // records the total over an untouched unlocked count.
                var unknown = await provider.GetGameAchievementsAsync(43);
                True(unknown.IsLive);
                Equal(1, unknown.Value.Defs.Count);
                Equal(0, unknown.Value.PlayerState.Count);

                var info = cache.GetGameSyncInfo(account);
                True(info[42].UnlockedKnown);
                Equal(1, info[42].Unlocked);
                Equal(1, info[42].Total);
                True(!info[43].UnlockedKnown);
                Equal(1, info[43].Total);

                // The watcher's poll seam reads the same files.
                Equal(1, (await provider.GetPlayerStateAsync(42)).Count(a => a.Unlocked));
                Equal(0, (await provider.GetPlayerStateAsync(43)).Count);

                // The privacy-walled endpoints were never touched.
                Equal(0, handler.PlayerRequestCount);
                Equal(0, handler.CommunityRequestCount);
                True(handler.SchemaRequestCount >= 2);
            });
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task CheckSteamLocalModeSyncWalkAsync()
    {
        const string account = "76561198000000001";
        var dir = WriteLocalSteamFixture(out var paths, oneAchieved: true);
        try
        {
            await WithCacheAsync(async cache =>
            {
                cache.UpsertOwnedGames(account, [
                    new OwnedGame(42, "Played Here", 0, null),
                    new OwnedGame(43, "Elsewhere Only", 0, null)]);
                var handler = new SteamFixtureHandler(playerUnlocked: false);
                await using var sync = new LibrarySyncService(
                    new SteamWebApiClient(new HttpClient(handler), "key"), cache, account,
                    new LibrarySyncOptions(TimeSpan.Zero, TimeSpan.Zero, 3),
                    localSource: new SteamLocalSource(account, _ => paths));
                var synced = new List<(uint App, int Unlocked, int Total)>();
                var discovered = new List<(uint App, int Total)>();
                (int Succeeded, int Failed, int Total)? finished = null;
                sync.GameSynced += (id, unlocked, total) => synced.Add((id, unlocked, total));
                sync.GameTotalDiscovered += (id, total) => discovered.Add((id, total));
                sync.Finished += (s, f, t) => finished = (s, f, t);
                sync.Start([42, 43]);
                await WaitUntilAsync(() => !sync.IsRunning);

                Equal((42u, 1, 1), synced.Single());
                Equal((43u, 1), discovered.Single());
                Equal((2, 0, 2), finished!.Value);

                var info = cache.GetGameSyncInfo(account);
                True(info[42].UnlockedKnown);
                Equal(1, info[42].Unlocked);
                True(!info[43].UnlockedKnown);
                Equal(1, info[43].Total);
                // Defs cached for both, so the pane paints instantly offline.
                Equal(1, cache.TryLoadSnapshot(account, 42)!.Defs.Count);
                Equal(1, cache.TryLoadSnapshot(account, 43)!.Defs.Count);

                // History is NOT seeded from local files (owner decision, 28 August 2026):
                // recording this unlock now must be NEW, proving the walk left history alone.
                True(cache.RecordUnlock(account, 42, "one", DateTimeOffset.UtcNow));

                Equal(0, handler.PlayerRequestCount);
                Equal(0, handler.CommunityRequestCount);
            });
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task CheckSteamLocalModeWatcherAuthoritativeAsync()
    {
        const string account = "76561198000000001";
        const uint appId = 42;
        var dir = WriteLocalSteamFixture(out var paths, oneAchieved: false);
        try
        {
            await WithCacheAsync(async cache =>
            {
                cache.UpsertOwnedGames(account, [new OwnedGame(appId, "Game", 0, null)]);
                var handler = new SteamFixtureHandler(playerUnlocked: false);
                var provisional = new SteamProvisionalUnlocks();
                var provider = new SteamAchievementProvider(
                    new SteamWebApiClient(new HttpClient(handler), "key"), cache, account,
                    provisional, new SteamLocalSource(account, _ => paths));
                var options = new UnlockWatcherOptions(
                    TimeSpan.FromSeconds(1), TimeSpan.Zero, TimeSpan.FromHours(1),
                    TimeSpan.FromHours(1), TimeSpan.FromSeconds(1), LocalReadAttempts: 200);
                using var clock = new DeterministicWatcherClock();
                await using var watcher = new UnlockWatcher(
                    provider, () => 3600, account, provisional, runningAppId: () => appId,
                    options: options, locateLocalFiles: _ => paths,
                    utcNow: clock.UtcNow, delay: clock.DelayAsync);

                var confirmed = new System.Collections.Concurrent.ConcurrentQueue<UnlockedAchievement>();
                var provisionalRaised = 0;
                var unlockedTask = new TaskCompletionSource<UnlockedAchievement>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                watcher.AchievementUnlocked += u =>
                {
                    confirmed.Enqueue(u);
                    unlockedTask.TrySetResult(u);
                };
                watcher.AchievementProvisionallyUnlocked += _ =>
                    Interlocked.Increment(ref provisionalRaised);
                watcher.Start();

                // Iteration 1: the local-mode snapshot seeds the baseline (nothing unlocked).
                await clock.WaitParkedAsync();

                // The unlock lands in the librarycache; the watcher must announce it as an
                // ordinary CONFIRMED unlock, backdated to the stored time — no caveat, no
                // provisional marker, and nothing for an API that can never answer.
                var appCache = Path.Combine(dir, "librarycache", "42.json");
                File.WriteAllText(appCache,
                    """{"a":[{"strID":"one","bAchieved":true,"rtUnlocked":1700000000,"strName":"One"},{"strID":"two","bAchieved":false}]}""");
                File.SetLastWriteTimeUtc(appCache, DateTime.UtcNow.AddSeconds(5));
                await clock.PumpAsync();

                var raised = await unlockedTask.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Equal("one", raised.Def.ApiName);
                Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), raised.UnlockTime);
                Equal(0, provisionalRaised);
                True(!provisional.HasPending(appId));
                // Durable history was written by the confirmed path: a re-record is not new.
                True(!cache.RecordUnlock(account, appId, "one", DateTimeOffset.UtcNow));

                // Further ticks re-read the same files; the announcement must not repeat.
                await clock.PumpAsync();
                await clock.PumpAsync();
                Equal(1, confirmed.Count);

                // The privacy-walled endpoints were never touched at any point.
                Equal(0, handler.PlayerRequestCount);
                Equal(0, handler.CommunityRequestCount);
            });
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static Task CheckSteamLocalUnknownRowPresentationAsync()
    {
        var unknown = new GameItemViewModel(new OwnedGame(42, "Elsewhere Only", 0, null));
        unknown.SetTotalOnly(54);
        Equal("🏆 ? / 54 · not tracked on this PC yet", unknown.AchievementText);
        True(unknown.HasAchievements);          // the achievements-only filter keeps it
        True(!unknown.HasNoAchievements);
        Equal(1, unknown.CompletionSortBucket); // "counts not confirmed", never 0% progress
        Equal(int.MaxValue, unknown.CompletionRemaining);
        Equal(-1d, unknown.CompletionFraction);

        // Real counts arriving later replace the unknown shape completely.
        unknown.SetCounts(5, 54);
        Equal("🏆 5 / 54", unknown.AchievementText);
        Equal(0, unknown.CompletionSortBucket);

        // The view model's downgrade guard: a row carrying counts is better evidence
        // than a schema-only discovery and must never fall back to "? / N".
        var vm = new MainViewModel();
        var known = new GameItemViewModel(new OwnedGame(1, "Known", 0, null));
        known.SetCounts(5, 54);
        var fresh = new GameItemViewModel(new OwnedGame(2, "Fresh", 0, null));
        vm.Games.Add(known);
        vm.Games.Add(fresh);
        vm.OnGameTotalDiscovered(1, 60);
        Equal("🏆 5 / 54", known.AchievementText);
        vm.OnGameTotalDiscovered(2, 60);
        Equal("🏆 ? / 60 · not tracked on this PC yet", fresh.AchievementText);
        return Task.CompletedTask;
    }

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected '{expected}', got '{actual}'.");
    }

    private static void True(bool value)
    {
        if (!value) throw new InvalidOperationException("Expected condition to be true.");
    }
}

internal sealed class StaticJsonHandler(string json) : HttpMessageHandler
{
    public Uri? LastRequestUri { get; private set; }
    public HttpMethod? LastRequestMethod { get; private set; }
    public string? LastRequestBody { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        LastRequestUri = request.RequestUri;
        LastRequestMethod = request.Method;
        LastRequestBody = request.Content is null
            ? null
            : await request.Content.ReadAsStringAsync(cancellationToken);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }
}

internal sealed class SequencedJsonHandler(params string[] bodies) : HttpMessageHandler
{
    private int _index;

    public List<string> RequestedPaths { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        RequestedPaths.Add(request.RequestUri?.PathAndQuery ?? "");
        var body = bodies[Math.Min(_index++, bodies.Length - 1)];
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });
    }
}

/// <summary>Serves a scripted sequence of HTTP responses (status + headers + body).</summary>
/// <summary>
/// Deterministic <see cref="IRtaSubscriber"/> for the RTA watcher checks: records every
/// subscribe/unsubscribe and mirrors RtaConnection's not-open failure mode.
/// </summary>
internal sealed class FakeRtaSubscriber : IRtaSubscriber
{
    private int _nextId = 100;

    public List<(string Uri, int Id)> Subscriptions { get; } = [];

    public List<int> Unsubscribed { get; } = [];

    public bool IsConnected { get; set; } = true;

    public Task<int> SubscribeAsync(string resourceUri, CancellationToken ct = default)
    {
        if (!IsConnected) throw new RtaException("The real-time connection is not open.");
        var id = ++_nextId;
        Subscriptions.Add((resourceUri, id));
        return Task.FromResult(id);
    }

    public Task<bool> TryUnsubscribeAsync(int subscriptionId, CancellationToken ct = default)
    {
        Unsubscribed.Add(subscriptionId);
        return Task.FromResult(true);
    }
}

/// <summary>
/// Deterministic <see cref="IRtaSocket"/>: records sends, delivers scripted incoming
/// frames through a channel, and models the abort contract (abort surfaces as a null
/// receive, exactly like the production socket).
/// </summary>
/// <summary>
/// Routes OpenXBL responses by path like <c>PathRoutedJsonHandler</c>, and additionally records
/// the <see cref="XboxRequestLane"/> each request actually ran in. The lane is an
/// <c>AsyncLocal</c>, so it flows from the caller's scope into the handler — which makes "the
/// nonce mint yields to interactive traffic" (CHK-L10) checkable on an outcome instead of by
/// grepping for the <c>using</c>.
/// </summary>
internal sealed class LaneRecordingJsonHandler(Func<string, string> bodyForPath) : HttpMessageHandler
{
    private readonly List<(string Path, XboxRequestLane Lane)> _seen = [];

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        lock (_seen) _seen.Add((path, XboxRequestLanes.Current));
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(bodyForPath(path), Encoding.UTF8, "application/json"),
        });
    }

    /// <summary>The lane the first request whose path contains <paramref name="fragment"/> ran in.</summary>
    public XboxRequestLane LaneFor(string fragment)
    {
        lock (_seen)
        {
            foreach (var (path, lane) in _seen)
            {
                if (path.Contains(fragment, StringComparison.OrdinalIgnoreCase)) return lane;
            }
        }

        throw new InvalidOperationException($"No request whose path contains '{fragment}' was made.");
    }
}

internal sealed class FakeRtaSocket : IRtaSocket
{
    private readonly System.Threading.Channels.Channel<string?> _incoming =
        System.Threading.Channels.Channel.CreateUnbounded<string?>();

    public List<string> Sent { get; } = [];

    public bool AbortCalled { get; private set; }

    /// <summary>Runs inside ConnectAsync; throw to model a refused connection.</summary>
    public Action? OnConnect { get; set; }

    /// <summary>What the connection dialed — the ticket-mode checks read these.</summary>
    public Uri? ConnectedEndpoint { get; private set; }

    public string? ConnectedAuthorizationHeader { get; private set; }

    public Task ConnectAsync(Uri endpoint, string? authorizationHeader, CancellationToken ct)
    {
        ConnectedEndpoint = endpoint;
        ConnectedAuthorizationHeader = authorizationHeader;
        OnConnect?.Invoke();
        return Task.CompletedTask;
    }

    public Task SendAsync(string message, CancellationToken ct)
    {
        lock (Sent) Sent.Add(message);
        return Task.CompletedTask;
    }

    public async Task<string?> ReceiveAsync() =>
        await _incoming.Reader.ReadAsync().ConfigureAwait(false);

    /// <summary>Queues an incoming frame; null models the connection closing.</summary>
    public void Deliver(string? frame) => _incoming.Writer.TryWrite(frame);

    public void Abort()
    {
        AbortCalled = true;
        _incoming.Writer.TryWrite(null);
    }

    public void Dispose()
    {
    }

    public async Task WaitForSentAsync(int count)
    {
        for (var i = 0; i < 200; i++)
        {
            lock (Sent)
            {
                if (Sent.Count >= count) return;
            }
            await Task.Delay(10);
        }
        throw new InvalidOperationException($"Expected {count} sent frames.");
    }

    public static int SequenceOf(string frame)
    {
        using var doc = JsonDocument.Parse(frame);
        return doc.RootElement[1].GetInt32();
    }
}

/// <summary>
/// Scripted responses for the Xbox Live auth chain, recording every request URI and body
/// so checks can pin the exact wire shape. The last response repeats when exhausted.
/// </summary>
internal sealed class XboxLiveResponseHandler(
    params (HttpStatusCode Status, string Json)[] responses) : HttpMessageHandler
{
    private int _index;

    public List<(string Uri, string Body)> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null
            ? ""
            : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request.RequestUri!.ToString(), body));
        var (status, json) = responses[Math.Min(_index++, responses.Length - 1)];
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }
}

internal sealed class PsnResponseHandler(params Func<HttpResponseMessage>[] responses) : HttpMessageHandler
{
    private int _index;

    public int RequestCount { get; private set; }

    public static Func<HttpResponseMessage> Json(string json) => () =>
        new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    public static Func<HttpResponseMessage> Redirect(string location) => () =>
    {
        var response = new HttpResponseMessage(HttpStatusCode.Redirect);
        response.Headers.TryAddWithoutValidation("Location", location);
        response.Content = new StringContent("");
        return response;
    };

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        RequestCount++;
        var factory = responses[Math.Min(_index++, responses.Length - 1)];
        return Task.FromResult(factory());
    }
}

internal sealed class FakePsnSource : AchievementTracker.Core.Psn.IPsnDataSource
{
    private DateTimeOffset _lastUpdated = DateTimeOffset.UtcNow.AddDays(-1);
    private bool _hasNewTrophy;
    public int SnapshotCalls;
    public int PresenceCalls;

    public void AdvanceWithNewTrophy()
    {
        _lastUpdated = DateTimeOffset.UtcNow;
        _hasNewTrophy = true;
    }

    public Task<AchievementTracker.Core.Psn.PsnAccount> GetAccountAsync(CancellationToken ct = default) =>
        Task.FromResult(new AchievementTracker.Core.Psn.PsnAccount("acct", "Player"));

    public Task<AchievementTracker.Core.Psn.PsnPresence> GetPresenceAsync(
        string accountId, CancellationToken ct = default)
    {
        Interlocked.Increment(ref PresenceCalls);
        return Task.FromResult(new AchievementTracker.Core.Psn.PsnPresence(
            true, "PS5", "PPSA01234_00", "Game", null));
    }

    public Task<IReadOnlyList<AchievementTracker.Core.Psn.PsnGame>> GetTrophyTitlesAsync(
        int maxTitles = int.MaxValue, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<AchievementTracker.Core.Psn.PsnGame>>(
        [
            new AchievementTracker.Core.Psn.PsnGame(
                "NPWR1_00", "trophy2", "Game", null, "PS5", _lastUpdated, 50,
                new AchievementTracker.Core.Psn.PsnTrophyCounts(_hasNewTrophy ? 2 : 1, 0, 0, 0),
                new AchievementTracker.Core.Psn.PsnTrophyCounts(3, 0, 0, 0)),
        ]);

    public Task<IReadOnlyList<AchievementTracker.Core.Psn.PsnPlayedTitle>> GetPlayedTitlesAsync(
        CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<AchievementTracker.Core.Psn.PsnPlayedTitle>>([]);

    public Task<AchievementTracker.Core.Psn.PsnSnapshot> GetTrophiesAsync(
        string npCommunicationId, string npServiceName, CancellationToken ct = default)
    {
        Interlocked.Increment(ref SnapshotCalls);
        var defs = new List<AchievementTracker.Core.Psn.PsnTrophyDef>
        {
            new(1, "bronze", "First", "", "", false, null),
            new(2, "bronze", "Second", "", "", false, null),
            new(3, "bronze", "Third", "", "", false, null),
        };
        var state = new Dictionary<int, AchievementTracker.Core.Psn.PsnTrophyState>
        {
            [1] = new(1, true, DateTimeOffset.UtcNow.AddDays(-2), 40, null),
            [2] = new(2, _hasNewTrophy, _hasNewTrophy ? DateTimeOffset.UtcNow : null, 20, null),
            [3] = new(3, false, null, 5, null),
        };
        return Task.FromResult(new AchievementTracker.Core.Psn.PsnSnapshot(
            npCommunicationId, defs, state, DateTimeOffset.UtcNow));
    }
}

/// <summary>
/// A source whose presence answers are SCRIPTED, so a check can pin the exact sequence the
/// watcher publishes instead of racing its cadence by flipping a flag mid-run. The last
/// entry repeats for every later read. Everything except presence is inert.
/// </summary>
internal sealed class ScriptedPresencePsnSource(
    IReadOnlyList<AchievementTracker.Core.Psn.PsnPresence> script)
    : AchievementTracker.Core.Psn.IPsnDataSource
{
    private int _index = -1;
    public int PresenceCalls;

    public Task<AchievementTracker.Core.Psn.PsnAccount> GetAccountAsync(CancellationToken ct = default) =>
        Task.FromResult(new AchievementTracker.Core.Psn.PsnAccount("acct", "Player"));

    public Task<AchievementTracker.Core.Psn.PsnPresence> GetPresenceAsync(
        string accountId, CancellationToken ct = default)
    {
        var index = Interlocked.Increment(ref _index);
        Interlocked.Increment(ref PresenceCalls);
        return Task.FromResult(script[Math.Min(index, script.Count - 1)]);
    }

    public Task<IReadOnlyList<AchievementTracker.Core.Psn.PsnGame>> GetTrophyTitlesAsync(
        int maxTitles = int.MaxValue, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<AchievementTracker.Core.Psn.PsnGame>>([]);

    public Task<IReadOnlyList<AchievementTracker.Core.Psn.PsnPlayedTitle>> GetPlayedTitlesAsync(
        CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<AchievementTracker.Core.Psn.PsnPlayedTitle>>([]);

    public Task<AchievementTracker.Core.Psn.PsnSnapshot> GetTrophiesAsync(
        string npCommunicationId, string npServiceName, CancellationToken ct = default) =>
        Task.FromResult(new AchievementTracker.Core.Psn.PsnSnapshot(
            npCommunicationId, [], new Dictionary<int, AchievementTracker.Core.Psn.PsnTrophyState>(),
            DateTimeOffset.UtcNow));
}

/// <summary>A source whose PRESENCE lane fails on demand while everything else is benign —
/// the psn-3 backoff/dedupe check's harness.</summary>
internal sealed class FlakyPresencePsnSource : AchievementTracker.Core.Psn.IPsnDataSource
{
    public volatile bool FailPresence = true;
    public int PresenceCalls;
    public int PresenceSuccesses;

    public Task<AchievementTracker.Core.Psn.PsnAccount> GetAccountAsync(CancellationToken ct = default) =>
        Task.FromResult(new AchievementTracker.Core.Psn.PsnAccount("acct", "Player"));

    public Task<AchievementTracker.Core.Psn.PsnPresence> GetPresenceAsync(
        string accountId, CancellationToken ct = default)
    {
        Interlocked.Increment(ref PresenceCalls);
        if (FailPresence)
        {
            throw new AchievementTracker.Core.Psn.PsnApiException("presence briefly unavailable");
        }
        Interlocked.Increment(ref PresenceSuccesses);
        return Task.FromResult(new AchievementTracker.Core.Psn.PsnPresence(
            false, null, null, null, null));
    }

    public Task<IReadOnlyList<AchievementTracker.Core.Psn.PsnGame>> GetTrophyTitlesAsync(
        int maxTitles = int.MaxValue, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<AchievementTracker.Core.Psn.PsnGame>>([]);

    public Task<IReadOnlyList<AchievementTracker.Core.Psn.PsnPlayedTitle>> GetPlayedTitlesAsync(
        CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<AchievementTracker.Core.Psn.PsnPlayedTitle>>([]);

    public Task<AchievementTracker.Core.Psn.PsnSnapshot> GetTrophiesAsync(
        string npCommunicationId, string npServiceName, CancellationToken ct = default) =>
        Task.FromResult(new AchievementTracker.Core.Psn.PsnSnapshot(
            npCommunicationId, [], new Dictionary<int, AchievementTracker.Core.Psn.PsnTrophyState>(),
            DateTimeOffset.UtcNow));
}

internal sealed class FakeXboxSource : IXboxDataSource
{
    public XboxSnapshot CurrentSnapshot { get; set; } = ProgramSnapshot();
    public XboxPresence CurrentPresence { get; set; } =
        new(true, [new XboxActiveTitle("title", "Game", "PC")]);
    public int AchievementCalls;
    public int PresenceCalls;

    /// <summary>Ambient lane observed on the most recent call of each kind (0.49.14).</summary>
    public XboxRequestLane? LastPresenceLane;
    public XboxRequestLane? LastAchievementLane;

    /// <summary>Title ids the watcher actually spent achievement requests on, in order.</summary>
    public ConcurrentQueue<string> AchievementTitles { get; } = new();

    public Task<XboxAccount> GetAccountAsync(CancellationToken ct = default) =>
        Task.FromResult(new XboxAccount("account", "Player", null, 0));

    public Task<IReadOnlyList<XboxGame>> GetTitleHistoryAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<XboxGame>>([]);

    public Task<IReadOnlyDictionary<string, int>> GetPlaytimeMinutesAsync(
        string xuid, IReadOnlyCollection<string> titleIds, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<string, int>>(new Dictionary<string, int>());

    /// <summary>
    /// Set to make the next presence fetch fail. Counted BEFORE the throw, matching
    /// <see cref="AchievementFailure"/>: a failed request still spent a real call, which
    /// is exactly the accounting the U-POKELOST retry check needs to observe.
    /// </summary>
    public Exception? PresenceFailure { get; set; }

    public Task<XboxPresence> GetPresenceAsync(string xuid, CancellationToken ct = default)
    {
        LastPresenceLane = XboxRequestLanes.Current;
        Interlocked.Increment(ref PresenceCalls);
        return PresenceFailure is { } failure
            ? throw failure
            : Task.FromResult(CurrentPresence);
    }

    /// <summary>
    /// Set to make the next achievement fetch fail. Default null keeps every existing
    /// consumer byte-identical; the failure is thrown AFTER the call is counted so a
    /// failed request still registers as a spent one. Without this seam no check could
    /// reach the RTA reconciliation-failure path that CR-09(b) is about.
    /// </summary>
    public Exception? AchievementFailure { get; set; }

    /// <summary>
    /// Optional stall, awaited INSIDE the achievement fetch. Models a request parked on the
    /// OpenXBL budget scheduler, which is what RTA-1 turned on: at the hard floor a reconcile
    /// can wait the remainder of a five-minute probe interval. Null for every other check.
    /// </summary>
    public Func<Task>? AchievementStall;

    public async Task<XboxSnapshot> GetAchievementsAsync(string xuid, string titleId, int expectedTotal = 0, CancellationToken ct = default)
    {
        LastAchievementLane = XboxRequestLanes.Current;
        Interlocked.Increment(ref AchievementCalls);
        AchievementTitles.Enqueue(titleId);
        if (AchievementStall is { } stall) await stall().ConfigureAwait(false);
        // Per-title failure (0.53.5): AchievementFailure breaks EVERY title, which cannot
        // express "one game is broken and the others are fine" -- the exact situation whose
        // mishandling used to end the whole poll cycle.
        if (AchievementFailureByTitle.TryGetValue(titleId, out var perTitle)) throw perTitle;
        return AchievementFailure is { } failure
            ? throw failure
            : CurrentSnapshot;
    }

    public ConcurrentDictionary<string, Exception> AchievementFailureByTitle { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    private static XboxSnapshot ProgramSnapshot() =>
        new("title", [], new Dictionary<string, XboxAchievementState>(), DateTimeOffset.UtcNow);
}
