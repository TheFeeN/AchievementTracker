using System.Diagnostics.CodeAnalysis;
using AchievementTracker.Core.Services;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.Checks;

internal static partial class Program
{
    // The owner shares builds with friends and collects reports over Discord, so he asked
    // for a way to tell that two people hit the SAME problem — "if someone gets a crash when
    // they click on a game… then i get the same bug report from someone else". The report
    // reference is a fresh GUID and identifies the REPORT; this identifies the FAULT.
    //
    // The property that carries the whole feature is STABILITY: the same failure must produce
    // the same code from a different machine, a different build, and a different line number,
    // because a code that changes whenever the file is edited groups nothing.
    //
    // Deliberate breaks, one at a time: include the line numbers in the signature (the same
    // fault gets a new code at every release); stop stripping the async state-machine
    // ordinal; drop the fault code from the file name (his sort-the-folder triage dies);
    // reuse one installation id for every install.
    [SuppressMessage("Performance", "CA1849", Justification =
        "The deterministic check intentionally exercises the synchronous local report API.")]
    private static Task CheckFaultSignatureGroupsTheSameFailureAsync()
    {
        // Two machines, two builds, two line numbers, two absolute paths — ONE fault.
        const string type = "System.NullReferenceException";
        var onHisMachine =
            "   at AchievementTracker.App.ViewModels.MainViewModel.LoadAchievementsAsync(GameItemViewModel game) " +
            @"in C:\Users\TheFeeN_\AchievementTracker\src\AchievementTracker.App\ViewModels\MainViewModel.cs:line 1204" + "\n" +
            "   at AchievementTracker.App.ViewModels.MainViewModel.OnSelectedGameChanged(GameItemViewModel value) " +
            @"in C:\Users\TheFeeN_\AchievementTracker\src\AchievementTracker.App\ViewModels\MainViewModel.cs:line 880";
        var onAFriendsMachine =
            "   at AchievementTracker.App.ViewModels.MainViewModel.LoadAchievementsAsync(GameItemViewModel game) " +
            @"in D:\Games\Tracker\src\AchievementTracker.App\ViewModels\MainViewModel.cs:line 1337" + "\n" +
            "   at AchievementTracker.App.ViewModels.MainViewModel.OnSelectedGameChanged(GameItemViewModel value) " +
            @"in D:\Games\Tracker\src\AchievementTracker.App\ViewModels\MainViewModel.cs:line 903";

        var mine = FaultSignature.Compute(type, onHisMachine, "Steam.LoadAchievements");
        var theirs = FaultSignature.Compute(type, onAFriendsMachine, "Steam.LoadAchievements");
        True(mine is not null);
        Equal(mine!, theirs!);

        // Shape: six base-32 characters, UNBROKEN, from an alphabet with no I/L/O/U. The
        // separator this once carried was dropped on 14 August 2026 — nobody quotes the code,
        // so its only reader is the report's file name, where a hyphen made the name read as
        // four chunks instead of three fields.
        Equal(6, mine!.Length);
        True(mine.All(c => "0123456789ABCDEFGHJKMNPQRSTVWXYZ".Contains(c, StringComparison.Ordinal)));

        // An async state machine's ordinal moves when unrelated methods are added to the same
        // type. Same fault, so the same code.
        var beforeAnEdit = "   at AchievementTracker.Core.Xbox.XboxWatcher+<PollAsync>d__42.MoveNext()";
        var afterAnEdit = "   at AchievementTracker.Core.Xbox.XboxWatcher+<PollAsync>d__57.MoveNext()";
        Equal(
            FaultSignature.Compute("System.TimeoutException", beforeAnEdit, "Xbox.Poll")!,
            FaultSignature.Compute("System.TimeoutException", afterAnEdit, "Xbox.Poll")!);

        // STO-19 (0.55.118): lambda, closure and local-function ordinals move the same way.
        static List<string> Frames(string s) => FaultSignature.ExtractFrames(s);
        Equal("AchievementTracker.App.MainViewModel+<>c__DisplayClass.<Load>b__",
            Frames("   at AchievementTracker.App.MainViewModel+<>c__DisplayClass12_0.<Load>b__3()").Single());
        Equal(Frames("   at X.MainViewModel+<>c__DisplayClass12_0.<Load>b__12_3()").Single(),
            Frames("   at X.MainViewModel+<>c__DisplayClass40_1.<Load>b__40_7()").Single());
        Equal(Frames("   at X.MainViewModel.<Load>g__Local|12_0(Int32 x)").Single(),
            Frames("   at X.MainViewModel.<Load>g__Local|31_2(Int32 x)").Single());
        Equal("X.MainViewModel.<Load>g__Local", Frames("   at X.MainViewModel.<Load>g__Local|12_0(Int32 x)").Single());
        True(Frames("   at X.MainViewModel.<Load>g__Local|12_0()").Single() != Frames("   at X.MainViewModel.<Load>g__Other|12_0()").Single());
        Equal("X.Vm+<>c.<Ctor>b__", Frames("   at X.Vm+<>c.<Ctor>b__5_0(Object _)").Single());

        // Different failures must NOT collide: a different exception type, and the same
        // exception raised somewhere else, are both distinct faults.
        True(FaultSignature.Compute("System.IO.IOException", onHisMachine, "Steam.LoadAchievements") != mine);
        var elsewhere =
            "   at AchievementTracker.App.ViewModels.StatsViewModel.RefreshAsync() " +
            "in src/AchievementTracker.App/ViewModels/StatsViewModel.cs:line 12";
        True(FaultSignature.Compute(type, elsewhere, "Stats.Refresh") != mine);

        // Nothing failed: no code, rather than a code that would group unrelated reports.
        True(FaultSignature.Compute(null, null, "Steam.LoadAchievements") is null);
        True(FaultSignature.Compute("   ", onHisMachine, "Steam.LoadAchievements") is null);

        // No stack at all falls back to the operation, so every TimeoutException in the app
        // does not collapse into one code.
        var noStack = FaultSignature.Compute("System.TimeoutException", null, "Xbox.Sync");
        True(noStack is not null);
        True(noStack != FaultSignature.Compute("System.TimeoutException", null, "PlayStation.Sync"));

        // Installation ids are six characters from the same alphabet, and distinct per install.
        var install = FaultSignature.NewInstallationId();
        Equal(6, install.Length);
        True(install.All(c => "0123456789ABCDEFGHJKMNPQRSTVWXYZ".Contains(c, StringComparison.Ordinal)));
        True(FaultSignature.NewInstallationId() != FaultSignature.NewInstallationId());

        // ── Now through a real report: the header, the fault list, and the FILE NAME, which
        //    is what makes a folder of Discord downloads sortable into groups. ──
        var root = Path.Combine(
            Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        var dataDirectory = Path.Combine(root, "owner-data");
        var diagnosticsDirectory = Path.Combine(root, "diagnostics");
        try
        {
            Directory.CreateDirectory(dataDirectory);
            var settings = new AppSettings();
            var diagnostics = new DiagnosticLog(diagnosticsDirectory, "0.52.79-check");

            // The same failure twice, plus a different one — the report must show two faults,
            // the repeated one counted.
            var repeated = new BugReportFixtureException("boom", onHisMachine);
            diagnostics.WriteException("Steam", "Steam.LoadAchievements", repeated);
            diagnostics.WriteException("Steam", "Steam.LoadAchievements", repeated);
            diagnostics.WriteException("Xbox", "Xbox.Sync",
                new BugReportFixtureException("other", elsewhere));

            var result = BugReportGenerator.Create(diagnostics, settings, dataDirectory,
                new DateTimeOffset(2026, 8, 14, 17, 5, 0, TimeSpan.Zero));
            var report = File.ReadAllText(result.FilePath);
            var fileName = Path.GetFileName(result.FilePath);

            // The two lines a human reads first.
            True(result.FaultCode is not null);
            True(report.Contains($"Fault: {result.FaultCode}", StringComparison.Ordinal));
            True(report.Contains($"Install: {result.InstallationId}", StringComparison.Ordinal));

            // Distinct faults listed, and the repeat collapsed into a count rather than
            // appearing twice.
            True(report.Contains("Faults in this report", StringComparison.Ordinal));
            True(report.Contains("seen 2x", StringComparison.Ordinal));

            // 0.55.3: TickCount64 is the MACHINE's uptime, and it was labelled "Process uptime" (a
            // friend's report read 73h for a 35-minute process). Both figures, honestly named.
            True(report.Contains("System uptime: ", StringComparison.Ordinal));
            True(report.Contains("App running for: ", StringComparison.Ordinal));
            True(!report.Contains("Process uptime", StringComparison.Ordinal));

            // The file name leads with the fault so sorting groups identical crashes, then
            // names the sender, and never collides with the owner's own reports.
            True(fileName.StartsWith($"bug-report-{result.FaultCode}-", StringComparison.Ordinal));
            True(fileName.Contains(result.InstallationId, StringComparison.Ordinal));

            // The installation id persists, so every report from one person shares it.
            Equal(result.InstallationId, settings.InstallationId!);
            var second = BugReportGenerator.Create(diagnostics, settings, dataDirectory,
                new DateTimeOffset(2026, 8, 14, 17, 6, 0, TimeSpan.Zero));
            Equal(result.InstallationId, second.InstallationId);

            // A report with nothing wrong says so in the name instead of inventing a fault.
            var quiet = new DiagnosticLog(Path.Combine(root, "quiet"), "0.52.79-check");
            quiet.WriteNote("Application", "Fixture.Note", "nothing is wrong");
            var calm = BugReportGenerator.Create(quiet, settings, dataDirectory,
                new DateTimeOffset(2026, 8, 14, 17, 7, 0, TimeSpan.Zero));
            True(calm.FaultCode is null);
            True(Path.GetFileName(calm.FilePath).StartsWith("bug-report-NO-FAULT-", StringComparison.Ordinal));
        }
        finally
        {
            TryDeleteDirectory(root);
        }

        return Task.CompletedTask;
    }

    [SuppressMessage("Performance", "CA1849", Justification =
        "The deterministic check intentionally exercises the synchronous local report API.")]
    private static Task CheckBugReportGeneratorAsync()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "AchievementTrackerChecks", Guid.NewGuid().ToString("N"));
        var dataDirectory = Path.Combine(root, "owner-data");
        var diagnosticsDirectory = Path.Combine(root, "diagnostics");
        try
        {
            Directory.CreateDirectory(dataDirectory);
            File.WriteAllText(Path.Combine(dataDirectory, "settings.json"), "fixture");
            File.WriteAllText(Path.Combine(dataDirectory, "cache.db"), "fixture-cache");

            var settings = new AppSettings
            {
                ApiKeyProtected = "protected-steam-credential",
                SteamId64 = "76561198012345678",
                SteamAccountInput = "PrivateSteamInput",
                PersonaName = "PrivateSteamPersona",
                XboxApiKeyProtected = "protected-xbox-credential",
                XboxXuid = "2533274890123456",
                XboxGamertag = "PrivateXboxGamertag",
                PsnNpssoProtected = "protected-playstation-credential",
                PsnAccountId = "9876543210123456789",
                PsnOnlineId = "PrivatePsnOnlineId",
                PollIntervalSeconds = 45,
                XboxPollIntervalSeconds = 60,
                PsnPollIntervalSeconds = 90,
            };
            var diagnostics = new DiagnosticLog(
                diagnosticsDirectory, "0.35.5-check", maxEventLogBytes: 32 * 1024,
                maxEventArchives: 1, maxResponseReports: 2);
            var sourcePath =
                @"C:\Users\PrivateOwner\AchievementTracker\src\AchievementTracker.Core\Services\Fixture.cs";
            var failure = new BugReportFixtureException(
                $"Failed for {settings.PersonaName}, {settings.XboxXuid}, and {settings.PsnOnlineId}. " +
                "Authorization: Bearer report-secret https://service.example/private " +
                @"D:\Other Owner\Private\report.log",
                $"   at Fixture.Run() in {sourcePath}:line 42");
            diagnostics.WriteException("Application", "Fixture.Report", failure);
            diagnostics.WriteResponseShape(
                "PlayStation", "Fixture.Shape",
                "{\"trophyTitles\":\"PrivateTitleValue\",\"76561198012345678\":\"PrivateDynamicValue\",\"authorization\":\"Bearer shape-secret\"}");

            var generatedUtc = new DateTimeOffset(2026, 7, 18, 12, 0, 0, TimeSpan.Zero);
            var result = BugReportGenerator.Create(
                diagnostics, settings, dataDirectory, generatedUtc);
            var report = File.ReadAllText(result.FilePath);

            True(report.Contains("Achievement Tracker bug report", StringComparison.Ordinal));
            True(report.Contains("App version: 0.35.5-check", StringComparison.Ordinal));
            True(report.Contains($"Report reference: {result.Reference}", StringComparison.Ordinal));
            True(report.Contains("No live network or game-service request", StringComparison.Ordinal));
            // STO-16 / D21 (0.55.116): the promise matches what the events carry.
            True(report.Contains("(these may name games you played recently)", StringComparison.Ordinal));
            True(!report.Contains("game/title values", StringComparison.Ordinal));
            True(report.Contains("Configuration presence (values are not included)", StringComparison.Ordinal));
            True(report.Contains("settings.json: present", StringComparison.Ordinal));
            True(report.Contains("cache.db: present", StringComparison.Ordinal));
            True(report.Contains("Fixture.Report", StringComparison.Ordinal));
            True(report.Contains(
                "src/AchievementTracker.Core/Services/Fixture.cs:line 42",
                StringComparison.Ordinal));
            True(report.Contains("trophyTitles", StringComparison.Ordinal));
            True(report.Contains("[data-key]", StringComparison.Ordinal));
            True(report.Contains("[sensitive-property]", StringComparison.Ordinal));
            True(report.Contains("[account-data]", StringComparison.Ordinal));
            True(result.IncludedEventCount >= 2);
            Equal(1, result.IncludedResponseShapeCount);
            True(report.Length <= 193 * 1024);

            foreach (var sensitiveValue in new[]
                     {
                         "protected-steam-credential", "76561198012345678",
                         "PrivateSteamInput", "PrivateSteamPersona",
                         "protected-xbox-credential", "2533274890123456",
                         "PrivateXboxGamertag", "protected-playstation-credential",
                         "9876543210123456789", "PrivatePsnOnlineId",
                         "PrivateTitleValue", "PrivateDynamicValue", "report-secret",
                         "shape-secret", "service.example", root, sourcePath,
                         @"D:\Other Owner\Private\report.log",
                     })
            {
                True(!report.Contains(sensitiveValue, StringComparison.OrdinalIgnoreCase));
            }

            if (Environment.UserName.Length >= 3)
                True(!report.Contains(Environment.UserName, StringComparison.OrdinalIgnoreCase));
            if (Environment.MachineName.Length >= 3)
                True(!report.Contains(Environment.MachineName, StringComparison.OrdinalIgnoreCase));

            for (var i = 1; i <= 7; i++)
            {
                BugReportGenerator.Create(
                    diagnostics, settings, dataDirectory, generatedUtc.AddMinutes(i));
            }
            Equal(BugReportGenerator.DefaultMaxReports,
                Directory.GetFiles(diagnosticsDirectory, "bug-report-*.txt").Length);
            Equal(0, Directory.GetFiles(diagnosticsDirectory, "*.tmp").Length);

            var repositoryRoot = FindRepositoryRoot();
            var settingsXaml = File.ReadAllText(Path.Combine(
                repositoryRoot, "src", "AchievementTracker.App", "Views", "SettingsPanel.xaml"));
            var settingsCode = File.ReadAllText(Path.Combine(
                repositoryRoot, "src", "AchievementTracker.App", "Views", "SettingsPanel.xaml.cs"));
            True(settingsXaml.Contains("Content=\"Create bug report\"", StringComparison.Ordinal));
            True(settingsXaml.Contains("Content=\"Open diagnostics\"", StringComparison.Ordinal));
            True(settingsCode.Contains("BugReportGenerator.Create", StringComparison.Ordinal));
            True(settingsCode.Contains("DiagnosticFolder.Open", StringComparison.Ordinal));

            foreach (var (viewModel, operation) in new[]
                     {
                         ("MainViewModel.cs", "Achievements.Load.CacheFallback"),
                         ("XboxViewModel.cs", "Achievements.Load.CacheFallback"),
                         ("PsnViewModel.cs", "Trophies.Load.CacheFallback"),
                     })
            {
                var source = File.ReadAllText(Path.Combine(
                    repositoryRoot, "src", "AchievementTracker.App", "ViewModels", viewModel));
                True(source.Contains(operation, StringComparison.Ordinal));
                True(source.Contains("DiagnosticLog.Current.WriteException", StringComparison.Ordinal));
            }
        }
        finally
        {
            TryDeleteDirectory(root);
        }

        return Task.CompletedTask;
    }

    [SuppressMessage("Design", "CA1032", Justification =
        "This deterministic fixture requires only its explicit message and synthetic source stack.")]
    private sealed class BugReportFixtureException(string message, string stackTrace)
        : Exception(message)
    {
        public override string StackTrace => stackTrace;
    }
}
