using System.ComponentModel;
using System.Windows.Data;

namespace AchievementTracker.App;

/// <summary>
/// Swaps a platform's game list between its default recently-played ordering and the
/// owner-requested "closest to 100%" ordering (22 July 2026): in-progress games first —
/// ranked by fewest remaining or by completion percentage — then games whose counts are
/// not confirmed yet, then completed games as the trophy-case block at the bottom. The
/// three game-row view models expose identically named completion sort keys, so one
/// helper drives all three lists.
/// </summary>
internal static class GameListSort
{
    public const string Bucket = "CompletionSortBucket";
    public const string Remaining = "CompletionRemaining";
    public const string Fraction = "CompletionFraction";

    public static void Apply(ICollectionView view, bool byCompletion, bool byPercent,
        string hasNoAchievementsProperty, string lastPlayedProperty)
    {
        using (view.DeferRefresh())
        {
            view.SortDescriptions.Clear();
            if (byCompletion)
            {
                view.SortDescriptions.Add(new SortDescription(Bucket, ListSortDirection.Ascending));
                if (byPercent)
                {
                    view.SortDescriptions.Add(new SortDescription(Fraction, ListSortDirection.Descending));
                    view.SortDescriptions.Add(new SortDescription(Remaining, ListSortDirection.Ascending));
                }
                else
                {
                    view.SortDescriptions.Add(new SortDescription(Remaining, ListSortDirection.Ascending));
                    view.SortDescriptions.Add(new SortDescription(Fraction, ListSortDirection.Descending));
                }
                view.SortDescriptions.Add(new SortDescription(lastPlayedProperty, ListSortDirection.Descending));
            }
            else
            {
                // The default ordering the app has always used.
                view.SortDescriptions.Add(new SortDescription(hasNoAchievementsProperty, ListSortDirection.Ascending));
                view.SortDescriptions.Add(new SortDescription(lastPlayedProperty, ListSortDirection.Descending));
            }
        }
    }

    /// <summary>Registers the completion keys for live re-sorting as counts change.</summary>
    public static void RegisterLiveSortingProperties(ICollectionViewLiveShaping view)
    {
        view.LiveSortingProperties.Add(Bucket);
        view.LiveSortingProperties.Add(Remaining);
        view.LiveSortingProperties.Add(Fraction);
    }
}
