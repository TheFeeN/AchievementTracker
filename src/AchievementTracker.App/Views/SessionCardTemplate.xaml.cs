using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AchievementTracker.Core.Services;

namespace AchievementTracker.App.Views;

/// <summary>
/// The 1200x675 template the recap PNG is rendered from — layout B, "split panel"
/// (owner-chosen 2 August 2026): a fixed art panel on the left, the content column on the
/// right.
/// </summary>
/// <remarks>
/// <para>
/// This is a DEDICATED template, deliberately not the on-screen Stats card. The Stats card
/// lives in a narrow column beside the calendar and the goals, so an export that merely
/// re-drew it could only ever look like the small card it is — which is exactly what TheFeeN_
/// asked to move away from. Nothing here is ever added to a window: the renderer measures
/// and arranges it off-screen (see <see cref="SessionCardRenderer"/>).
/// </para>
/// <para>
/// The font family is set explicitly rather than inherited. An off-tree control inherits no
/// window font, and the export must not change appearance with the app's UI scale — the
/// 0.51.1 lesson (the Stats header had to be composed with explicit values for the same
/// reason).
/// </para>
/// </remarks>
[SuppressMessage("Maintainability", "CA1515", Justification =
    "WPF must construct this control by its public XAML type name.")]
public sealed partial class SessionCardTemplate : UserControl
{
    /// <summary>The card's fixed export size; also the aspect the layout is tuned for.</summary>
    public const int CardWidth = 1200;
    public const int CardHeight = 675;

    /// <summary>
    /// How far the art may be enlarged past its own pixels before the panel stops growing it
    /// (owner-reported 2 August 2026: Xbox 360 box art "a bit small").
    /// </summary>
    /// <remarks>
    /// A cap rather than a ban. Refusing to upscale at all left console box art — typically
    /// a couple of hundred pixels — looking lost in a 400×675 panel; allowing an unbounded
    /// stretch is what made a 32×32 Steam icon a blurry slab. At 2× a real box fills the
    /// panel's width while a tiny icon still renders tiny, which is the honest outcome for
    /// both. This is the single number to change if the art wants to be larger or smaller.
    /// </remarks>
    public const double MaxArtUpscale = 2.0;

    /// <summary>The game name's largest and smallest sizes, and the width it has to fit.</summary>
    /// <remarks>
    /// The width is the content column (1200 − the 400 art panel) less its 52px margins.
    /// It is a constant rather than a measurement because <see cref="FitGameNameSize"/> runs
    /// before layout — the template is filled, then measured, then rendered — and because a
    /// fixed-size card should not have its typography depend on when it is asked.
    /// </remarks>
    public const double NameWidth = 696;
    public const double MaxNameFontSize = 52;
    public const double MinNameFontSize = 30;

    /// <summary>
    /// The largest size a name is allowed once it needs a SECOND line.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The card is a fixed 675px tall and the layout below the name is not compressible —
    /// the ring alone is 196px. A second line at the full 52px cost about 70px and pushed
    /// the session block past the bottom edge, which cropped the ring (owner-reported
    /// 2 August 2026). Wrapping is still allowed; it just has to pay for itself.
    /// </para>
    /// <para>
    /// This is the STARTING point for a wrapped name, not the guarantee. It was chosen as
    /// an estimate of what the column could spare, and the column grew after it (the
    /// first-unlock line, the completion chip, the milestone banner) until two lines at 44
    /// pushed the last line off the card (owner-reported 24 September 2026, "Vampire
    /// Crawlers: The Turbo Wildcard from Vampire Survivors"). <see cref="FitToCardHeight"/>
    /// now measures the filled column and shrinks the name until it fits.
    /// </para>
    /// </remarks>
    public const double MaxWrappedNameFontSize = 44;

    /// <summary>
    /// The width the content column is measured at: the card less the art panel. The
    /// column's own margins come off inside the measure, leaving <see cref="NameWidth"/>.
    /// </summary>
    public const double ContentColumnWidth = CardWidth - 400;

    /// <summary>
    /// The name size the fit protects before it starts tightening the gaps: above it, the
    /// name alone gives ground; below it, the gaps go first, so a crowded card reads as a
    /// tighter card rather than a small-named one.
    /// </summary>
    public const double ComfortableNameFontSize = 36;

