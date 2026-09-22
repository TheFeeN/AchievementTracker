using System.Globalization;

namespace AchievementTracker.Core.Services;

/// <summary>A heatmap day cell. Level is 0..4; InRange is false for pad days after today.</summary>
public sealed record CalendarCell(DateOnly Date, int Total, int Level, string Tooltip, bool InRange);

/// <summary>
/// The unlock calendar (owner request, 31 July 2026, approved queue #3): a year
/// of days shaped for a heatmap, plus the optional streak computation. Streaks
/// are opt-in and never punitive — the wording never guilt-trips a broken run.
/// </summary>
public static class UnlockCalendar
{
    public const int Weeks = 53;

    /// <summary>
    /// Shapes per-day counts into the heatmap grid. Cells are emitted ROW-MAJOR
    /// (weekday outer, week inner — Monday row first), so a UniformGrid with
    /// Columns = <see cref="Weeks"/> renders columns-as-weeks with today's week
    /// in the last column.
    /// </summary>
    public static IReadOnlyList<CalendarCell> Build(
        IReadOnlyList<UnlockDayCount> counts, DateOnly today)
    {
        var totals = new Dictionary<DateOnly, (int Total, int Steam, int Xbox, int Psn, int Rpcs3)>();
        foreach (var count in counts)
        {
            if (!DateOnly.TryParseExact(count.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var day))
            {
                continue;
            }

            var t = totals.TryGetValue(day, out var current) ? current : default;
            t.Total += count.Count;
            switch (count.Platform)
            {
                case "Steam": t.Steam += count.Count; break;
                case "Xbox": t.Xbox += count.Count; break;
                case "RPCS3": t.Rpcs3 += count.Count; break;
                default: t.Psn += count.Count; break;
            }

            totals[day] = t;
        }

        // Monday-start weeks; the last column is the week holding today.
        var daysSinceMonday = ((int)today.DayOfWeek + 6) % 7;
        var lastWeekStart = today.AddDays(-daysSinceMonday);
        var firstWeekStart = lastWeekStart.AddDays(-7 * (Weeks - 1));

        var cells = new List<CalendarCell>(Weeks * 7);
        for (var weekday = 0; weekday < 7; weekday++)
        {
            for (var week = 0; week < Weeks; week++)
            {
                var date = firstWeekStart.AddDays(week * 7 + weekday);
                var data = totals.TryGetValue(date, out var t) ? t : default;
                cells.Add(new CalendarCell(
                    date, data.Total, Level(data.Total), Tooltip(date, data), date <= today));
            }
        }

        return cells;
    }

    private static int Level(int total) => total switch
    {
        <= 0 => 0,
        1 => 1,
        <= 3 => 2,
        <= 6 => 3,
        _ => 4,
    };

    private static string Tooltip(DateOnly date, (int Total, int Steam, int Xbox, int Psn, int Rpcs3) t)
    {
        var day = date.ToString("d MMM yyyy", CultureInfo.InvariantCulture);
        if (t.Total == 0) return $"{day} - nothing unlocked";
        var parts = new List<string>(4);
        if (t.Steam > 0) parts.Add($"{t.Steam} Steam");
        if (t.Xbox > 0) parts.Add($"{t.Xbox} Xbox");
        if (t.Psn > 0) parts.Add($"{t.Psn} PlayStation");
        if (t.Rpcs3 > 0) parts.Add($"{t.Rpcs3} RPCS3");
        return $"{day} - {t.Total} unlocked ({string.Join(", ", parts)})";
    }

    /// <summary>
    /// Streaks over the days that have unlocks. Current is the consecutive run
    /// ending today or yesterday — an unlock earlier today extends it, and none
    /// yet today does not break yesterday's run.
    /// </summary>
    public static (int Current, int Longest) Streaks(
        IEnumerable<DateOnly> daysWithUnlocks, DateOnly today)
    {
        var days = daysWithUnlocks.Distinct().OrderBy(d => d).ToList();
        if (days.Count == 0) return (0, 0);
        int longest = 1, run = 1;
        for (var i = 1; i < days.Count; i++)
        {
            run = days[i].DayNumber - days[i - 1].DayNumber == 1 ? run + 1 : 1;
            if (run > longest) longest = run;
        }

        var current = today.DayNumber - days[^1].DayNumber <= 1 ? run : 0;
        return (current, longest);
    }
}
