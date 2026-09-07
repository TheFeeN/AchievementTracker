using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AchievementTracker.Core.Services;

namespace AchievementTracker.App.Views;

/// <summary>
/// The 1200x675 template the GAME recap PNG is rendered from (0.54.37) — layout D, the
/// owner's pick of 7 September 2026: the recap card's art panel, then a big completion ring
/// with the count beneath it and one boxed row per lifetime figure beside it.
/// </summary>
/// <remarks>
/// <para>
/// A dedicated template rather than a mode of <see cref="SessionCardTemplate"/>: the two
/// cards share the art panel, the name fitter, the ring geometry and every wording rule, but
/// their content columns are different layouts, and one template switching between two
/// layouts is how a change to one card silently moves the other. Nothing here is ever added
/// to a window; the renderer measures and arranges it off-screen.
/// </para>
/// <para>
/// The explicit font family and the fixed size are the recap template's rules for the same
/// reasons (see its remarks): an off-tree control inherits no window font, and the export must
/// not change with the app's UI scale.
/// </para>
/// </remarks>
[SuppressMessage("Maintainability", "CA1515", Justification =
    "WPF must construct this control by its public XAML type name.")]
public sealed partial class GameCardTemplate : UserControl
{
    /// <summary>The card's fixed export size — the recap card's, so the two share a frame.</summary>
    public const int CardWidth = SessionCardTemplate.CardWidth;
    public const int CardHeight = SessionCardTemplate.CardHeight;

    /// <summary>A row's outer height ceiling, so two rows do not become two slabs.</summary>
    public const double MaxRowHeight = 104;

    private readonly List<(string Label, string Value)> _rows = [];

    public GameCardTemplate() => InitializeComponent();

    /// <summary>
    /// The rows the last <see cref="Populate"/> built, in order, label and value — what the
    /// checks read instead of walking the visual tree.
    /// </summary>
    internal IReadOnlyList<(string Label, string Value)> Rows => _rows;

    /// <summary>Fills the template in. Every optional element is removed, never blanked.</summary>
    /// <param name="art">Already-decoded artwork, or null for the flat panel.</param>
    /// <param name="platinum">
    /// The game's decoded platinum icon, already muted by the caller when not held, or null.
    /// </param>
    public void Populate(GameCardData data, ImageSource? art, ImageSource? platinum = null)
    {
        ArgumentNullException.ThrowIfNull(data);

        ArtImage.Source = art;
        ArtBrush.ImageSource = art;
        var hasArt = art is not null ? Visibility.Visible : Visibility.Collapsed;
        ArtBackdrop.Visibility = hasArt;
        ArtVeil.Visibility = hasArt;
        if (art is BitmapSource bitmap && bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0)
        {
            ArtImage.MaxWidth = bitmap.PixelWidth * SessionCardTemplate.MaxArtUpscale;
            ArtImage.MaxHeight = bitmap.PixelHeight * SessionCardTemplate.MaxArtUpscale;
        }
        else
        {
            ArtImage.ClearValue(MaxWidthProperty);
            ArtImage.ClearValue(MaxHeightProperty);
        }

        AttributionText.Text = GameCardText.Attribution(data);
        GameNameText.Text = data.GameName;
        GameNameText.FontSize = SessionCardTemplate.FitGameNameSize(data.GameName);

        ApplyRing(GameCardRing.For(data));
        CountText.Text = GameCardText.CountText(data);
        CountCaption.Text = GameCardText.CountCaption(data);

        var completionSpan = GameCardText.CompletionSpanText(data);
        CompletionSpanLabel.Text = completionSpan ?? "";
        CompletionSpanChip.Visibility =
            completionSpan is null ? Visibility.Collapsed : Visibility.Visible;

        // The platform's own figure leads, as it takes the middle tile on the recap card:
        // Gamerscore on Xbox, the platinum on PlayStation, nothing on Steam.
        _rows.Clear();
        RowsHost.Children.Clear();
        RowsHost.RowDefinitions.Clear();
        if (SessionCardText.LifetimeScoreText(data.Lifetime) is { } score)
            AddRow("Gamerscore", score);
        if (data.PlatinumDefined)
        {
            AddRow("Platinum", SessionCardText.PlatinumStatusText(data.PlatinumHeld),
                platinum, valueMuted: !data.PlatinumHeld);
        }
        if (SessionCardText.PlaytimeValue(data.Lifetime) is { } played)
            AddRow("Play time", played);
        if (GameCardText.FirstUnlockValue(data) is { } first)
            AddRow("First unlock", first);
        if (GameCardText.LastUnlockValue(data) is { } last)
            AddRow("Last unlock", last);
    }

