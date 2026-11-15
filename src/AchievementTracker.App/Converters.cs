using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace AchievementTracker.App;

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>null → Visible, non-null → Collapsed (for "nothing selected" placeholders).</summary>
public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture) =>
        value is null ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>null → Collapsed, non-null → Visible.</summary>
public sealed class NotNullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture) =>
        value is null ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// The three platform view models answer group-header summary queries (0.50.1).
/// Computed over the FULL row set, never the filtered view — a Locked/Unlocked/
/// Pinned filter must not change what a group claims about itself.
/// </summary>
public interface IContentGroupSummarySource
{
    (string Text, bool Complete) GroupSummary(string groupName);
}

/// <summary>
/// Group-header counts text (owner request, 31 July 2026): values are
/// [group name, the pane view model, a version counter]. The version value is
/// deliberately unused — binding it makes WPF reconvert when unlock state
/// changes, since the group object itself never raises a change.
/// </summary>
public sealed class GroupSummaryTextConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [string name, IContentGroupSummarySource source, ..]
            ? source.GroupSummary(name).Text
            : "";

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Green ✔ visibility for a fully-completed content group (same inputs).</summary>
public sealed class GroupCompleteVisibilityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [string name, IContentGroupSummarySource source, ..]
            && source.GroupSummary(name).Complete
            ? Visibility.Visible
            : Visibility.Collapsed;

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// A filter radio's lit state from the view model's mode (code review UIX-18, easy item 53,
/// 15 November 2026): true when the bound value equals the parameter. Bound OneWay, so the
/// view model's own changes (the Xbox pane falling back to All when a game has no Mythic group)
/// light the right radio; the radios' commands still set the mode.
/// </summary>
public sealed class StringEqualsToBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        string.Equals(value as string, parameter as string, StringComparison.Ordinal);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        System.Windows.Data.Binding.DoNothing;
}

/// <summary>
/// Unlock-calendar heatmap fill (0.50.3): level 0 is the neutral control shade,
/// levels 1..4 are the accent at rising opacity. The brush is baked at conversion, so a
/// saved theme change repaints the calendar by refreshing Stats (UIX-16, 0.55.129).
/// </summary>
public sealed class CalendarLevelToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not int level || level <= 0)
        {
            return System.Windows.Application.Current?.TryFindResource("BgControl")
                as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.DimGray;
        }

        var accent = System.Windows.Application.Current?.TryFindResource("Accent")
            as System.Windows.Media.SolidColorBrush;
        var color = accent?.Color ?? System.Windows.Media.Color.FromRgb(0xF2, 0x8C, 0x28);
        var alpha = level switch { 1 => (byte)70, 2 => (byte)130, 3 => (byte)190, _ => (byte)255 };
        var brush = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromArgb(alpha, color.R, color.G, color.B));
        brush.Freeze();
        return brush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
