using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.Core.Services;

/// <summary>
/// Local-only, bounded structured diagnostics. It never uploads data and never
/// writes HTTP response values: malformed responses are reduced to JSON shape
/// reports before they reach disk.
/// </summary>
public sealed class DiagnosticLog
{
    public const long DefaultMaxEventLogBytes = 512 * 1024;
    public const int DefaultMaxEventArchives = 3;
    public const int DefaultMaxResponseReports = 4;

    private const int MaxMessageChars = 4 * 1024;
    private const int MaxStackChars = 24 * 1024;
    private const int MaxShapeDepth = 8;
    private const int MaxShapeNodes = 512;
    private const int MaxShapeProperties = 96;
    private const int MaxArraySamples = 3;

    private static readonly Regex HeaderSecretPattern = new(
        @"(?im)\b(?:Authorization|X-Authorization|Cookie|Set-Cookie)\s*:\s*[^\r\n]*",
        RegexOptions.CultureInvariant);
    private static readonly Regex NamedSecretPattern = new(
        @"(?i)(\""?(?:npsso|api[_-]?key|access[_-]?token|refresh[_-]?token|client[_-]?secret)\""?\s*[:=]\s*)(?:\""[^\""\r\n]*\""|'[^'\r\n]*'|[^\s,;]+)",
        RegexOptions.CultureInvariant);
    private static readonly Regex BearerPattern = new(
        @"(?i)\bBearer\s+[A-Za-z0-9._~+/=-]+",
        RegexOptions.CultureInvariant);
    private static readonly Regex UrlPattern = new(
        @"(?i)https?://[^\s\""'<>]+",
        RegexOptions.CultureInvariant);
    private static readonly Regex SensitivePropertyPattern = new(
        @"(?i)(?:authorization|cookie|npsso|api.?key|access.?token|refresh.?token|secret)",
        RegexOptions.CultureInvariant);
    private static readonly Regex ValueLikePropertyPattern = new(
        @"(?:\d|[\s@:/\\])",
        RegexOptions.CultureInvariant);

    private static DiagnosticLog _current = new(AppPaths.DiagnosticsDir, "unknown");

    private readonly object _gate = new();
    private readonly long _maxEventLogBytes;
    private readonly int _maxEventArchives;
    private readonly int _maxResponseReports;

    public DiagnosticLog(
        string directoryPath,
        string appVersion,
        long maxEventLogBytes = DefaultMaxEventLogBytes,
        int maxEventArchives = DefaultMaxEventArchives,
        int maxResponseReports = DefaultMaxResponseReports)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(appVersion);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEventLogBytes, 512);
        ArgumentOutOfRangeException.ThrowIfNegative(maxEventArchives);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxResponseReports, 1);

        DirectoryPath = Path.GetFullPath(directoryPath);
        AppVersion = RedactText(appVersion, 64);
        _maxEventLogBytes = maxEventLogBytes;
        _maxEventArchives = maxEventArchives;
        _maxResponseReports = maxResponseReports;
    }

    public static DiagnosticLog Current => Volatile.Read(ref _current);

    /// <summary>
    /// Sets the process-wide sink before clients/watchers are constructed. The
    /// deterministic runner uses this seam to isolate every failure-path write.
    /// </summary>
    public static void ConfigureForProcess(DiagnosticLog diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        Volatile.Write(ref _current, diagnostics);
    }

    public string DirectoryPath { get; }
    public string AppVersion { get; }

    /// <summary>Creates the local folder for the user-facing Open diagnostics action.</summary>
    public void EnsureDirectory() => Directory.CreateDirectory(DirectoryPath);

    /// <summary>Writes a redacted structured exception event and returns its correlation ID.</summary>
    public string WriteException(
        string platform,
        string operation,
        Exception exception,
        string severity = "Error",
        string? message = null)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var correlationId = CreateCorrelationId();
        WriteEvent(correlationId, platform, operation, severity,
            message ?? exception.Message, exception);
        return correlationId;
    }

    /// <summary>
    /// Writes a non-failure diagnostic note. Severity defaults to Info, which
    /// <see cref="ReadRecentFailures"/> skips ON PURPOSE — a note explains behaviour, and
    /// the Health page's failure list must stay a list of failures or it stops being worth
    /// reading (the rule 0.52.31 was built around). Notes live in <c>events.ndjson</c> for
    /// whoever is diagnosing.
    /// <para>
    /// Unlike <see cref="WritePerf"/> this may carry service-side identifiers such as title
    /// ids and device kinds — they are what the note is FOR. It must still never carry
    /// credentials or personal data; the shared redaction applies either way.
    /// </para>
    /// </summary>
    public string WriteNote(string platform, string operation, string message,
        string severity = "Info")
    {
        var correlationId = CreateCorrelationId();
        WriteEvent(correlationId, platform, operation, severity, message, null);
        return correlationId;
    }

    /// <summary>
    /// Writes a value-free timing event (M-09 measurement evidence). Callers may put only
    /// durations, counts, and fixed flags in <paramref name="detail"/> — never names,
    /// identifiers, or response values.
    /// </summary>
    public string WritePerf(string platform, string operation, TimeSpan elapsed, string? detail = null)
    {
        var correlationId = CreateCorrelationId();
        var suffix = string.IsNullOrEmpty(detail) ? "" : $" ({detail})";
        WriteEvent(correlationId, platform, operation, "Info",
            $"Timed: {(long)elapsed.TotalMilliseconds} ms{suffix}", null);
        return correlationId;
    }

    /// <summary>
    /// Writes a value-free response-shape report plus a correlated event. No
    /// response string/number/Boolean value is serialized.
    /// </summary>
    [SuppressMessage("Design", "CA1031", Justification =
        "Diagnostics are deliberately fail-soft and must never replace the platform failure path.")]
    public string WriteResponseShape(
        string platform,
        string operation,
        string? responseBody,
        Exception? exception = null)
    {
        var correlationId = CreateCorrelationId();
        lock (_gate)
        {
            try
            {
                var report = new ResponseShapeReport(
                    DateTimeOffset.UtcNow,
                    AppVersion,
                    SafeLabel(platform, "Unknown"),
                    SafeLabel(operation, "Unknown"),
                    correlationId,
                    responseBody is null ? 0 : Encoding.UTF8.GetByteCount(responseBody),
                    DescribePayload(responseBody));
                Directory.CreateDirectory(DirectoryPath);
                var activePath = ResponsePath(platform, archive: null);
                RotateResponseReports(platform, activePath);
                File.WriteAllText(activePath,
                    JsonSerializer.Serialize(report, JsonOptions.Pretty),
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
            catch (Exception)
            {
                // Diagnostics must never replace the platform failure being reported.
            }
        }

        WriteEvent(correlationId, platform, operation, "Error",
            "A malformed response shape was captured without response values.", exception);
        return correlationId;
    }

    [SuppressMessage("Design", "CA1031", Justification =
        "Diagnostics are deliberately fail-soft and must never replace the error being recorded.")]
    private void WriteEvent(
        string correlationId,
        string platform,
        string operation,
        string severity,
        string message,
        Exception? exception)
    {
        lock (_gate)
        {
            try
            {
                var entry = new DiagnosticEvent(
                    DateTimeOffset.UtcNow,
                    AppVersion,
                    SafeLabel(severity, "Error"),
                    SafeLabel(platform, "Unknown"),
                    SafeLabel(operation, "Unknown"),
                    correlationId,
                    RedactText(message, MaxMessageChars),
                    exception?.GetType().FullName,
                    exception is null ? null : RedactText(exception.Message, MaxMessageChars),
                    exception is null ? null : RedactText(exception.StackTrace ?? "", MaxStackChars));
                var line = JsonSerializer.Serialize(entry, JsonOptions.Compact) + Environment.NewLine;
                Directory.CreateDirectory(DirectoryPath);
                var activePath = Path.Combine(DirectoryPath, "events.ndjson");
                RotateEventLog(activePath, Encoding.UTF8.GetByteCount(line));
                File.AppendAllText(activePath, line,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
            catch (Exception)
            {
                // Logging is deliberately fail-soft.
            }
        }
    }

    private void RotateEventLog(string activePath, int incomingBytes)
    {
        if (!File.Exists(activePath) || new FileInfo(activePath).Length + incomingBytes <= _maxEventLogBytes)
            return;

        if (_maxEventArchives == 0)
        {
            File.Delete(activePath);
            return;
        }

        for (var archive = _maxEventArchives; archive >= 1; archive--)
        {
            var target = EventArchivePath(archive);
            if (archive == _maxEventArchives && File.Exists(target)) File.Delete(target);
            var source = archive == 1 ? activePath : EventArchivePath(archive - 1);
            if (File.Exists(source)) File.Move(source, target, overwrite: true);
        }
    }

    private void RotateResponseReports(string platform, string activePath)
    {
        for (var archive = _maxResponseReports - 1; archive >= 1; archive--)
        {
            var target = ResponsePath(platform, archive);
            if (archive == _maxResponseReports - 1 && File.Exists(target)) File.Delete(target);
            var source = archive == 1 ? activePath : ResponsePath(platform, archive - 1);
            if (File.Exists(source)) File.Move(source, target, overwrite: true);
        }

        if (_maxResponseReports == 1 && File.Exists(activePath)) File.Delete(activePath);
    }

    private string EventArchivePath(int archive) =>
        Path.Combine(DirectoryPath, $"events.{archive}.ndjson");

    private string ResponsePath(string platform, int? archive) => Path.Combine(
        DirectoryPath,
        $"{PlatformSlug(platform)}-response{(archive is null ? "" : $".{archive}")}.json");

    private static string PlatformSlug(string platform) => platform.Trim().ToUpperInvariant() switch
    {
        "XBOX" => "xbox",
        "PLAYSTATION" or "PSN" => "playstation",
        "STEAM" => "steam",
        _ => "platform",
    };

    private static ShapeNode DescribePayload(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return new ShapeNode("Empty", 0, null, null, null);
        try
        {
            using var document = JsonDocument.Parse(body);
            var remainingNodes = MaxShapeNodes;
            return DescribeElement(document.RootElement, 0, ref remainingNodes);
        }
        catch (JsonException)
        {
            return new ShapeNode("InvalidJson", null, null, null, null);
        }
    }

    private static ShapeNode DescribeElement(JsonElement element, int depth, ref int remainingNodes)
    {
        if (depth >= MaxShapeDepth || remainingNodes-- <= 0)
            return new ShapeNode(element.ValueKind.ToString(), null, null, null, true);

        if (element.ValueKind == JsonValueKind.Object)
        {
            var all = element.EnumerateObject().ToList();
            var properties = new List<ShapeProperty>();
            foreach (var property in all.Take(MaxShapeProperties))
            {
                if (remainingNodes <= 0) break;
                properties.Add(new ShapeProperty(
                    SafePropertyName(property.Name),
                    DescribeElement(property.Value, depth + 1, ref remainingNodes)));
            }
            return new ShapeNode("Object", null, all.Count, properties,
                all.Count > properties.Count ? true : null);
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            var count = element.GetArrayLength();
            var samples = new List<ShapeNode>();
            foreach (var item in element.EnumerateArray().Take(MaxArraySamples))
            {
                if (remainingNodes <= 0) break;
                samples.Add(DescribeElement(item, depth + 1, ref remainingNodes));
            }
            return new ShapeNode("Array", count, null, samples,
                count > samples.Count ? true : null);
        }

        return new ShapeNode(element.ValueKind.ToString(), null, null, null, null);
    }

    private static string SafePropertyName(string value)
    {
        if (SensitivePropertyPattern.IsMatch(value)) return "[sensitive-property]";
        // API objects can occasionally be dictionaries keyed by account/title
        // IDs. Keep useful contract field names while refusing key shapes that
        // look like user data rather than schema.
        if (value.Length > 64 || ValueLikePropertyPattern.IsMatch(value)) return "[data-key]";
        return RedactText(value, 96);
    }

    private static string SafeLabel(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : RedactText(value, 96);

    internal static string RedactText(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var truncated = value.Length > maxChars;
        var candidate = truncated ? value[..maxChars] : value;
        var redacted = HeaderSecretPattern.Replace(candidate, "[redacted-header]");
        redacted = NamedSecretPattern.Replace(redacted, "$1[redacted]");
        redacted = BearerPattern.Replace(redacted, "Bearer [redacted]");
        redacted = UrlPattern.Replace(redacted, "[redacted-url]");
        if (redacted.Length > maxChars) redacted = redacted[..maxChars];
        return truncated ? redacted + "…" : redacted;
    }

    private static string CreateCorrelationId() => Guid.NewGuid().ToString("N");

    /// <summary>A redacted recent-failure summary for the Health page (0.50.4).</summary>
    public sealed record RecentFailure(
        DateTimeOffset TimestampUtc,
        string Severity,
        string Platform,
        string Operation,
        string CorrelationId);

    /// <summary>
    /// The newest non-Info events from the active event log, oldest first. The
    /// entries were redacted at write time and this reads only labels, never
    /// message text. Fail-soft: an unreadable log yields an empty list.
    /// </summary>
    [SuppressMessage("Design", "CA1031", Justification =
        "The health page must render whatever the log allows; a torn log line is not an error.")]
    public IReadOnlyList<RecentFailure> ReadRecentFailures(int max)
    {
        try
        {
            var path = Path.Combine(DirectoryPath, "events.ndjson");
            if (!File.Exists(path)) return [];
            var failures = new List<RecentFailure>();
            // FileShare.ReadWrite | Delete, never the File.ReadLines default share: the
            // writer appends fail-soft and SWALLOWS a sharing violation, so a reader
            // holding plain FileShare.Read could make WriteEvent silently DROP a genuine
            // entry — the failure list eating the very failures it exists to show
            // (found 14 Aug 2026: the new Presence.Connect check flaked ~1 run in 3,
            // and the missing entries turned out to be lost at WRITE time to this
            // reader's own poll). A torn tail line is already tolerated per-line below.
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var lineReader = new StreamReader(stream);
            while (lineReader.ReadLine() is { } line)
            {
                try
                {
                    var entry = JsonSerializer.Deserialize<DiagnosticEvent>(line, JsonOptions.Compact);
                    if (entry is null ||
                        entry.Severity.Equals("Info", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    failures.Add(new RecentFailure(entry.TimestampUtc, entry.Severity,
                        entry.Platform, entry.Operation, entry.CorrelationId));
                }
                catch (JsonException)
                {
                    // A torn or foreign line is skipped, never fatal.
                }
            }

            return failures.Count <= max ? failures : failures[^max..];
        }
        catch (Exception)
        {
            return [];
        }
    }

    private sealed record DiagnosticEvent(
        DateTimeOffset TimestampUtc,
        string Version,
        string Severity,
        string Platform,
        string Operation,
        string CorrelationId,
        string Message,
        string? ExceptionType,
        string? ExceptionMessage,
        string? StackTrace);

    private sealed record ResponseShapeReport(
        DateTimeOffset TimestampUtc,
        string Version,
        string Platform,
        string Operation,
        string CorrelationId,
        int PayloadByteLength,
        ShapeNode Shape);

    private sealed record ShapeNode(
        string Kind,
        int? ItemCount,
        int? PropertyCount,
        object? Children,
        bool? Truncated);

    private sealed record ShapeProperty(string Name, ShapeNode Shape);

    private static class JsonOptions
    {
        internal static readonly JsonSerializerOptions Compact = new(JsonSerializerDefaults.Web);
        internal static readonly JsonSerializerOptions Pretty = new(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
        };
    }
}
