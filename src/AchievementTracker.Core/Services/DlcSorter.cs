using System.Globalization;
using System.Text.RegularExpressions;

namespace AchievementTracker.Core.Services;

/// <summary>One achievement the sorter may place: its identity key, name and description.</summary>
public sealed record DlcSortRow(string Key, string Name, string Description);

/// <summary>One DLC the store lists for the game: its app id, name, release date and blurb.</summary>
public sealed record DlcSortCandidate(uint Id, string Name, DateTimeOffset? Released, string? Description);

/// <summary>
/// One proposed group: the label it will get, the DLC behind it (null for a typed name), and
/// the keys placed in it, with a one-line reason the dialog shows beside the name.
/// </summary>
public sealed record DlcSortSection(
    string Label, uint? DlcId, DateTimeOffset? Released, string Reason, IReadOnlyList<string> Keys);

/// <summary>
/// The sorter's proposal: sections that received rows, the rows it could not place, and the
/// store DLCs that received nothing (offered as "add a section").
/// </summary>
public sealed record DlcSortPlan(
    IReadOnlyList<DlcSortSection> Sections,
    IReadOnlyList<string> Unsorted,
    IReadOnlyList<DlcSortCandidate> Others);

/// <summary>
/// Proposes DLC groups for achievements that have no confirmed name (0.54.42, DLC separation
/// Phase 6 — the owner's design, 7 September 2026: <i>"if there are multiple DLC's, then give
/// the option for multiple sections to appear with the suggested names and then if possible
/// auto tick the achievements, so all the user had to do is click confirm"</i>).
/// </summary>
/// <remarks>
/// <para>
/// <b>Two honest signals, and nothing else.</b> (1) When the rows are a fresh batch — they
/// appeared between the app's previous check of the game and this one — and exactly ONE store
/// DLC was released in that window (with a grace period after it, since achievements are often
/// staged weeks before a pack ships), every row is that DLC's. (2) Otherwise a row is placed
/// only when its name or description contains a word that is DISTINCTIVE to one DLC — a word
/// from that DLC's store name or a capitalised word from its blurb that no other candidate
/// shares ("Huntress" for A Lullaby for the Dark, "Jason" for the Jason chapter). A row that
/// matches nothing, or more than one, is left unsorted for the user to move; the sorter never
/// guesses by position or count, because the research of 7 September 2026 found no source that
/// says how many achievements a DLC added.
/// </para>
/// <para>
/// Everything here is pure so the checks can drive it with fixtures; the store fetches and the
/// cache writes live with their owners.
/// </para>
/// </remarks>
/// <summary>
/// What one sorting session covers: the row keys, the window they appeared in (both null when
/// unknown), and the sentence the dialog opens with.
/// </summary>
public sealed record DlcSortScope(
    IReadOnlyList<string> Keys, DateTimeOffset? WindowStart, DateTimeOffset? WindowEnd, string Intro);

public static partial class DlcSorter
{
    /// <summary>
    /// How long after a DLC's release date its achievements may still be attributed to it by
    /// the window rule — the recap of the store suggestion's 45-day match window.
    /// </summary>
    public static readonly TimeSpan StagingGrace = TimeSpan.FromDays(45);

    /// <summary>The unbatched remainder's header, as the panes name it.</summary>
    public const string BaseGameHeader = "Base game";

