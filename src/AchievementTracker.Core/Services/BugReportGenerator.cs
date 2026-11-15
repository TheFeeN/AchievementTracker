using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.Core.Services;

/// <summary>
/// Creates a bounded, owner-shareable support report from already-redacted
/// local diagnostics. It performs no network calls and never decrypts settings.
/// </summary>
public static class BugReportGenerator
{
    public const int DefaultMaxReports = 5;
    public const int DefaultMaxRecentEvents = 40;
    public const int DefaultMaxResponseShapes = 6;

    private const int MaxReportChars = 192 * 1024;
    private const int MaxShapeChars = 12 * 1024;
    private const int MaxStackChars = 24 * 1024;
    private const int MaxStackLines = 16;

    private static readonly object Gate = new();
    private static readonly Regex StackSourcePathPattern = new(
        @"(?im)\bin\s+(?<path>(?:[A-Za-z]:\\|/)[^:\r\n]+):line\s+(?<line>\d+)",
        RegexOptions.CultureInvariant);
    private static readonly Regex AbsoluteWindowsPathPattern = new(
        @"(?im)(?<![\w])(?:[A-Z]:[\\/]|\\\\)[^\r\n\""'<>|]*",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static BugReportResult Create(
        DiagnosticLog diagnostics,
        AppSettings settings,
        string dataDirectoryPath) =>
        Create(diagnostics, settings, dataDirectoryPath, DateTimeOffset.UtcNow);