    /// <summary>How far the vertical gaps may tighten: half their design values, never less.</summary>
    public const double MinGapScale = 0.5;

    /// <summary>The name block's MaxHeight as the XAML sets it — two lines at the largest size.</summary>
    private readonly double _nameMaxHeight;

    /// <summary>The gaps the fit may tighten, with their design margins.</summary>
    private readonly (FrameworkElement Element, Thickness Design)[] _gaps;

    /// <summary>
    /// The headline's width and size range. The width is the content column less the
    /// completion ring beside it (196px) and the ring's 24px margin — the headline, unlike
    /// the game name, never runs under the ring.
    /// </summary>
    /// <remarks>
    /// Owner-reported 7 August 2026: "3 Achievements · +600 G" wrapped its "G" onto a second
    /// line ("the +600G is cut off and looks bad"). The floor sits just above the 26px
    /// detail line below it, so a shrunken headline still reads as the block's loudest line.
    /// </remarks>
    public const double HeadlineWidth = 476;
    public const double MaxHeadlineFontSize = 44;
    public const double MinHeadlineFontSize = 28;

    /// <summary>
    /// The largest size (44 down to the floor) at which <paramref name="headline"/> fits on
    /// ONE line beside the ring. The XAML keeps <c>TextWrapping</c> as the last resort for a
    /// headline that cannot fit even at the floor, where wrapping beats clipping.
    /// </summary>
    public static double FitHeadlineSize(string? headline)
    {
        if (string.IsNullOrWhiteSpace(headline)) return MaxHeadlineFontSize;
        var typeface = new Typeface(
            new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        for (var size = MaxHeadlineFontSize; size > MinHeadlineFontSize; size -= 2)
        {
            if (WrappedHeight(headline, typeface, size, HeadlineWidth)
                <= SingleLineHeight(typeface, size) + 0.5)
            {
                return size;
            }
        }

        return MinHeadlineFontSize;
    }

    /// <summary>
    /// The largest size at which <paramref name="name"/> fits in two lines, down to
    /// <see cref="MinNameFontSize"/> (owner-reported 2 August 2026: "Minecraft:
    /// PlayStation®5 Edition" was ellipsised).
    /// </summary>
    /// <remarks>
    /// Measured at 1.0 pixels-per-dip on purpose: the card is always rendered into a 96 DPI
    /// bitmap, so the answer must not vary with the monitor the app happens to be on. Two
    /// lines rather than more because the name sits above a fixed layout — a third line
    /// would push the session block down.
    /// </remarks>
    public static double FitGameNameSize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return MaxNameFontSize;
        var typeface = new Typeface(
            new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        // Pass 1: the largest size that fits on ONE line keeps the headline at full size.
        for (var size = MaxNameFontSize; size > MinNameFontSize; size -= 2)
        {
            if (WrappedHeight(name, typeface, size) <= SingleLineHeight(typeface, size) + 0.5)
                return size;
        }

        // Pass 2: it has to wrap, so it drops to the two-line ceiling first — a second line
        // at full size overflows the card and crops the ring.
        for (var size = MaxWrappedNameFontSize; size > MinNameFontSize; size -= 2)
        {
            if (WrappedHeight(name, typeface, size) <= (SingleLineHeight(typeface, size) * 2) + 0.5)
                return size;
        }

        return MinNameFontSize;
    }

    /// <summary>
    /// One line's height for this typeface and size.
    /// </summary>
    /// <remarks>
    /// Measured from a probe string rather than read from <c>FormattedText.LineHeight</c>,
    /// which is a SETTER for an override and does not report the font's natural line
    /// spacing until something assigns it. Comparing against it silently made every name
    /// "not fit", so every card fell to the smallest size — the first cut of this method
    /// did exactly that.
    /// </remarks>
    private static double SingleLineHeight(Typeface typeface, double size) =>
        new FormattedText("Ag", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            typeface, size, Brushes.Black, pixelsPerDip: 1.0).Height;

    private static double WrappedHeight(
        string name, Typeface typeface, double size, double width = NameWidth) =>
        new FormattedText(name, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            typeface, size, Brushes.Black, pixelsPerDip: 1.0)
        {
            MaxTextWidth = width,
        }.Height;

    public SessionCardTemplate()
    {
        InitializeComponent();
        _nameMaxHeight = GameNameText.MaxHeight;
        _gaps =
        [
            (SessionDivider, SessionDivider.Margin),
            (SessionBlock, SessionBlock.Margin),
            (PlatinumBanner, PlatinumBanner.Margin),
            (LifetimeDivider, LifetimeDivider.Margin),
            (CompletionSpanChip, CompletionSpanChip.Margin),
            (FirstUnlockText, FirstUnlockText.Margin),
        ];
    }

    /// <summary>Fills the template in. Every optional line is removed, never blanked.</summary>
    /// <param name="art">
    /// Already-decoded artwork, or null — a null renders the flat panel, which is the
    /// designed fallback and not an error state.
    /// </param>
    /// <param name="platinum">
    /// The game's decoded platinum trophy icon, or null. Already muted by the caller when
    /// the platinum is not held — muting is a pixel operation, so it belongs with the decode
    /// rather than here.
    /// </param>
    public void Populate(SessionCardData data, ImageSource? art, ImageSource? platinum = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        ApplyPlatinum(data, platinum);

        // Both layers share one decode. With no art the backdrop and veil come off entirely
        // so the panel is the flat themed block, not a dark rectangle over nothing.
        ArtImage.Source = art;
        ArtBrush.ImageSource = art;
        var hasArt = art is not null ? Visibility.Visible : Visibility.Collapsed;
        ArtBackdrop.Visibility = hasArt;
        ArtVeil.Visibility = hasArt;
        if (art is BitmapSource bitmap && bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0)
        {
            ArtImage.MaxWidth = bitmap.PixelWidth * MaxArtUpscale;
            ArtImage.MaxHeight = bitmap.PixelHeight * MaxArtUpscale;
        }
        else
        {
            ArtImage.ClearValue(MaxWidthProperty);
            ArtImage.ClearValue(MaxHeightProperty);
        }
        AttributionText.Text = SessionCardText.Attribution(data);
        GameNameText.Text = data.Recap.GameName;
        GameNameText.FontSize = FitGameNameSize(data.Recap.GameName);
        var headline = SessionCardText.Headline(data.Recap);
        HeadlineText.Text = headline;
        HeadlineText.FontSize = FitHeadlineSize(headline);
        SessionDetailText.Text = SessionCardText.SessionDetail(data);

        ApplyRing(SessionCardRing.For(data));

        // Tile captions are capitalised too (owner decision, 2 August 2026). The ORDER is
        // the point: count, then the platform's own middle figure — Gamerscore on Xbox, the
        // platinum on PlayStation — then playtime, so all three platforms read alike.
        LifetimeTiles.Children.Clear();
        if (SessionCardText.LifetimeUnlockedText(data) is { } unlocked)
        {
            AddTile(unlocked,
                PlatformTerms.SaysTrophy(data.Recap.Platform) ? "Trophies earned" : "Unlocked");
        }

        if (SessionCardText.LifetimeScoreText(data.Lifetime) is { } score)
            AddTile(score, "Gamerscore");
        AddPlatinumTile(data, platinum);
        if (SessionCardText.PlaytimeValue(data.Lifetime) is { } played)
            AddTile(played, "Play time");

        // Collapsed, not Hidden: a hidden Border still reserves its height and its 18px top
        // margin, which would leave a gap between the tiles and the first-unlock line on every
        // card that is not complete — that is to say, on almost all of them.
        var completionSpan = SessionCardText.CompletionSpanText(data);
        CompletionSpanLabel.Text = completionSpan ?? "";
        CompletionSpanChip.Visibility =
            completionSpan is null ? Visibility.Collapsed : Visibility.Visible;

        var firstUnlock = SessionCardText.FirstUnlockText(data.Lifetime);
        FirstUnlockText.Text = firstUnlock ?? "";
        FirstUnlockText.Visibility = firstUnlock is null ? Visibility.Collapsed : Visibility.Visible;

        FitToCardHeight();
    }

    /// <summary>
    /// Keeps the filled content column inside the card's height (0.55.31). Four levers, in
    /// order, each two points or a tenth at a time until the column's natural height fits:
    /// the name shrinks from the size <see cref="FitGameNameSize"/> chose down to
    /// <see cref="ComfortableNameFontSize"/>; the vertical gaps tighten down to
    /// <see cref="MinGapScale"/>; the name goes on down to <see cref="MinNameFontSize"/>; and
    /// at that floor it gives up its second line rather than the card's last.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Measured rather than budgeted on purpose. The two-line ceiling was a budget, and it
    /// went stale the moment the column gained a line (owner-reported 24 September 2026:
    /// the name wrapped, and "First unlock 16 September 2026" was cut through at the bottom
    /// edge). Measuring the column as filled — banner, chip, first-unlock line and all —
    /// cannot go stale the same way, because it asks the layout what it needs instead of
    /// assuming.
    /// </para>
    /// <para>
    /// The column is measured at an unbounded height so its star spacer collapses to nothing
    /// and the desired height is the content's own; the margins are inside that figure, so
    /// the comparison is against the whole card height. The template is measured again by
    /// the renderer afterwards, at the card's real size, which is the layout that ships.
    /// </para>
    /// </remarks>
    private void FitToCardHeight()
    {
        GameNameText.MaxHeight = _nameMaxHeight;
        var gapScale = 1.0;
        ApplyGapScale(gapScale);
        while (!ColumnFits())
        {
            if (GameNameText.FontSize - 2 >= ComfortableNameFontSize)
            {
                GameNameText.FontSize -= 2;
            }
            else if (gapScale - 0.1 >= MinGapScale - 0.001)
            {
                gapScale = Math.Round(gapScale - 0.1, 1);
                ApplyGapScale(gapScale);
            }
            else if (GameNameText.FontSize - 2 >= MinNameFontSize)
            {
                GameNameText.FontSize -= 2;
            }
            else
            {
                // Everything has given what it can: the second line goes, and the XAML's
                // trimming ellipsises the one that stays. A trimmed name is a smaller loss
                // than a cut card.
                var typeface = new Typeface(
                    new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
                GameNameText.MaxHeight = SingleLineHeight(typeface, GameNameText.FontSize) + 0.5;
                return;
            }
        }
    }

    /// <summary>Scales the top and bottom of every tightenable gap; the sides never move.</summary>
    private void ApplyGapScale(double scale)
    {
        foreach (var (element, design) in _gaps)
        {
            element.Margin = new Thickness(
                design.Left, Math.Round(design.Top * scale), design.Right, Math.Round(design.Bottom * scale));
        }
    }

    /// <summary>
    /// Whether the content column, as currently filled and sized, fits the card's height.
    /// </summary>
    /// <remarks>
    /// Invalidated by hand from each changed element up to the column: off-tree there is no
    /// layout pass to carry a dirty measure up through the panels, so Measure would hand back
    /// the cached answer and every size would "overflow" identically — the first cut of the
    /// fit did exactly that and trimmed every wrapped name to one line.
    /// </remarks>
    private bool ColumnFits()
    {
        InvalidateUpToColumn(GameNameText);
        foreach (var (element, _) in _gaps) InvalidateUpToColumn(element);
        ContentColumn.Measure(new Size(ContentColumnWidth, double.PositiveInfinity));
        return ContentColumn.DesiredSize.Height <= CardHeight + 0.5;
    }

    private void InvalidateUpToColumn(FrameworkElement element)
    {
        DependencyObject? current = element;
        while (current is UIElement ui)
        {
            ui.InvalidateMeasure();
            if (ReferenceEquals(current, ContentColumn)) return;
            current = VisualTreeHelper.GetParent(current);
        }
    }

    /// <summary>
    /// The two platinum surfaces: the session banner (only when won THIS session) and the
    /// all-time tile (only when the game has a platinum at all).
    /// </summary>
    private void ApplyPlatinum(SessionCardData data, ImageSource? platinum)
    {
        // One banner for the session's headline milestone — the platinum, or a content group
        // finished. The trophy image belongs only to the platinum; a "Base game complete"
        // has no icon of its own and must not borrow one.
        var banner = SessionCardText.MilestoneBanner(data.Recap);
        var isPlatinum = SessionCardText.PlatinumBanner(data.Recap) is not null;
        PlatinumBanner.Visibility = banner is null ? Visibility.Collapsed : Visibility.Visible;
        PlatinumBannerText.Text = banner ?? "";
        PlatinumBannerIcon.Source = isPlatinum ? platinum : null;
        PlatinumBannerIcon.Visibility = isPlatinum ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// The all-time platinum tile, in the same slot Gamerscore occupies on Xbox.
    /// </summary>
    /// <remarks>
    /// Adds NOTHING when the game defines no platinum. A greyed platinum on a game that
    /// cannot have one reads as a failure rather than an absence, and an empty tile would
    /// leave a gap where the other platforms have a figure.
    /// </remarks>
    private void AddPlatinumTile(SessionCardData data, ImageSource? platinum)
    {
        if (data.PlatinumIconUrl is not { Length: > 0 }) return;

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 56, 0),
            VerticalAlignment = VerticalAlignment.Top,
        };
        row.Children.Add(new Image
        {
            Source = platinum,
            Width = 52,
            Height = 52,
            VerticalAlignment = VerticalAlignment.Top,
        });
        var text = new StackPanel
        {
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Top,
        };
        // The same 34/21 pair AddTile uses. At 26 the value was shorter, which lifted the
        // caption above its neighbours' (owner-reported 2 August 2026) — the tiles share a
        // baseline only while they share these sizes.
        text.Children.Add(new TextBlock
        {
            Text = SessionCardText.PlatinumStatusText(data.PlatinumHeld),
            FontSize = 34,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource(data.PlatinumHeld ? "TextPrimary" : "TextMuted"),
        });
        text.Children.Add(new TextBlock
        {
            Text = "Platinum",
            FontSize = 21,
            Margin = new Thickness(0, 4, 0, 0),
            Foreground = (Brush)FindResource("TextMuted"),
        });
        row.Children.Add(text);
        LifetimeTiles.Children.Add(row);
    }

    private void AddTile(string value, string label)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 0, 56, 0) };
        stack.Children.Add(new TextBlock
        {
            Text = value,
            FontSize = 34,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("TextPrimary"),
        });
        stack.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 21,
            Margin = new Thickness(0, 4, 0, 0),
            Foreground = (Brush)FindResource("TextMuted"),
        });
        LifetimeTiles.Children.Add(stack);
    }

    /// <summary>
    /// Draws the two arcs, or removes the ring entirely. The removal is the honest case,
    /// not a failure: <see cref="SessionCardRing.For"/> withholds the ring when the total is
    /// a lower bound, because the arc would be drawn further round than the app can support.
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
        // The radius is set from the WIDEST stroke so the thicker gain arc still fits inside
        // the host rather than being clipped where it overhangs.
        var radius = (RingHost.Width - RingGain.StrokeThickness) / 2;
        RingTrack.Data = new EllipseGeometry(centre, radius, radius);
        RingBase.Data = Arc(centre, radius, 0, arcs.BaseFraction);
        RingGain.Data = Arc(centre, radius, arcs.BaseFraction, arcs.GainFraction);
        RingLabel.Text = arcs.Label ?? "";
        RingGainLabel.Text = arcs.GainLabel ?? "";
        RingGainLabel.Visibility = arcs.GainLabel is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// An arc of the circle starting at 12 o'clock and sweeping clockwise. A zero sweep
    /// returns null rather than a degenerate segment, so a session that earned nothing
    /// leaves the bright slice genuinely absent instead of painting a round-capped dot.
    /// Shared with the game recap card's ring (0.54.37).
    /// </summary>
    internal static Geometry? Arc(Point centre, double radius, double startFraction, double sweepFraction)
    {
        if (sweepFraction <= 0) return null;
        if (startFraction + sweepFraction >= 1) return new EllipseGeometry(centre, radius, radius);

        var start = PointOn(centre, radius, startFraction);
        var end = PointOn(centre, radius, startFraction + sweepFraction);
        var figure = new PathFigure { StartPoint = start, IsClosed = false, IsFilled = false };
        figure.Segments.Add(new ArcSegment(
            end, new Size(radius, radius), 0,
            isLargeArc: sweepFraction > 0.5, SweepDirection.Clockwise, isStroked: true));
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    private static Point PointOn(Point centre, double radius, double fraction)
    {
        var angle = (fraction * 2 * Math.PI) - (Math.PI / 2);
        return new Point(centre.X + (radius * Math.Cos(angle)), centre.Y + (radius * Math.Sin(angle)));
    }
}
