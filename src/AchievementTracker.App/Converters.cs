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
