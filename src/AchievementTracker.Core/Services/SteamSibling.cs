using AchievementTracker.Core.Models;
using AchievementTracker.Core.Steam;

namespace AchievementTracker.Core.Services;

/// <summary>
/// Finds an Xbox title's Steam twin by name (0.54.52, the DLC sorter's Xbox stage), so the
/// twin's store DLC list can name the Xbox groups. Nothing lists DLC for an Xbox title (the
/// 7 September 2026 research: OpenXBL's achievements carry no DLC linkage and its marketplace
/// call is metered and DLC-less), while a cross-platform game's Steam entry lists them in one
/// keyless call.
/// </summary>
/// <remarks>
/// The PSN import's rule, "ambiguity credits nobody" (<see cref="ContentGroupImport.FindPsnSibling"/>):
/// an exact normalised match wins; else a UNIQUE name that differs only by edition words
/// (D13: "Sea of Thieves" against "Sea of Thieves: 2025 Edition", never a sequel such as "Doom"
/// against "DOOM Eternal"); two different candidates mean nothing is chosen,
/// and the sorter opens with no suggestions rather than another game's. The owner's own
/// library is asked first because it is free and his; the store's search only when the
/// library has no twin.
/// </remarks>
public static class SteamSibling
{
    /// <summary>The unique twin in the owner's Steam library, or null.</summary>
    public static uint? FindInLibrary(string gameName, IReadOnlyList<OwnedGame> library)
    {
        ArgumentNullException.ThrowIfNull(library);
        return PickUnique(gameName, library, g => g.Name, g => g.AppId);
    }

    /// <summary>The unique twin among the store search's hits, or null.</summary>
    public static uint? PickFromSearch(string gameName, IReadOnlyList<SteamSearchHit> hits)
    {
        ArgumentNullException.ThrowIfNull(hits);
        return PickUnique(gameName, hits, h => h.Name, h => h.Id);
    }

    private static uint? PickUnique<T>(
        string gameName, IReadOnlyList<T> items, Func<T, string> nameOf, Func<T, uint> idOf)
    {
        var target = ContentGroupImport.NormalizeName(gameName);
        if (target.Length == 0) return null;

        var exact = new List<uint>();
        var containing = new List<uint>();
        foreach (var item in items)
        {
            var candidate = ContentGroupImport.NormalizeName(nameOf(item));
            if (candidate.Length == 0) continue;
            var id = idOf(item);
            if (candidate.Equals(target, StringComparison.Ordinal))
            {
                if (!exact.Contains(id)) exact.Add(id);
            }
            else if (ContentGroupImport.IsEditionOf(gameName, nameOf(item)))
            {
                if (!containing.Contains(id)) containing.Add(id);
            }
        }
        // The same app listed twice is one candidate; two different apps are none.
        return exact.Count == 1 ? exact[0]
            : exact.Count > 1 ? null
            : containing.Count == 1 ? containing[0]
            : null;
    }
}
