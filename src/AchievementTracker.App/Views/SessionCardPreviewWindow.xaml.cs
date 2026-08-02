using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Windows;
using System.Windows.Media.Imaging;

namespace AchievementTracker.App.Views;

/// <summary>
/// Shows the exported recap card at size before it is saved (owner decision, 2 August 2026:
/// "export only, plus a preview button" — the Stats column is too narrow to host the
/// 1200x675 card itself, but there should still be a way to see the real thing first).
/// </summary>
/// <remarks>
/// The window displays the ALREADY-RENDERED bitmap rather than hosting a live template, so
/// what is on screen is pixel-for-pixel what the PNG will contain — a preview that re-laid
/// out the card could differ from the export and would be worse than no preview at all.
/// Saving is delegated back to the caller so there is exactly one save implementation.
/// </remarks>
[SuppressMessage("Maintainability", "CA1515", Justification =
    "WPF must construct this window by its public XAML type name.")]
public sealed partial class SessionCardPreviewWindow : Window
{
    private readonly Func<Task>? _save;

    public SessionCardPreviewWindow(BitmapSource card, Func<Task>? save)
    {
        ArgumentNullException.ThrowIfNull(card);
        InitializeComponent();
        // Owner-reported 2 August 2026: the preview opened with a WHITE caption bar. Every
        // other window in the app applies the dark caption; a new one does not inherit it,
        // it has to ask.
        NativeTitleBar.ApplyWhenReady(this);
        _save = save;
        CardImage.Source = card;
        SizeNote.Text = string.Create(CultureInfo.CurrentCulture,
            $"Exports at {card.PixelWidth} × {card.PixelHeight} px. Nothing is uploaded or shared.");
        SaveButton.Visibility = save is null ? Visibility.Collapsed : Visibility.Visible;
    }

    [SuppressMessage("Design", "CA1031", Justification =
        "The preview's save is a fail-soft owner action; failures are logged and reported by the caller.")]
    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_save is null) return;
        try
        {
            await _save();
            Close();
        }
        catch (Exception ex)
        {
            AchievementTracker.Core.Services.DiagnosticLog.Current.WriteException(
                "Application", "SessionCard.PreviewSave", ex, severity: "Warning");
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
