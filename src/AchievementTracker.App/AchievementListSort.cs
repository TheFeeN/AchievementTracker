using System.ComponentModel;
using System.Windows.Data;
using AchievementTracker.App.ViewModels;

namespace AchievementTracker.App;

/// <summary>
/// Orders a platform's achievement list for the state filter it is showing (owner
/// request, 4 September 2026). "All" is the plain read of a game: pinned rows on top,
/// then the locked rows by how many players have them, commonest first, then the
/// unlocks at the bottom in the same order. Every other filter keeps the ordering the
/// list has always had —
/// pinned, then locked rows by progress (closest to unlocking first), then untracked
/// locked rows by rarity, then unlocks newest first — which is what "Locked (closest
/// first)" promises and what "All" used to inherit by accident from the one fixed sort.
/// Content-group rank leads either way so grouped titles stay base-first; it is
/// all-zero on a flat title. The three platform view models apply this one helper.
/// </summary>
internal static class AchievementListSort
{
    public const string AllMode = "All";

    /// <summary>
    /// Replaces the view's sort for <paramref name="filterMode"/>. The swap is deferred,
    /// so the one refresh it ends with re-runs the view's filter predicate too — a mode
    /// change needs no separate refresh.
    /// </summary>
    public static void Apply(ICollectionView view, string filterMode)
    {
        using (view.DeferRefresh())
        {
            view.SortDescriptions.Clear();
            view.SortDescriptions.Add(new SortDescription(nameof(AchievementItemViewModel.ContentGroupRank), ListSortDirection.Ascending));
            if (filterMode == AllMode)
            {
                view.SortDescriptions.Add(new SortDescription(nameof(AchievementItemViewModel.AllSortBucket), ListSortDirection.Ascending));
                view.SortDescriptions.Add(new SortDescription(nameof(AchievementItemViewModel.AllSortRank), ListSortDirection.Descending));
            }
            else
            {
                view.SortDescriptions.Add(new SortDescription(nameof(AchievementItemViewModel.SortBucket), ListSortDirection.Ascending));
                view.SortDescriptions.Add(new SortDescription(nameof(AchievementItemViewModel.SortRank), ListSortDirection.Descending));
            }
        }
    }

    /// <summary>Registers both key pairs so pins and unlocks re-sort live under either ordering.</summary>
    public static void RegisterLiveSortingProperties(ICollectionViewLiveShaping view)
    {
        view.LiveSortingProperties.Add(nameof(AchievementItemViewModel.SortBucket));
        view.LiveSortingProperties.Add(nameof(AchievementItemViewModel.SortRank));
        view.LiveSortingProperties.Add(nameof(AchievementItemViewModel.AllSortBucket));
        view.LiveSortingProperties.Add(nameof(AchievementItemViewModel.AllSortRank));
    }
}
