using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AchievementTracker.App.Views;
using AchievementTracker.Core.Services;

namespace AchievementTracker.App;

/// <summary>
/// Renders the exported recap card. The template is built, filled and measured entirely
/// OFF-SCREEN — it is never added to a window — so the export looks the same whatever the
/// Stats tab is doing, and at a fixed size regardless of the app's UI scale.
/// </summary>
public static class SessionCardRenderer
{
    /// <summary>
    /// Draws the card at its native 1200x675.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The <see cref="VisualBrush"/> is load-bearing — do not "simplify" this to
    /// <c>bitmap.Render(control)</c>.</b> <see cref="RenderTargetBitmap.Render"/> draws a
    /// visual at its LAYOUT OFFSET within its parent, so an element positioned anywhere but
    /// the origin paints outside a bitmap sized to the element. That is exactly how the
    /// 1 August 2026 blank-PNG bug happened (fixed in 0.51.4), and an off-tree control is no
    /// guarantee of a zero offset. Re-drawing through a brush at the origin is what makes it
    /// deterministic.
    /// </para>
    /// <para>
    /// The opaque backdrop is also deliberate: the template's own background does not extend
    /// under rounded corners, and a transparent hole in a shared PNG reads as a rendering
    /// fault on whatever it is posted to.
    /// </para>
    /// </remarks>
    public static BitmapSource Render(SessionCardData data, ImageSource? art, ImageSource? platinum = null)
    {
        ArgumentNullException.ThrowIfNull(data);

        var template = new SessionCardTemplate();
        template.Populate(data, art, platinum);
        return RenderTemplate(template);
    }

    /// <summary>
    /// Draws the GAME recap card (0.54.37) at the same native size, through the same
    /// off-screen path — one renderer, two templates, so the two cards cannot drift in size,
    /// backdrop or pixel format.
    /// </summary>
    public static BitmapSource Render(GameCardData data, ImageSource? art, ImageSource? platinum = null)
    {
        ArgumentNullException.ThrowIfNull(data);

        var template = new GameCardTemplate();
        template.Populate(data, art, platinum);
        return RenderTemplate(template);
    }

    private static BitmapSource RenderTemplate(FrameworkElement template)
    {
        var size = new Size(SessionCardTemplate.CardWidth, SessionCardTemplate.CardHeight);
        template.Measure(size);
        template.Arrange(new Rect(size));
        template.UpdateLayout();

        var bounds = new Rect(size);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            if (Application.Current?.TryFindResource("BgDark") is Brush backdrop)
                context.DrawRectangle(backdrop, null, bounds);
            context.DrawRectangle(new VisualBrush(template), null, bounds);
        }

        var bitmap = new RenderTargetBitmap(
            SessionCardTemplate.CardWidth, SessionCardTemplate.CardHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>Encodes a rendered card to PNG bytes.</summary>
    public static byte[] ToPng(BitmapSource bitmap)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>
    /// Fetches and decodes the card's artwork, or returns null. Null is the DESIGNED
    /// outcome, not a failure: the template renders a flat panel, and every failure mode
    /// here — no URL, a blocked host, a dead link, unreadable bytes — must land there rather
    /// than stopping an export the owner asked for.
    /// </summary>
    /// <remarks>
    /// The bytes come through <see cref="App.Images"/>, the same redirect-validating,
    /// size-bounded downloader every other remote image uses; this method never touches the
    /// network itself. The decode deliberately does NOT reuse
    /// <see cref="SafeRemoteImage.CreateTileSource"/>, which centre-crops to a square for the
    /// list tiles — the card's panel is 400x675 and wants the tall crop, and it decodes at
    /// panel size rather than the tiles' 256px ceiling so the art is not upscaled.
    /// </remarks>
    [SuppressMessage("Design", "CA1031", Justification =
        "Card artwork is cosmetic: any failure must fall back to the flat panel, never fail the export.")]
    public static async Task<ImageSource?> LoadArtAsync(
        ICardArtwork card, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(card);
        // Steam's portrait box art does not exist for much of the back catalogue, so the
        // header capsule stands in, and the stored icon is the last resort (0.52.6 — a
        // brand-new title 404s BOTH store URLs, its assets living only at the hashed
        // store_item_assets paths, and the card panel rendered empty). Each later request
        // only happens when the one before genuinely has nothing — and a rung the
        // negative memo knows 404'd this session is skipped outright (0.52.7): the card
        // renders several times an evening, and re-spending the same dead store requests
        // each time is half of what made it slow. The walker never skips the last
        // candidate, so a stale memo can cost art quality but never blank the panel.
        return await SafeRemoteImage.ArtMisses.WalkAsync(
            new[] { card.ArtUrl, card.ArtFallbackUrl, card.ArtLastResortUrl },
            url => LoadOneAsync(url, ct)).ConfigureAwait(false);
    }

    /// <summary>
    /// The game's platinum trophy icon, greyed when the platinum is not held.
    /// </summary>
    /// <remarks>
    /// Muting reuses <see cref="SafeRemoteImage.CreateMutedSource"/> — the same greyscale
    /// the achievement lists already apply to locked rows, so a locked platinum looks locked
    /// in exactly the way the rest of the app has taught. Null when the game defines no
    /// platinum, which the template renders as nothing at all.
    /// </remarks>
    public static async Task<ImageSource?> LoadPlatinumAsync(
        ICardArtwork card, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (card.PlatinumIconUrl is not { Length: > 0 } url) return null;
        var loaded = await LoadOneAsync(url, ct).ConfigureAwait(false);
        if (card.PlatinumHeld || loaded is not BitmapSource colour) return loaded;
        var muted = SafeRemoteImage.CreateMutedSource(colour);
        return muted;
    }

    private static async Task<ImageSource?> LoadOneAsync(string? url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        try
        {
            var bytes = await App.Images.DownloadAsync(url, ct).ConfigureAwait(false);
            if (bytes is null) return null;
            return await Task.Run(() => DecodeForPanel(bytes), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Application", "SessionCard.Art", ex, severity: "Warning");
            return null;
        }
    }

    /// <summary>
    /// Decodes once for both layers of the art panel — the sharp centred image and the
    /// blurred backdrop behind it.
    /// </summary>
    /// <remarks>
    /// The longest edge is capped rather than a fixed dimension being forced, and a source
    /// already smaller than the cap is decoded at its NATIVE size. Forcing a decode
    /// dimension upscales a small source during decode, which is how a 32×32 Steam icon
    /// became a blurry slab; the template pairs this with
    /// <c>StretchDirection="DownOnly"</c> so such a source stays small and sharp instead.
    /// The cap is generous because the same bitmap also feeds the backdrop, which is scaled
    /// up to cover the panel before being blurred.
    /// </remarks>
    private static BitmapSource DecodeForPanel(byte[] bytes)
    {
        const int LongestEdge = 900;
        int width, height;
        using (var headerStream = new MemoryStream(bytes, writable: false))
        {
            var header = BitmapDecoder.Create(
                headerStream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            width = header.PixelWidth;
            height = header.PixelHeight;
        }

        using var stream = new MemoryStream(bytes, writable: false);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        if (width >= height && width > LongestEdge) image.DecodePixelWidth = LongestEdge;
        else if (height > width && height > LongestEdge) image.DecodePixelHeight = LongestEdge;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
