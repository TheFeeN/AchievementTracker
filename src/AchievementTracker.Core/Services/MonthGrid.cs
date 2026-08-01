using System.Globalization;

namespace AchievementTracker.Core.Services;

/// <summary>One cell of the deadline month picker.</summary>
public sealed record MonthGridDay(DateOnly Date, bool InMonth, bool IsToday);

/// <summary>
/// The month grid behind the goal-deadline picker (owner request, 1 Aug 2026:
/// pick the deadline from a calendar instead of typing it — styled after the
/// Windows flyout he pointed at). Monday-first like that flyout, and always
/// 42 cells (six weeks) so the popup never changes height while navigating.
/// Stock WPF Calendar chrome is unreadable on the dark palette, so the picker
/// renders these cells itself — the unlock-calendar precedent.
/// </summary>
public static class MonthGrid
{
    public const int Cells = 42;

    public static IReadOnlyList<MonthGridDay> Build(int year, int month, DateOnly today)
    {
        var first = new DateOnly(year, month, 1);
        var offset = ((int)first.DayOfWeek + 6) % 7; // Monday-first
        var start = first.AddDays(-offset);
        var days = new List<MonthGridDay>(Cells);
        for (var i = 0; i < Cells; i++)
        {
            var date = start.AddDays(i);
            days.Add(new MonthGridDay(
                date, date.Month == month && date.Year == year, date == today));
        }
        return days;
    }

    public static string Title(int year, int month) =>
        new DateTime(year, month, 1).ToString("MMMM yyyy", CultureInfo.CurrentCulture);
}
