using System.Globalization;

namespace AchievementTracker.Core.Services;

/// <summary>Storage ids for what happened to an achievement or trophy definition between two syncs.</summary>
public static class ContentChangeKinds
{
    public const string Added = "added";
    public const string Renamed = "renamed";
    public const string Described = "described";
    public const string Removed = "removed";

    /// <summary>Marker in <c>new_value</c> of a removed row: the owner had earned it when it went.</summary>
    public const string RemovedEarned = "earned";
}

/// <summary>The two texts a definition carries that the owner reads: its name and its description.</summary>
public sealed record ContentItemText(string Name, string Description);

/// <summary>One detected change, before it is stored.</summary>
public sealed record DetectedContentChange(
    string Kind, string ItemKey, string ItemName, string? OldValue, string? NewValue);

/// <summary>One stored change (0.55.26), read back for the pane's Changes popup.</summary>
public sealed record ContentChange(
    long Id, string Kind, string ItemKey, string ItemName, string? OldValue, string? NewValue,
    DateTimeOffset ObservedAt, bool Seen);

/// <summary>
/// The content-detection leftovers (register item 47, built 23 September 2026 on the owner's
/// "leftovers"; his picks: the history lives behind a Changes button beside Tags, and a change
/// is badge-only, never a toast or a row glow). The 0.49.5 delta batches noticed ADDED rows
/// and nothing else: a renamed or re-described achievement was overwritten in silence, and a
/// removed one vanished from the list, its unlock surviving in the history under a fallback
/// name. This diff notices all four on every platform, from the definitions the sync already
/// holds, and the storage keeps the removed row's last name so the history can still say it.
/// </summary>
public static class ContentChangeDetector
{
    /// <summary>
    /// Pure. <paramref name="prior"/> is what the cache held, <paramref name="current"/> what
    /// the complete response holds, <paramref name="earned"/> the keys the owner had unlocked
    /// before the save. Keys match case-insensitively (Steam api names arrive in either
    /// case); a text comparison is exact, so a punctuation fix counts and a case-only change
    /// counts too. Order: additions, renames, descriptions, removals, each in the order the
    /// response (or the cache) listed them.
    /// </summary>
    public static IReadOnlyList<DetectedContentChange> Diff(
        IReadOnlyDictionary<string, ContentItemText> prior,
        IReadOnlyDictionary<string, ContentItemText> current,
        IReadOnlySet<string> earned)
    {
        ArgumentNullException.ThrowIfNull(prior);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(earned);
        var results = new List<DetectedContentChange>();
        var priorByKey = new Dictionary<string, (string Key, ContentItemText Text)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, text) in prior) priorByKey[key] = (key, text);
        var currentKeys = new HashSet<string>(current.Keys, StringComparer.OrdinalIgnoreCase);

        foreach (var (key, text) in current)
        {
            if (!priorByKey.ContainsKey(key))
                results.Add(new DetectedContentChange(ContentChangeKinds.Added, key, text.Name, null, text.Name));
        }
        foreach (var (key, text) in current)
        {
            if (!priorByKey.TryGetValue(key, out var was)) continue;
            if (!string.Equals(was.Text.Name, text.Name, StringComparison.Ordinal))
                results.Add(new DetectedContentChange(ContentChangeKinds.Renamed, key, text.Name, was.Text.Name, text.Name));
        }
        foreach (var (key, text) in current)
        {
            if (!priorByKey.TryGetValue(key, out var was)) continue;
            // Only text changing to different text is a change (review M15, owner decision D6,
            // 26 Sept 2026). A hidden achievement's description flips between blank and filled
            // whenever two sources disagree about hiding it (Steam's schema leaves it blank, the
            // player data fills it), which recorded false "description changed" entries.
            if (string.IsNullOrWhiteSpace(was.Text.Description) || string.IsNullOrWhiteSpace(text.Description))
                continue;
            if (!string.Equals(was.Text.Description, text.Description, StringComparison.Ordinal))
                results.Add(new DetectedContentChange(ContentChangeKinds.Described, key, text.Name, was.Text.Description, text.Description));
        }
        foreach (var (key, text) in prior)
        {
            if (currentKeys.Contains(key)) continue;
            var hadEarned = earned.Contains(key)
                || earned.Any(e => string.Equals(e, key, StringComparison.OrdinalIgnoreCase));
            results.Add(new DetectedContentChange(ContentChangeKinds.Removed, key, text.Name, text.Name,
                hadEarned ? ContentChangeKinds.RemovedEarned : null));
        }
        return results;
    }
}

/// <summary>What the Changes popup says about each stored change, in the platform's own word.</summary>
public static class ContentChangeText
{
    /// <summary>Rows the popup keeps per game; older ones are pruned at the next save.</summary>
    public const int KeptPerGame = 200;

    /// <summary>
    /// One line per change, except additions, which group by the moment they were observed:
    /// "Added 5 achievements: A, B, C, D, E" (first four named, then "and N more").
    /// Returns (text, when, unseen) in the order given, newest first when the input is.
    /// </summary>
    public static IReadOnlyList<(string Text, DateTimeOffset When, bool Unseen)> Lines(
        IReadOnlyList<ContentChange> changes, bool saysTrophy)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var results = new List<(string, DateTimeOffset, bool)>();
        var i = 0;
        while (i < changes.Count)
        {
            var change = changes[i];
            if (change.Kind == ContentChangeKinds.Added)
            {
                var batch = new List<ContentChange>();
                var j = i;
                while (j < changes.Count && changes[j].Kind == ContentChangeKinds.Added
                       && changes[j].ObservedAt == change.ObservedAt)
                    batch.Add(changes[j++]);
                results.Add((AddedLine(batch, saysTrophy), change.ObservedAt, batch.Any(c => !c.Seen)));
                i = j;
                continue;
            }
            results.Add((Describe(change), change.ObservedAt, !change.Seen));
            i++;
        }
        return results;
    }

    /// <summary>The one-line wording of a single non-addition change.</summary>
    public static string Describe(ContentChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        return change.Kind switch
        {
            ContentChangeKinds.Renamed => $"Renamed \"{change.OldValue}\" to \"{change.NewValue}\"",
            ContentChangeKinds.Described => $"\"{change.ItemName}\": description changed",
            ContentChangeKinds.Removed => change.NewValue == ContentChangeKinds.RemovedEarned
                ? $"Removed \"{change.ItemName}\" (you had earned it)"
                : $"Removed \"{change.ItemName}\"",
            _ => $"Added \"{change.ItemName}\"",
        };
    }

    private static string AddedLine(IReadOnlyList<ContentChange> batch, bool saysTrophy)
    {
        var noun = batch.Count == 1
            ? (saysTrophy ? "trophy" : "achievement")
            : (saysTrophy ? "trophies" : "achievements");
        var names = batch.Take(4).Select(c => c.ItemName).ToList();
        var more = batch.Count - names.Count;
        var list = string.Join(", ", names) + (more > 0
            ? string.Create(CultureInfo.CurrentCulture, $" and {more:N0} more")
            : "");
        return string.Create(CultureInfo.CurrentCulture, $"Added {batch.Count:N0} {noun}: {list}");
    }

    /// <summary>The Changes button's face: "Changes", or "Changes (3)" while any is unseen.</summary>
    public static string ButtonText(int unseen) =>
        unseen > 0 ? string.Create(CultureInfo.CurrentCulture, $"Changes ({unseen:N0})") : "Changes";

    /// <summary>The popup's heading, in the platform's own word.</summary>
    public static string Heading(bool saysTrophy) =>
        saysTrophy ? "Changes to this game's trophies" : "Changes to this game's achievements";
}
