namespace AchievementTracker.Core.Services;

/// <summary>One library row as the recap key migration sees it: the key the library uses, and the name.</summary>
public readonly record struct RecapLibraryRow(string Key, string Name);

/// <summary>One stored recap to move from the key it was saved under to its library row's key.</summary>
public sealed record RecapRekey(string OldIdentity, string NewIdentity, string Platform, string OldKey, string NewKey, string GameName);

/// <summary>
/// The recap key migration (0.55.7; User Request 6's second half, queued 23 August 2026 and
/// started on the owner's word, 18 September 2026).
/// </summary>
/// <remarks>
/// <para>
/// A session that began while a game was known only by its presence id was stored under that
/// id. 0.54.12 re-keys a LIVE session the moment its library row appears, and 0.54.15 heals
/// the CARD of an older recap by name, but the stored key was deliberately left alone: the
/// archive kept filing those sessions under an id no library row uses, apart from the same
/// game's later sessions.
/// </para>
/// <para>
/// The rule is the owner's, word for word from the request: re-key <i>where exactly one row
/// matches by name (two or none: leave it)</i>. Pure, so the runner drives every arm. Three
/// more refusals keep it honest: a platform whose rows are not loaded plans nothing (an empty
/// library must never read as "no row uses this key"); a recap whose key IS a library key is
/// already right; and a move that would land on an identity another stored recap already
/// holds is skipped, never merged, because two rows for one session is a question for a
/// person and not for a migration.
/// </para>
/// </remarks>
public static class RecapKeyMigration
{
    public static IReadOnlyList<RecapRekey> Plan(
        IReadOnlyList<StoredRecap> stored,
        IReadOnlyDictionary<string, IReadOnlyList<RecapLibraryRow>> libraryByPlatform)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(libraryByPlatform);

        var taken = new HashSet<string>(stored.Select(s => RecapIdentity.For(s.Recap)), StringComparer.Ordinal);
        var plan = new List<RecapRekey>();
        foreach (var entry in stored)
        {
            var recap = entry.Recap;
            if (recap.GameKey is not { Length: > 0 } oldKey) continue;
            if (!libraryByPlatform.TryGetValue(recap.Platform, out var rows) || rows.Count == 0) continue;
            if (rows.Any(r => r.Key.Equals(oldKey, StringComparison.OrdinalIgnoreCase))) continue;

            var wanted = recap.GameName.Trim();
            if (wanted.Length == 0) continue;
            RecapLibraryRow? match = null;
            var ambiguous = false;
            foreach (var row in rows)
            {
                if (!row.Name.Trim().Equals(wanted, StringComparison.OrdinalIgnoreCase)) continue;
                if (match is not null) { ambiguous = true; break; }
                match = row;
            }
            if (ambiguous || match is not { } target) continue;

            var oldIdentity = RecapIdentity.For(recap);
            var newIdentity = RecapIdentity.For(recap with { GameKey = target.Key });
            // Add() is the collision test and the reservation in one: two presence-keyed recaps
            // of one game that started in the same second cannot both move.
            if (!taken.Add(newIdentity)) continue;
            plan.Add(new RecapRekey(oldIdentity, newIdentity, recap.Platform, oldKey, target.Key, recap.GameName));
        }
        return plan;
    }
}
