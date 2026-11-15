using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AchievementTracker.Core.Services;

/// <summary>
/// A short, stable code identifying WHAT went wrong, so two people reporting the same crash
/// produce the same code (owner request, 14 August 2026: <i>"if someone gets a crash when
/// they click on a game… then i get the same bug report from someone else"</i>).
/// </summary>
/// <remarks>
/// <para>
/// The existing report reference is a fresh GUID: it identifies the REPORT, which is the
/// opposite of what grouping needs. This identifies the FAULT.
/// </para>
/// <para>
/// <b>What it is computed from, and why.</b> The exception type plus the top few stack frames
/// reduced to method identities — no file paths, no line numbers, no parameter lists.
/// Line numbers move whenever anything above them is edited, so including them would give the
/// same bug a new code at every release and defeat the entire purpose. Method identities
/// survive edits, so a fault reported against 0.53.0 still matches the same fault reported
/// against 0.54.0 — which is exactly when grouping is most valuable.
/// </para>
/// <para>
/// Async frames are normalised too: the compiler's state-machine suffix carries an ordinal
/// (<c>&lt;LoadAsync&gt;d__42</c>) that changes when unrelated methods are added to the same
/// type, so the digits are dropped.
/// </para>
/// </remarks>
public static class FaultSignature
{
    /// <summary>Crockford's alphabet — no I, L, O or U, so a code read aloud or retyped survives.</summary>
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    private const int FramesInSignature = 3;

    private static readonly Regex FramePattern = new(
        @"^\s*at\s+(?<frame>[^\r\n]+?)(?:\s+in\s+.*)?$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static readonly Regex StateMachineOrdinal = new(
        @"d__\d+", RegexOptions.CultureInvariant);

    /// <summary>
    /// Code review STO-19 (easy item 40, 15 November 2026): the compiler's names for lambdas,
    /// closures and local functions carry ordinals too (<c>&lt;&gt;c__DisplayClass12_0</c>,
    /// <c>&lt;Load&gt;b__12_3</c>, <c>&lt;Load&gt;g__Local|12_0</c>) that move when an unrelated
    /// lambda is added to the same type, so one fault got a new code at the next release.
    /// </summary>
    private static readonly Regex LambdaOrdinal = new(
        @"(?<=__DisplayClass|b__)\d+(?:_\d+)?|(?<=g__[A-Za-z0-9_]+)\|\d+_\d+", RegexOptions.CultureInvariant);

    private static readonly Regex GenericArguments = new(
        @"\[[^\]]*\]", RegexOptions.CultureInvariant);

    /// <summary>
    /// The fault code for one failure, six characters, or null when there is no
    /// exception to identify — a report about something merely behaving oddly has no fault,
    /// and inventing one would group unrelated reports together.
    /// </summary>
    public static string? Compute(string? exceptionType, string? stackTrace, string? operation)
    {
        if (string.IsNullOrWhiteSpace(exceptionType)) return null;

        var canonical = new StringBuilder();
        canonical.Append(exceptionType.Trim());

        var frames = ExtractFrames(stackTrace);
        if (frames.Count > 0)
        {
            foreach (var frame in frames) canonical.Append('\n').Append(frame);
        }
        else
        {
            // No usable frames: fall back to the operation, so that (say) every
            // TimeoutException in the app does not collapse into one code.
            canonical.Append("\n@").Append(operation?.Trim() ?? "");
        }

        return Encode(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));
    }

    /// <summary>
    /// The method identities of the top <see cref="FramesInSignature"/> frames, normalised so
    /// the same code survives edits elsewhere in the file.
    /// </summary>
    internal static List<string> ExtractFrames(string? stackTrace)
    {
        var frames = new List<string>();
        if (string.IsNullOrWhiteSpace(stackTrace)) return frames;

        foreach (Match match in FramePattern.Matches(stackTrace))
        {
            var frame = match.Groups["frame"].Value.Trim();

            // Drop the parameter list: generic rendering and nullability annotations vary.
            var parenthesis = frame.IndexOf('(');
            if (parenthesis > 0) frame = frame[..parenthesis];

            frame = GenericArguments.Replace(frame, "");
            frame = StateMachineOrdinal.Replace(frame, "d__");
            frame = LambdaOrdinal.Replace(frame, "");
            frame = frame.Trim();

            if (frame.Length == 0) continue;
            frames.Add(frame);
            if (frames.Count == FramesInSignature) break;
        }

        return frames;
    }

    /// <summary>
    /// Six base-32 characters of the hash, unbroken: <c>ABCDEF</c>.
    /// </summary>
    /// <remarks>
    /// This was originally grouped as <c>ABC-DEF</c>, on the reasoning that a code read aloud
    /// or retyped is easier in short chunks. That reasoning died with the instruction to quote
    /// the code (owner, 14 August 2026) — nobody types it, because it is in the report's FILE
    /// NAME. There the separator actively hurt: <c>bug-report-8AY-GP6-Y8SGZK-…</c> reads as
    /// four ambiguous chunks rather than three clean fields. Changed while no build had
    /// reached anyone, so no already-issued code is rendered two ways.
    /// </remarks>
    private static string Encode(byte[] hash)
    {
        // 30 bits is ~1.07 billion codes — far beyond collision range for a personal app,
        // while staying short enough to read at a glance in a file name.
        var bits = ((uint)hash[0] << 22) | ((uint)hash[1] << 14) | ((uint)hash[2] << 6) | ((uint)hash[3] >> 2);
        var code = new char[6];
        for (var i = 0; i < 6; i++)
        {
            var shift = 25 - (i * 5);
            code[i] = Alphabet[(int)((bits >> shift) & 0x1F)];
        }
        return new string(code);
    }

    /// <summary>
    /// A random six-character identifier for one installation, so the owner can tell which
    /// reports came from the same person without being told who that person is. Random by
    /// design — never derived from hardware, account, or user name.
    /// </summary>
    public static string NewInstallationId()
    {
        Span<byte> bytes = stackalloc byte[6];
        RandomNumberGenerator.Fill(bytes);
        var code = new char[6];
        for (var i = 0; i < 6; i++) code[i] = Alphabet[bytes[i] & 0x1F];
        return new string(code);
    }
}
