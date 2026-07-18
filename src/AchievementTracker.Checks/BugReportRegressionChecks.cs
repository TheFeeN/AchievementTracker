using System.Diagnostics.CodeAnalysis;
using AchievementTracker.Core.Services;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.Checks;

internal static partial class Program
{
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
                repositoryRoot, "src", "AchievementTracker.App", "Views", "SettingsWindow.xaml"));
            var settingsCode = File.ReadAllText(Path.Combine(
                repositoryRoot, "src", "AchievementTracker.App", "Views", "SettingsWindow.xaml.cs"));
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
