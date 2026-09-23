using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using AchievementTracker.Core.Rpcs3;

namespace AchievementTracker.App.Views;

/// <summary>
/// The manual RPCS3 link dialog (0.55.25; owner pick A of three mocks, 23 September 2026):
/// which disc a trophy set belongs to. The dropdown holds the games RPCS3 lists; choosing one
/// fills the serial and the name, and the name stays editable because a PARAM.SFO title can be
/// terse ("Wolverine"). The serial box is the escape hatch for a disc RPCS3 has not listed.
/// Nothing is applied until Link; Cancel answers null.
/// </summary>
public partial class Rpcs3LinkWindow : Window
{
    private bool _nameEdited;
    private bool _filling;

    private Rpcs3LinkWindow(Rpcs3LinkPrompt prompt)
    {
        InitializeComponent();
        NativeTitleBar.ApplyWhenReady(this);
        Owner = Application.Current?.MainWindow;
        PromptText.Text = $"Which game is {prompt.SetTitle} for?";
        GameBox.ItemsSource = prompt.Games;
        if (prompt.Games.Count == 0)
        {
            GameBox.IsEnabled = false;
            NoGamesText.Visibility = Visibility.Visible;
        }
        _filling = true;
        SerialBox.Text = prompt.CurrentSerial ?? "";
        NameBox.Text = prompt.CurrentName ?? "";
        _filling = false;
        _nameEdited = prompt.CurrentName is { Length: > 0 };
        if (prompt.CurrentSerial is { } current)
        {
            GameBox.SelectedItem = prompt.Games.FirstOrDefault(g =>
                g.Serial.Equals(current, StringComparison.OrdinalIgnoreCase));
        }
        Loaded += (_, _) =>
        {
            if (GameBox.IsEnabled) GameBox.Focus();
            else SerialBox.Focus();
        };
        RefreshLinkButton();
    }

    /// <summary>The chosen link, or null when cancelled.</summary>
    public static Rpcs3GameLink? Prompt(Rpcs3LinkPrompt prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        var window = new Rpcs3LinkWindow(prompt);
        if (window.ShowDialog() != true) return null;
        return Compose(prompt.NpCommId, window.SerialBox.Text, window.NameBox.Text);
    }

    /// <summary>
    /// Pure: the link a serial and a name make, or null when either is unusable. A serial is four
    /// letters and five digits (BLES00150); a blank name falls back to nothing, never to the serial.
    /// </summary>
    public static Rpcs3GameLink? Compose(string npCommId, string? serial, string? name)
    {
        var trimmedSerial = (serial ?? "").Trim().ToUpperInvariant();
        var trimmedName = (name ?? "").Trim();
        if (!SerialShape().IsMatch(trimmedSerial) || trimmedName.Length == 0) return null;
        return new Rpcs3GameLink(npCommId, trimmedSerial, trimmedName);
    }

    private void OnGameChosen(object sender, SelectionChangedEventArgs e)
    {
        if (GameBox.SelectedItem is not Rpcs3InstalledGame game) return;
        _filling = true;
        SerialBox.Text = game.Serial;
        if (!_nameEdited || NameBox.Text.Trim().Length == 0) NameBox.Text = game.Name;
        _filling = false;
        _nameEdited = false;
        RefreshLinkButton();
    }

    private void OnEdited(object sender, TextChangedEventArgs e) => RefreshLinkButton();

    private void OnNameEdited(object sender, TextChangedEventArgs e)
    {
        if (!_filling) _nameEdited = true;
        RefreshLinkButton();
    }

    private void RefreshLinkButton()
    {
        if (LinkButton is null) return;
        LinkButton.IsEnabled = Compose("x", SerialBox.Text, NameBox.Text) is not null;
    }

    private void OnLink(object sender, RoutedEventArgs e)
    {
        if (Compose("x", SerialBox.Text, NameBox.Text) is null)
        {
            HintText.Text = "A disc serial is four letters and five digits, like BLES00150, and the name cannot be blank.";
            return;
        }
        DialogResult = true;
    }

    [GeneratedRegex(@"^[A-Z]{4}\d{5}$", RegexOptions.CultureInvariant)]
    private static partial Regex SerialShape();
}