    /// <summary>
    /// One boxed row: the label over the value, an optional icon before the value (the
    /// platinum). Rows share the block's height through star rows, capped so a card with two
    /// figures does not stretch them into slabs.
    /// </summary>
    /// <remarks>
    /// <b>Stacked, not side by side (0.54.38).</b> The first live card put "5 September 2026"
    /// at 34px beside "Last unlock" in a 316px row and the two overlapped (owner-reported
    /// 7 September 2026, his pick: the label above the value). The value also sits in a
    /// <see cref="Viewbox"/> that only ever shrinks, so the widest figure the card can carry —
    /// "12,345 G of 12,345 G" — scales down to the row rather than running out of it. Nothing
    /// is ever clipped or overlapped; at worst a value is a little smaller than its neighbours.
    /// </remarks>
    private void AddRow(string label, string value, ImageSource? icon = null, bool valueMuted = false)
    {
        var index = RowsHost.RowDefinitions.Count;
        RowsHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var border = new Border
        {
            Background = ThemeBrush("BgPanel"),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(22, 8, 22, 10),
            MaxHeight = MaxRowHeight,
            // The gap lives on every row but the last, which is only known once the next row
            // arrives — so each row closes the gap of the one before it.
            Margin = new Thickness(0, index == 0 ? 0 : 12, 0, 0),
        };
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 21,
            Foreground = ThemeBrush("TextMuted"),
        });

        var valuePanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 2, 0, 0),
        };
        if (icon is not null)
        {
            valuePanel.Children.Add(new Image
            {
                Source = icon,
                Width = 40,
                Height = 40,
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        valuePanel.Children.Add(new TextBlock
        {
            Text = value,
            FontSize = 32,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeBrush(valueMuted ? "TextMuted" : "TextPrimary"),
        });
        stack.Children.Add(new Viewbox
        {
            Child = valuePanel,
            StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Left,
        });
        border.Child = stack;
        Grid.SetRow(border, index);
        RowsHost.Children.Add(border);
        _rows.Add((label, value));
    }

    /// <summary>
    /// A palette brush by key. In the app every key exists (App.xaml, and a check pins the
    /// set); the checks render this template with no Application at all, and a missing key
    /// must not throw out of a card the owner asked for — the XAML's own DynamicResource
    /// references already degrade the same way.
    /// </summary>
    private Brush ThemeBrush(string key) => TryFindResource(key) as Brush ?? Brushes.Transparent;

    /// <summary>
    /// Draws the completion arc, or removes the ring entirely — the honest case when the
    /// total is unknown or a lower bound (<see cref="GameCardRing.For"/>).
    /// </summary>
    private void ApplyRing(SessionCardRingArcs arcs)
    {
        if (!arcs.Shown)
        {
            RingHost.Visibility = Visibility.Collapsed;
            return;
        }

        RingHost.Visibility = Visibility.Visible;
        var centre = new Point(RingHost.Width / 2, RingHost.Height / 2);
        var radius = (RingHost.Width - RingBase.StrokeThickness) / 2;
        RingTrack.Data = new EllipseGeometry(centre, radius, radius);
        RingBase.Data = SessionCardTemplate.Arc(centre, radius, 0, arcs.BaseFraction);
        RingLabel.Text = arcs.Label ?? "";
        RingCaption.Text = arcs.GainLabel ?? "";
        RingCaption.Visibility = arcs.GainLabel is null ? Visibility.Collapsed : Visibility.Visible;
    }
}
