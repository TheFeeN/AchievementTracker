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
    /// <paramref name="slotPitch"/> (code review UIX-10, 15 November 2026) is the height one
    /// stack slot takes: the tallest toast open at that position, so a toast stacked beside the
    /// taller "which game" toast never overlaps it. It defaults to the toast's own height.
    /// </summary>
    public static (double Left, double Top) Compute(
        string? position,
        double areaLeft, double areaTop, double areaWidth, double areaHeight,
        double toastWidth, double toastHeight, int stackIndex, double? slotPitch = null)
    {
        var key = AppSettings.NormalizeUnlockToastPosition(position);
        var index = Math.Max(1, stackIndex);
        var pitch = Math.Max(toastHeight, slotPitch ?? toastHeight);

        var left = key switch
        {
            "TopLeft" or "MiddleLeft" or "BottomLeft" => areaLeft + EdgeMarginX,
            "TopMiddle" or "BottomMiddle" => areaLeft + (areaWidth - toastWidth) / 2,
            _ => areaLeft + areaWidth - toastWidth - EdgeMarginX,
        };

        var top = key switch
        {
            "TopLeft" or "TopMiddle" or "TopRight" =>
                areaTop + EdgeMarginY + (pitch + StackGap) * (index - 1),
            "MiddleLeft" or "MiddleRight" =>
                areaTop + (areaHeight - toastHeight) / 2 + (pitch + StackGap) * (index - 1),
            _ => areaTop + areaHeight - EdgeMarginY - toastHeight - StackGap - (pitch + StackGap) * (index - 1),
        };

        return (left, top);
    }

    /// <summary>
    /// The slot a new toast takes (UIX-10): the lowest 1-based slot no open toast at the same
    /// position holds. It used to be the COUNT of open toasts, so after an older toast closed a
    /// new one landed exactly on a still-open one and hid it.
    /// </summary>
    public static int FirstFreeSlot(IEnumerable<int> taken)
    {
        ArgumentNullException.ThrowIfNull(taken);
        var used = new HashSet<int>(taken);
        var slot = 1;
        while (used.Contains(slot)) slot++;
        return slot;
    }
}
