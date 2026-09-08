using System.Windows;
using AchievementTracker.App.ViewModels;

namespace AchievementTracker.App.Views;

/// <summary>
/// The DLC sorter (0.54.42): one section per suggested DLC with the achievements the sorter
/// could place, an Unsorted section for the rest, a move box on every row, editable names, and
/// one Confirm that applies every named section at once (the owner's design, 7 September 2026).
/// </summary>
/// <remarks>
/// A window in the <see cref="RenameGroupWindow"/> mould rather than the in-window overlay:
/// it is tall, scrolls, and holds editable text and combo boxes, which the overlay's
/// single-message shape was never meant for. Themed through the palette brushes like every
/// other window.
/// </remarks>
public partial class DlcSortWindow : Window
{
    private DlcSortWindow(DlcSortViewModel viewModel)
    {
        InitializeComponent();
        NativeTitleBar.ApplyWhenReady(this);
        Owner = Application.Current?.MainWindow;
        DataContext = viewModel;
    }

    /// <summary>Shows the sorter; true when the user confirmed, and the view model then carries the plan.</summary>
    public static bool Prompt(DlcSortViewModel viewModel)
    {
        var window = new DlcSortWindow(viewModel);
        return window.ShowDialog() == true;
    }

    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;

    /// <summary>"Don't ask for this game": closes like Not now, and tells the caller to settle the offer.</summary>
    private void OnDontAsk(object sender, RoutedEventArgs e)
    {
        ((DlcSortViewModel)DataContext).DontAskAgain = true;
        DialogResult = false;
    }
}