    internal static BugReportResult Create(
        DiagnosticLog diagnostics,
        AppSettings settings,
        string dataDirectoryPath,
        DateTimeOffset generatedUtc)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectoryPath);

        var dataDirectory = Path.GetFullPath(dataDirectoryPath);
        lock (Gate)
        {
            diagnostics.EnsureDirectory();
            var reference = Guid.NewGuid().ToString("N");
            var events = ReadRecentEvents(diagnostics.DirectoryPath, DefaultMaxRecentEvents);
            var shapes = ReadRecentShapes(diagnostics.DirectoryPath, DefaultMaxResponseShapes);

            // Who it came from (a random per-install code) and WHAT went wrong (a code two
            // people reporting the same crash will share). The installation id is created
            // once, here, because this is the only place it is ever used.
            if (string.IsNullOrWhiteSpace(settings.InstallationId))
                settings.InstallationId = FaultSignature.NewInstallationId();
            var installationId = settings.InstallationId!;
            var faults = DistinctFaults(events);
            var primaryFault = faults.Count > 0 ? faults[0].Code : null;

            var report = BuildReport(
                diagnostics, settings, dataDirectory, generatedUtc, reference, events, shapes,
                installationId, faults);
            report = RedactKnownSettings(report, settings);
            if (report.Length > MaxReportChars)
                report = report[..MaxReportChars] + Environment.NewLine +
                    "[Report truncated at its hard size limit.]" + Environment.NewLine;

            // Fault code FIRST so that sorting a folder of received reports by name puts
            // every copy of the same crash together — the owner's actual triage gesture.
            // Then the sender, then when.
            var fileName =
                $"bug-report-{primaryFault ?? "NO-FAULT"}-{installationId}-" +
                $"{generatedUtc:yyyyMMdd-HHmmss}.txt";
            var finalPath = Path.Combine(diagnostics.DirectoryPath, fileName);
            var tempPath = finalPath + ".tmp";
            try
            {
                File.WriteAllText(tempPath, report,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tempPath, finalPath);
            }
            finally
            {
                TryDelete(tempPath);
            }

            TrimOldReports(diagnostics.DirectoryPath, DefaultMaxReports);
            return new BugReportResult(
                finalPath, reference, events.Length, shapes.Length, primaryFault, installationId);
        }
    }

    private static string BuildReport(
        DiagnosticLog diagnostics,
        AppSettings settings,
        string dataDirectory,
        DateTimeOffset generatedUtc,
        string reference,
        IReadOnlyList<ReportEvent> events,
        IReadOnlyList<ResponseShapeSummary> shapes,
        string installationId,
        IReadOnlyList<FaultSummary> faults)
    {
        var text = new StringBuilder(32 * 1024);
        text.AppendLine("Achievement Tracker bug report");
        text.AppendLine("================================");
        // The two lines that matter at a glance: what went wrong, and who it is from.
        AppendInvariant(text, $"Fault: {(faults.Count > 0 ? faults[0].Code : "none recorded")}");
        AppendInvariant(text, $"Install: {installationId}");
        AppendInvariant(text, $"App version: {diagnostics.AppVersion}");
        AppendInvariant(text, $"Generated UTC: {generatedUtc:O}");
        AppendInvariant(text, $"Report reference: {reference}");
        text.AppendLine();

        text.AppendLine("How to use this report");
        text.AppendLine("----------------------");
        text.AppendLine("Attach this file when reporting a problem and describe what you were doing,");
        text.AppendLine("what you expected, and approximately when the problem occurred.");
        text.AppendLine("No live network or game-service request was made to create this report.");
        text.AppendLine("The \"Fault\" code above identifies the failure itself, so two people hitting");
        text.AppendLine("the same problem produce the same code. The \"Install\" code is a random");
        text.AppendLine("identifier for this copy of the app; it says nothing about who you are.");
        text.AppendLine();

        if (faults.Count > 0)
        {
            text.AppendLine("Faults in this report (newest first)");
            text.AppendLine("------------------------------------");
            foreach (var fault in faults)
            {
                AppendInvariant(text,
                    $"{fault.Code}  {fault.ExceptionType}  ({fault.Platform} {fault.Operation}, seen {fault.Count}x)");
            }
            text.AppendLine();
        }

        text.AppendLine("Privacy and data minimization");
        text.AppendLine("-----------------------------");
        // Code review STO-16, owner decision D21 (A): the recent events keep the names of games
        // played recently (they help fix bugs), so the promise says so instead of denying it.
        text.AppendLine("Included: app/runtime versions, configuration presence, safe file health,");
        text.AppendLine("recent redacted events (these may name games you played recently), correlation");
        text.AppendLine("IDs, exception types/source frames, and value-free malformed-response shapes.");
        text.AppendLine("Excluded: credentials/tokens, authorization or cookie headers, raw service");
        text.AppendLine("responses, account names/IDs, Windows user/machine names, and absolute");
        text.AppendLine("user-profile/source paths.");
        text.AppendLine();

        text.AppendLine("Runtime");
        text.AppendLine("-------");
        AppendInvariant(text, $"OS: {SanitizeForSharing(RuntimeInformation.OSDescription, dataDirectory, 512)}");
        AppendInvariant(text, $"Framework: {SanitizeForSharing(RuntimeInformation.FrameworkDescription, dataDirectory, 256)}");
        AppendInvariant(text, $"Process architecture: {RuntimeInformation.ProcessArchitecture}");
        AppendInvariant(text, $"OS architecture: {RuntimeInformation.OSArchitecture}");
        AppendInvariant(text, $"Culture: {CultureInfo.CurrentCulture.Name}");
        AppendInvariant(text, $"UTC offset: {FormatUtcOffset(TimeZoneInfo.Local.GetUtcOffset(generatedUtc))}");
        // TickCount64 is the MACHINE's uptime. It was labelled "Process uptime" until 0.55.3, and a
        // friend's report read 73h for a process about 35 minutes old.
        AppendInvariant(text, $"System uptime: {FormatDuration(TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64)))}");
        AppendInvariant(text, $"App running for: {FormatDuration(ProcessAge())}");
        text.AppendLine();

        text.AppendLine("Configuration presence (values are not included)");
        text.AppendLine("------------------------------------------------");
        AppendConfiguration(text, "Steam", settings.IsConfigured,
            !string.IsNullOrWhiteSpace(settings.ApiKeyProtected),
            !string.IsNullOrWhiteSpace(settings.SteamId64),
            settings.PollIntervalSeconds, autoSyncPaused: false,
            settings.SteamShowOnlyAchievementGames);
        AppendConfiguration(text, "Xbox", settings.IsXboxConfigured,
            !string.IsNullOrWhiteSpace(settings.XboxApiKeyProtected),
            !string.IsNullOrWhiteSpace(settings.XboxXuid),
            settings.XboxPollIntervalSeconds, settings.XboxAutoSyncPaused,
            settings.XboxShowOnlyAchievementGames);
        AppendConfiguration(text, "PlayStation", settings.IsPsnConfigured,
            !string.IsNullOrWhiteSpace(settings.PsnNpssoProtected),
            !string.IsNullOrWhiteSpace(settings.PsnAccountId),
            settings.PsnPollIntervalSeconds, settings.PsnAutoSyncPaused,
            settings.PsnShowOnlyTrophyGames);
        AppendInvariant(text, $"App unlock banner: {AppSettings.ClampUnlockBannerSeconds(settings.UnlockBannerSeconds)} seconds");
        AppendInvariant(text, $"UI scale: {AppSettings.ClampUiScalePercent(settings.UiScalePercent)}%");
        text.AppendLine();

        text.AppendLine("Local storage health (known filenames only)");
        text.AppendLine("-------------------------------------------");
        text.AppendLine("Data location: %APPDATA%\\AchievementTracker");
        foreach (var fileName in new[]
                 {
                     "settings.json", "settings.json.bak", "settings.json.corrupt",
                     "cache.db", "cache.db.bak", "cache.db-wal", "cache.db-shm",
                 })
        {
            AppendFileMetadata(text, dataDirectory, fileName);
        }
        AppendDiagnosticsMetadata(text, diagnostics.DirectoryPath);
        text.AppendLine();

        AppendInvariant(text, $"Recent diagnostic events ({events.Count}/{DefaultMaxRecentEvents} maximum)");
        text.AppendLine("------------------------");
        if (events.Count == 0)
        {
            text.AppendLine("No structured error events are currently retained.");
        }
        else
        {
            foreach (var item in events)
                AppendEvent(text, item, dataDirectory);
        }
        text.AppendLine();

        AppendInvariant(text, $"Malformed-response shape summaries ({shapes.Count}/{DefaultMaxResponseShapes} maximum)");
        text.AppendLine("----------------------------------");
        if (shapes.Count == 0)
        {
            text.AppendLine("No value-free response-shape reports are currently retained.");
        }
        else
        {
            foreach (var shape in shapes)
                AppendShape(text, shape, dataDirectory);
        }

        return text.ToString();
    }

    private static void AppendConfiguration(
        StringBuilder text,
        string platform,
        bool active,
        bool credentialStored,
        bool identityStored,
        int pollSeconds,
        bool autoSyncPaused,
        bool libraryFilterEnabled)
    {
        AppendInvariant(text, $"{platform}:");
        AppendInvariant(text, $"  Active validated connection: {YesNo(active)}");
        AppendInvariant(text, $"  Protected credential stored: {YesNo(credentialStored)}");
        AppendInvariant(text, $"  Validated identity stored: {YesNo(identityStored)}");
        AppendInvariant(text, $"  Poll interval: {pollSeconds} seconds");
        AppendInvariant(text, $"  Automatic sync paused: {YesNo(autoSyncPaused)}");
        AppendInvariant(text, $"  Library-only filter enabled: {YesNo(libraryFilterEnabled)}");
    }

    private static void AppendFileMetadata(StringBuilder text, string directory, string fileName)
    {
        try
        {
            var path = Path.Combine(directory, fileName);
            if (!File.Exists(path))
            {
                AppendInvariant(text, $"{fileName}: absent");
                return;
            }

            var info = new FileInfo(path);
            AppendInvariant(text, $"{fileName}: present, {info.Length} bytes, modified UTC {info.LastWriteTimeUtc:O}");
        }
        catch (IOException)
        {
            AppendInvariant(text, $"{fileName}: metadata unavailable (I/O error)");
        }
        catch (UnauthorizedAccessException)
        {
            AppendInvariant(text, $"{fileName}: metadata unavailable (access denied)");
        }
    }

    private static void AppendDiagnosticsMetadata(StringBuilder text, string diagnosticsDirectory)
    {
        try
        {
            var files = Directory.Exists(diagnosticsDirectory)
                ? Directory.GetFiles(diagnosticsDirectory)
                : [];
            long totalBytes = 0;
            foreach (var file in files)
                totalBytes += new FileInfo(file).Length;
            AppendInvariant(text, $"diagnostics: {files.Length} files, {totalBytes} bytes before this report");
        }
        catch (IOException)
        {
            text.AppendLine("diagnostics: metadata unavailable (I/O error)");
        }
        catch (UnauthorizedAccessException)
        {
            text.AppendLine("diagnostics: metadata unavailable (access denied)");
        }
    }

    private static void AppendEvent(StringBuilder text, ReportEvent item, string dataDirectory)
    {
        AppendInvariant(text, $"[{item.TimestampUtc:O}] {SafeSingleLine(item.Severity, dataDirectory, 64)} {SafeSingleLine(item.Platform, dataDirectory, 96)}/{SafeSingleLine(item.Operation, dataDirectory, 128)}");
        AppendInvariant(text, $"  Correlation: {SafeSingleLine(item.CorrelationId, dataDirectory, 64)}");
        AppendInvariant(text, $"  Message: {SafeSingleLine(item.Message, dataDirectory, 2048)}");
        if (!string.IsNullOrWhiteSpace(item.ExceptionType))
            AppendInvariant(text, $"  Exception: {SafeSingleLine(item.ExceptionType, dataDirectory, 256)}");
        if (!string.IsNullOrWhiteSpace(item.ExceptionMessage) &&
            !string.Equals(item.Message, item.ExceptionMessage, StringComparison.Ordinal))
        {
            AppendInvariant(text, $"  Exception message: {SafeSingleLine(item.ExceptionMessage, dataDirectory, 2048)}");
        }

        var stack = SanitizeStack(item.StackTrace, dataDirectory);
        if (stack.Length > 0)
        {
            text.AppendLine("  Source/stack:");
            foreach (var line in stack)
                AppendInvariant(text, $"    {line}");
        }
        text.AppendLine();
    }

    private static void AppendShape(
        StringBuilder text,
        ResponseShapeSummary item,
        string dataDirectory)
    {
        AppendInvariant(text, $"[{item.TimestampUtc:O}] {SafeSingleLine(item.Platform, dataDirectory, 96)}/{SafeSingleLine(item.Operation, dataDirectory, 128)}");
        AppendInvariant(text, $"  Correlation: {SafeSingleLine(item.CorrelationId, dataDirectory, 64)}");
        AppendInvariant(text, $"  Original payload length: {item.PayloadByteLength} bytes");
        text.AppendLine("  Value-free shape:");
        var shape = SanitizeForSharing(item.ShapeJson, dataDirectory, MaxShapeChars);
        foreach (var line in shape.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            AppendInvariant(text, $"    {line}");
        text.AppendLine();
    }

    private static ReportEvent[] ReadRecentEvents(string directory, int maximum)
    {
        var retained = new Queue<ReportEvent>(maximum);
        foreach (var path in EventFilesOldestFirst(directory))
        {
            try
            {
                foreach (var line in File.ReadLines(path))
                {
                    if (!TryParseEvent(line, out var item)) continue;
                    retained.Enqueue(item);
                    if (retained.Count > maximum) retained.Dequeue();
                }
            }
            catch (IOException)
            {
                // A concurrently rotating log is optional evidence; keep what was readable.
            }
            catch (UnauthorizedAccessException)
            {
                // The report itself can still be useful without a locked event file.
            }
        }
        return retained.OrderBy(item => item.TimestampUtc).ToArray();
    }

    private static string[] EventFilesOldestFirst(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return [];
            return Directory.GetFiles(directory, "events*.ndjson")
                .OrderBy(EventFileOrder)
                .ToArray();
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static int EventFileOrder(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        if (string.Equals(name, "events", StringComparison.OrdinalIgnoreCase)) return 0;
        var suffix = name.StartsWith("events.", StringComparison.OrdinalIgnoreCase)
            ? name[7..]
            : "";
        return int.TryParse(suffix, out var archive) ? -archive : -1000;
    }

    private static bool TryParseEvent(string line, out ReportEvent item)
    {
        item = default!;
        if (string.IsNullOrWhiteSpace(line)) return false;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            item = new ReportEvent(
                DateTimeValue(root, "timestampUtc"),
                StringValue(root, "severity"),
                StringValue(root, "platform"),
                StringValue(root, "operation"),
                StringValue(root, "correlationId"),
                StringValue(root, "message"),
                OptionalStringValue(root, "exceptionType"),
                OptionalStringValue(root, "exceptionMessage"),
                OptionalStringValue(root, "stackTrace"));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static ResponseShapeSummary[] ReadRecentShapes(string directory, int maximum)
    {
        string[] paths;
        try
        {
            if (!Directory.Exists(directory)) return [];
            paths = Directory.GetFiles(directory, "*-response*.json")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Take(maximum)
                .ToArray();
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }

        var results = new List<ResponseShapeSummary>(paths.Length);
        foreach (var path in paths)
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                var root = document.RootElement;
                if (!root.TryGetProperty("shape", out var shape)) continue;
                results.Add(new ResponseShapeSummary(
                    DateTimeValue(root, "timestampUtc"),
                    StringValue(root, "platform"),
                    StringValue(root, "operation"),
                    StringValue(root, "correlationId"),
                    IntValue(root, "payloadByteLength"),
                    shape.GetRawText()));
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
            catch (JsonException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }
        return results.OrderBy(item => item.TimestampUtc).ToArray();
    }

    private static string[] SanitizeStack(string? value, string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        var sanitized = SanitizeForSharing(value, dataDirectory, MaxStackChars);
        return sanitized.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .Take(MaxStackLines)
            .ToArray();
    }

    private static string SafeSingleLine(string? value, string dataDirectory, int maxChars) =>
        SanitizeForSharing(value, dataDirectory, maxChars)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();

    internal static string SanitizeForSharing(string? value, string dataDirectory, int maxChars)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var sanitized = DiagnosticLog.RedactText(value, maxChars);
        sanitized = StackSourcePathPattern.Replace(sanitized, match =>
        {
            var rawPath = match.Groups["path"].Value.Replace('\\', '/');
            const string repositoryMarker = "/AchievementTracker/";
            var markerIndex = rawPath.LastIndexOf(
                repositoryMarker, StringComparison.OrdinalIgnoreCase);
            var displayPath = markerIndex >= 0
                ? rawPath[(markerIndex + repositoryMarker.Length)..]
                : $"[local-path]/{Path.GetFileName(rawPath)}";
            return $"in {displayPath}:line {match.Groups["line"].Value}";
        });
        sanitized = AbsoluteWindowsPathPattern.Replace(sanitized, "[local-path]");

        foreach (var sensitivePath in new[]
                 {
                     dataDirectory,
                     dataDirectory.Replace('\\', '/'),
                     Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                     Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).Replace('\\', '/'),
                 })
        {
            if (sensitivePath.Length > 0)
                sanitized = sanitized.Replace(
                    sensitivePath, "[local-path]", StringComparison.OrdinalIgnoreCase);
        }

        if (Environment.UserName.Length >= 3)
            sanitized = sanitized.Replace(
                Environment.UserName, "[windows-user]", StringComparison.OrdinalIgnoreCase);
        if (Environment.MachineName.Length >= 3)
            sanitized = sanitized.Replace(
                Environment.MachineName, "[machine]", StringComparison.OrdinalIgnoreCase);
        return sanitized.Length <= maxChars ? sanitized : sanitized[..maxChars] + "…";
    }

    private static string RedactKnownSettings(string report, AppSettings settings)
    {
        var sensitiveValues = new[]
            {
                settings.ApiKeyProtected,
                settings.SteamId64,
                settings.SteamAccountInput,
                settings.PersonaName,
                settings.XboxApiKeyProtected,
                settings.XboxXuid,
                settings.XboxGamertag,
                settings.PsnNpssoProtected,
                settings.PsnAccountId,
                settings.PsnOnlineId,
            }
            .Where(value => !string.IsNullOrWhiteSpace(value) && value.Length >= 4)
            .Select(value => value!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(value => value.Length);

        foreach (var sensitiveValue in sensitiveValues)
        {
            report = report.Replace(
                sensitiveValue, "[account-data]", StringComparison.OrdinalIgnoreCase);
        }
        return report;
    }

    /// <summary>
    /// Every distinct fault in the report, newest first, with how often each appeared. A
    /// report often contains one failure repeated — collapsing those is what makes the list
    /// readable, and the count is itself a signal (a fault seen 30 times is a loop, not a
    /// one-off).
    /// </summary>
    private static List<FaultSummary> DistinctFaults(IReadOnlyList<ReportEvent> events)
    {
        var order = new List<string>();
        var byCode = new Dictionary<string, FaultSummary>(StringComparer.Ordinal);

        // Newest first, so the first sighting of a code is also its most recent one.
        foreach (var item in events.OrderByDescending(e => e.TimestampUtc))
        {
            var code = FaultSignature.Compute(item.ExceptionType, item.StackTrace, item.Operation);
            if (code is null) continue;

            if (byCode.TryGetValue(code, out var existing))
            {
                byCode[code] = existing with { Count = existing.Count + 1 };
                continue;
            }

            order.Add(code);
            byCode[code] = new FaultSummary(
                code, item.ExceptionType ?? "", item.Platform, item.Operation, 1);
        }

        return [.. order.Select(code => byCode[code])];
    }

    private static void TrimOldReports(string directory, int maximum)
    {
        try
        {
            foreach (var path in Directory.GetFiles(directory, "bug-report-*.txt")
                         .OrderByDescending(File.GetLastWriteTimeUtc)
                         .Skip(maximum))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Retention is best effort; a locked report must not discard the new one.
        }
        catch (UnauthorizedAccessException)
        {
            // The user can still use the new report when an older file is locked.
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string StringValue(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static string? OptionalStringValue(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static DateTimeOffset DateTimeValue(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.TryGetDateTimeOffset(out var parsed)
            ? parsed
            : DateTimeOffset.MinValue;

    private static int IntValue(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.TryGetInt32(out var parsed)
            ? parsed
            : 0;

    private static string YesNo(bool value) => value ? "Yes" : "No";

    private static void AppendInvariant(StringBuilder text, FormattableString value) =>
        text.AppendLine(value.ToString(CultureInfo.InvariantCulture));

    private static TimeSpan ProcessAge()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var age = DateTime.Now - process.StartTime;
        return age < TimeSpan.Zero ? TimeSpan.Zero : age;
    }

    private static string FormatDuration(TimeSpan duration) =>
        $"{(int)duration.TotalHours}h {duration.Minutes}m {duration.Seconds}s";

    private static string FormatUtcOffset(TimeSpan offset)
    {
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        var absolute = offset.Duration();
        return $"{sign}{(int)absolute.TotalHours:00}:{absolute.Minutes:00}";
    }

    private sealed record ReportEvent(
        DateTimeOffset TimestampUtc,
        string Severity,
        string Platform,
        string Operation,
        string CorrelationId,
        string Message,
        string? ExceptionType,
        string? ExceptionMessage,
        string? StackTrace);

    /// <summary>One distinct failure in a report: its code, what it was, and how often.</summary>
    private sealed record FaultSummary(
        string Code,
        string ExceptionType,
        string Platform,
        string Operation,
        int Count);

    private sealed record ResponseShapeSummary(
        DateTimeOffset TimestampUtc,
        string Platform,
        string Operation,
        string CorrelationId,
        int PayloadByteLength,
        string ShapeJson);
}

public sealed record BugReportResult(
    string FilePath,
    string Reference,
    int IncludedEventCount,
    int IncludedResponseShapeCount,
    /// <summary>The fault code to quote when reporting, or null when nothing failed.</summary>
    string? FaultCode,
    /// <summary>This installation's random identifier, shared by every report it produces.</summary>
    string InstallationId);
