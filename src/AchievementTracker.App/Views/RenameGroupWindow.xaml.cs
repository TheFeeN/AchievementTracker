using System.Windows;

namespace AchievementTracker.App.Views;

/// <summary>
/// The tiny owner-label dialog for a content batch (DLC separation Phase 3c).
/// Modal, prefilled with the current label; an optional suggestion (the Steam
/// store lookup, decision B) is shown but NEVER applied without the owner
/// clicking it — confirm-before-apply is the rule.
/// </summary>
public partial class RenameGroupWindow : Window
{
    private RenameGroupWindow(string gameName, string currentLabel, string? suggestion)
    {
        InitializeComponent();
        NativeTitleBar.ApplyWhenReady(this);
        Owner = Application.Current?.MainWindow;
        PromptText.Text = $"Name this group of achievements in {gameName}:";
        LabelBox.Text = currentLabel;
        if (!string.IsNullOrWhiteSpace(suggestion) &&
            !suggestion.Equals(currentLabel, StringComparison.Ordinal))
        {
            SuggestionText.Text = $"Steam's store suggests: {suggestion}";
            SuggestionText.Visibility = Visibility.Visible;
            UseSuggestionButton.Visibility = Visibility.Visible;
            UseSuggestionButton.Tag = suggestion;
        }
        Loaded += (_, _) => { LabelBox.Focus(); LabelBox.SelectAll(); };
    }

    /// <summary>The new label, or null when cancelled or blanked.</summary>
    public static string? Prompt(string gameName, string currentLabel, string? suggestion)
    {
        var window = new RenameGroupWindow(gameName, currentLabel, suggestion);
        if (window.ShowDialog() != true) return null;
        var label = window.LabelBox.Text.Trim();
        return label.Length == 0 ? null : label;
    }

    private void OnUseSuggestion(object sender, RoutedEventArgs e)
    {
        LabelBox.Text = UseSuggestionButton.Tag as string ?? LabelBox.Text;
        DialogResult = true;
    }

    private void OnOk(object sender, RoutedEventArgs e) => DialogResult = true;
}
