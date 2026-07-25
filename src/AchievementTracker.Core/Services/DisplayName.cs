using System.Text;

namespace AchievementTracker.Core.Services;

/// <summary>
/// Display-name hygiene for service-supplied game names. Live-observed
/// 25 July 2026 across all three platforms: Sony ships several trophy titles
/// with a trailing "\n" (rendered as an empty second line — visibly taller
/// library rows, owner-reported via the two Overcooked games) and an embedded
/// no-break space; Xbox and Steam ship leading/trailing spaces. Every
/// whitespace or control-character run collapses to one plain space, trimmed.
/// Cached rows heal on their next library sync because upserts overwrite names.
/// </summary>
public static class DisplayName
{
    public static string Clean(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var builder = new StringBuilder(raw.Length);
        var pendingSpace = false;
        foreach (var c in raw)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }
            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }
            builder.Append(c);
        }
        return builder.ToString();
    }
}