    /// <summary>
    /// Which rows a sorting session covers, from where it was opened.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>A group header names ONE group: a dated batch's rows with its window when the
    /// batch recorded one, or the unbatched remainder for "Base game". An unknown header
    /// covers nothing.</item>
    /// <item>No header (the game row, the toast, the automatic offer) covers every row that has
    /// no confirmed name: the rows of every unnamed "Title Update" batch — with the window when
    /// there is exactly one such batch — or, for a game that has never been grouped at all,
    /// every row. A game whose groups are all named has nothing to sort this way; a header
    /// still can.</item>
    /// </list>
    /// </remarks>
    public static DlcSortScope? Scope(
        string? groupHeader,
        IReadOnlyDictionary<long, Models.ContentBatch> batches,
        IReadOnlyDictionary<string, long> stampsByKey,
        IReadOnlyList<string> allKeys)
    {
        ArgumentNullException.ThrowIfNull(batches);
        ArgumentNullException.ThrowIfNull(stampsByKey);
        ArgumentNullException.ThrowIfNull(allKeys);

        if (groupHeader is { Length: > 0 })
        {
            if (groupHeader.Equals(BaseGameHeader, StringComparison.Ordinal))
            {
                var baseKeys = allKeys.Where(k => !stampsByKey.ContainsKey(k)).ToList();
                return baseKeys.Count == 0 ? null : new DlcSortScope(baseKeys, null, null,
                    $"{Count(baseKeys.Count)} in no named group. Suggested from the store's DLC list; nothing changes until you press Confirm.");
            }
            var batch = batches.Values.FirstOrDefault(b => b.DisplayLabel.Equals(groupHeader, StringComparison.Ordinal));
            if (batch is null) return null;
            var keys = allKeys.Where(k => stampsByKey.TryGetValue(k, out var id) && id == batch.BatchId).ToList();
            if (keys.Count == 0) return null;
            return batch.IsUnnamed && batch.WindowStart is { } start
                ? new DlcSortScope(keys, start, batch.ObservedAt, FreshIntro(keys.Count, start, batch.ObservedAt))
                : new DlcSortScope(keys, null, null,
                    $"{Count(keys.Count)} in \"{batch.Label}\". Suggested from the store's DLC list; nothing changes until you press Confirm.");
        }

        var unnamed = batches.Values.Where(b => b.IsUnnamed).OrderBy(b => b.BatchId).ToList();
        if (unnamed.Count > 0)
        {
            var ids = unnamed.Select(b => b.BatchId).ToHashSet();
            var keys = allKeys.Where(k => stampsByKey.TryGetValue(k, out var id) && ids.Contains(id)).ToList();
            if (keys.Count == 0) return null;
            if (unnamed.Count == 1 && unnamed[0].WindowStart is { } start)
                return new DlcSortScope(keys, start, unnamed[0].ObservedAt, FreshIntro(keys.Count, start, unnamed[0].ObservedAt));
            return new DlcSortScope(keys, null, null,
                $"{Count(keys.Count)} in unnamed groups. Suggested from the store's DLC list; nothing changes until you press Confirm.");
        }
        if (batches.Count == 0 && allKeys.Count > 0)
        {
            return new DlcSortScope([.. allKeys], null, null,
                $"{Count(allKeys.Count)} and no groups yet. Suggested from the store's DLC list; anything you leave unsorted stays in the base game.");
        }
        return null;
    }

    private static string FreshIntro(int count, DateTimeOffset start, DateTimeOffset end) =>
        $"{Count(count)} appeared between the app's last check on {start.ToLocalTime().ToString("d MMM yyyy", CultureInfo.InvariantCulture)} and {end.ToLocalTime().ToString("d MMM yyyy", CultureInfo.InvariantCulture)}. Nothing changes until you press Confirm.";

    private static string Count(int n) => n == 1 ? "1 achievement is" : $"{n} achievements are";

