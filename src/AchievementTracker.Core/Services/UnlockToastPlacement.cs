using AchievementTracker.Core.Storage;

namespace AchievementTracker.Core.Services;

/// <summary>
/// Pure placement math for the unlock toast (owner request, 0.42.1): eight positions on the
/// work area of whichever monitor the app window occupies. Bottom rows stack upward, top and
/// middle rows stack downward, matching the original bottom-right margins exactly (16 px from
/// a vertical edge, 6 px from a horizontal edge, 10 px between stacked toasts).
/// </summary>
public static class UnlockToastPlacement
{
    private const double EdgeMarginX = 16;
    private const double EdgeMarginY = 6;
    private const double StackGap = 10;

    /// <summary>
    /// Computes the toast's top-left corner. <paramref name="stackIndex"/> is 1-based: the
    /// first visible toast is 1, each additional open toast moves further along the stack.
    /// Unknown position values fall back to the default (bottom right).
    /// </summary>
    public static (double Left, double Top) Compute(
        string? position,
        double areaLeft, double areaTop, double areaWidth, double areaHeight,
        double toastWidth, double toastHeight, int stackIndex)
    {
        var key = AppSettings.NormalizeUnlockToastPosition(position);
        var index = Math.Max(1, stackIndex);

        var left = key switch
        {
            "TopLeft" or "MiddleLeft" or "BottomLeft" => areaLeft + EdgeMarginX,
            "TopMiddle" or "BottomMiddle" => areaLeft + (areaWidth - toastWidth) / 2,
            _ => areaLeft + areaWidth - toastWidth - EdgeMarginX,
        };

        var top = key switch
        {
            "TopLeft" or "TopMiddle" or "TopRight" =>
                areaTop + EdgeMarginY + (toastHeight + StackGap) * (index - 1),
            "MiddleLeft" or "MiddleRight" =>
                areaTop + (areaHeight - toastHeight) / 2 + (toastHeight + StackGap) * (index - 1),
            _ => areaTop + areaHeight - (toastHeight + StackGap) * index - EdgeMarginY,
        };

        return (left, top);
    }
}