    private static readonly HashSet<string> Stopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "chapter", "pack", "edition", "bundle", "season", "pass", "dlc", "expansion", "content",
        "original", "soundtrack", "collection", "the", "and", "for", "with", "from", "this", "that",
        "your", "new", "free", "game", "games", "digital", "deluxe", "ultimate", "upgrade", "costume",
        "outfit", "skin", "skins", "cosmetic", "cosmetics", "set", "item", "items", "add", "addon",
        "add-on", "official", "story", "mode", "update", "level", "map", "maps", "character",
        "characters", "survivor", "survivors", "killer", "killers", "player", "players", "steam",
        "includes", "include", "included", "featuring", "features", "into", "about", "will", "you",
        "are", "our", "all", "one", "two", "three", "more", "most", "part", "volume", "vol",
    };

    /// <summary>Builds the proposal. See the type remarks for the two rules.</summary>
    /// <param name="rows">The achievements without a confirmed group.</param>
    /// <param name="candidates">The store's DLC entries for the game, any order.</param>
    /// <param name="gameName">The game's own name, whose words are never distinctive.</param>
    /// <param name="windowStart">
    /// When the app previously checked the game, or null when the rows are not a fresh batch
    /// (the back catalogue, an old batch, a launch split).
    /// </param>
    /// <param name="windowEnd">When the rows were first seen, or null with <paramref name="windowStart"/>.</param>
    public static DlcSortPlan Plan(
        IReadOnlyList<DlcSortRow> rows,
        IReadOnlyList<DlcSortCandidate> candidates,
        string gameName,
        DateTimeOffset? windowStart,
        DateTimeOffset? windowEnd)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(candidates);
        var ordered = candidates
            .OrderBy(c => c.Released ?? DateTimeOffset.MaxValue)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var allKeys = rows.Select(r => r.Key).ToList();

        // Rule 1: a fresh batch with exactly one DLC in its window.
        if (windowStart is { } start && windowEnd is { } end && rows.Count > 0)
        {
            var inWindow = ordered
                .Where(c => c.Released is { } at && at >= start.AddDays(-1) && at <= end + StagingGrace)
                .ToList();
            if (inWindow.Count == 1)
            {
                var only = inWindow[0];
                return new DlcSortPlan(
                    [new DlcSortSection(only.Name, only.Id, only.Released,
                        $"released {DateText(only.Released)} · the only DLC since the app last checked this game · {rows.Count} placed",
                        allKeys)],
                    [],
                    [.. ordered.Where(c => c.Id != only.Id)]);
            }
        }

        // Rule 2: distinctive words.
        var tokens = DistinctiveTokens(ordered, gameName);
        var placed = new Dictionary<uint, List<string>>();
        var unsorted = new List<string>();
        foreach (var row in rows)
        {
            var text = row.Name + " " + row.Description;
            uint? match = null;
            var ambiguous = false;
            foreach (var candidate in ordered)
            {
                if (!tokens.TryGetValue(candidate.Id, out var words) || words.Count == 0) continue;
                if (!words.Any(w => ContainsWord(text, w))) continue;
                if (match is not null) { ambiguous = true; break; }
                match = candidate.Id;
            }
            if (match is { } id && !ambiguous)
            {
                if (!placed.TryGetValue(id, out var list)) placed[id] = list = [];
                list.Add(row.Key);
            }
            else
            {
                unsorted.Add(row.Key);
            }
        }

        var sections = new List<DlcSortSection>();
        var others = new List<DlcSortCandidate>();
        foreach (var candidate in ordered)
        {
            if (placed.TryGetValue(candidate.Id, out var keys) && keys.Count > 0)
            {
                sections.Add(new DlcSortSection(candidate.Name, candidate.Id, candidate.Released,
                    $"released {DateText(candidate.Released)} · {keys.Count} matched by name to the store's text",
                    keys));
            }
            else
            {
                others.Add(candidate);
            }
        }
        return new DlcSortPlan(sections, unsorted, others);
    }

    /// <summary>
    /// The words that identify exactly one candidate: from each DLC's name, and the capitalised
    /// words of its blurb, minus stopwords, the game's own words, and anything two DLCs share.
    /// </summary>
    internal static IReadOnlyDictionary<uint, IReadOnlySet<string>> DistinctiveTokens(
        IReadOnlyList<DlcSortCandidate> candidates, string gameName)
    {
        var gameWords = new HashSet<string>(Words(gameName), StringComparer.OrdinalIgnoreCase);
        var perCandidate = new Dictionary<uint, HashSet<string>>();
        foreach (var candidate in candidates)
        {
            var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var w in Words(candidate.Name))
            {
                if (IsUseful(w, gameWords)) words.Add(w);
            }
            foreach (var w in Words(candidate.Description ?? ""))
            {
                if (char.IsUpper(w[0]) && IsUseful(w, gameWords)) words.Add(w);
            }
            perCandidate[candidate.Id] = words;
        }

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var words in perCandidate.Values)
        {
            foreach (var w in words) counts[w] = counts.GetValueOrDefault(w) + 1;
        }
        var result = new Dictionary<uint, IReadOnlySet<string>>();
        foreach (var (id, words) in perCandidate)
        {
            words.RemoveWhere(w => counts[w] > 1);
            result[id] = words;
        }
        return result;
    }

    private static bool IsUseful(string word, HashSet<string> gameWords) =>
        word.Length >= 4 && !Stopwords.Contains(word) && !gameWords.Contains(word)
        && !word.All(char.IsDigit);

    private static IEnumerable<string> Words(string text) =>
        WordPattern().Matches(text).Select(m => m.Value);

    private static bool ContainsWord(string text, string word) =>
        Regex.IsMatch(text, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(word)}(?![\p{{L}}\p{{N}}])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string DateText(DateTimeOffset? at) =>
        at is { } d ? d.ToString("d MMM yyyy", CultureInfo.InvariantCulture) : "an unknown date";

    [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{N}'’-]*", RegexOptions.CultureInvariant)]
    private static partial Regex WordPattern();
}
