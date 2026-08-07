using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AchievementTracker.Core.Services;

namespace AchievementTracker.App;

/// <summary>
/// WPF image whose remote bytes are fetched through the redirect-validating, size-bounded service
/// image downloader before WPF sees them. Invalid or failed images render blank.
/// </summary>
[SuppressMessage("Maintainability", "CA1515", Justification =
    "WPF must construct this control by its public XAML type name.")]
public sealed class SafeRemoteImage : Image
{
    public static readonly DependencyProperty UrlProperty = DependencyProperty.Register(
        nameof(Url), typeof(string), typeof(SafeRemoteImage),
        new PropertyMetadata(null, OnLoadPropertyChanged));

    public static readonly DependencyProperty DecodePixelWidthProperty = DependencyProperty.Register(
        nameof(DecodePixelWidth), typeof(int), typeof(SafeRemoteImage),
        new PropertyMetadata(64, OnLoadPropertyChanged, CoerceDecodePixelWidth));

    public static readonly DependencyProperty MutedProperty = DependencyProperty.Register(
        nameof(Muted), typeof(bool), typeof(SafeRemoteImage),
        new PropertyMetadata(false, OnMutedChanged));

    public static readonly DependencyProperty FallbackUrlProperty = DependencyProperty.Register(
        nameof(FallbackUrl), typeof(string), typeof(SafeRemoteImage),
        new PropertyMetadata(null, OnLoadPropertyChanged));

    public static readonly DependencyProperty MuteFallbackProperty = DependencyProperty.Register(
        nameof(MuteFallback), typeof(bool), typeof(SafeRemoteImage),
        new PropertyMetadata(false));

    /// <summary>Shared decoded-image memo (0.50.5) — see its remarks for the bound.</summary>
    internal static readonly DecodedImageMemo Memo = new();

    /// <summary>
    /// Session-scoped negative memo of art URLs known to 404 (0.52.7) — shared with
    /// the recap card's art chain (<see cref="SessionCardRenderer"/>) so both
    /// owner-reported surfaces stop re-spending dead requests.
    /// </summary>
    internal static readonly MissingArtMemo ArtMisses = new();

    private CancellationTokenSource? _loadCancellation;
    private BitmapSource? _colourSource;
    private BitmapSource? _mutedSource;

    public SafeRemoteImage()
    {
        Loaded += (_, _) => StartLoad();
        Unloaded += (_, _) => CancelLoad();
    }

    [SuppressMessage("Design", "CA1056", Justification =
        "The dependency property receives untrusted service URL strings from view-model bindings; SafeImageDownloader is the validation boundary.")]
    public string? Url
    {
        get => (string?)GetValue(UrlProperty);
        set => SetValue(UrlProperty, value);
    }

    public int DecodePixelWidth
    {
        get => (int)GetValue(DecodePixelWidthProperty);
        set => SetValue(DecodePixelWidthProperty, value);
    }

    /// <summary>
    /// A second URL tried when <see cref="Url"/> yields no image (0.52.6, owner-reported:
    /// Steam's schema hands out grey-icon URLs that 404 until Valve generates the variants
    /// for a brand-new title, so every locked row rendered blank while the colour icon
    /// loaded fine). Same policy, downloader, and memo as the primary; the result is also
    /// memoised under the PRIMARY key so a tab switch does not re-spend the failed request.
    /// </summary>
    [SuppressMessage("Design", "CA1056", Justification =
        "Same contract as Url: an untrusted service-supplied string validated by SafeImageDownloader.")]
    public string? FallbackUrl
    {
        get => (string?)GetValue(FallbackUrlProperty);
        set => SetValue(FallbackUrlProperty, value);
    }

    /// <summary>
    /// Greyscales an image served by <see cref="FallbackUrl"/> (0.52.7, owner
    /// decision): the pane's fallback is the colour icon standing in for a locked
    /// row's MISSING grey art, and an unmuted colour icon is the one place a locked
    /// row could read as unlocked at a glance. Applied at decode time — before the
    /// memo store — so a tab-switch re-present is identical. Static in the template,
    /// so changing it does not reload; meaningless without a FallbackUrl.
    /// </summary>
    public bool MuteFallback
    {
        get => (bool)GetValue(MuteFallbackProperty);
        set => SetValue(MuteFallbackProperty, value);
    }

    /// <summary>
    /// Greys out and dims the image (locked rows on platforms that ship no separate
    /// grey art). Purely presentational: toggling re-presents the already-downloaded
    /// bytes and never triggers another fetch.
    /// </summary>
    public bool Muted
    {
        get => (bool)GetValue(MutedProperty);
        set => SetValue(MutedProperty, value);
    }

    private static void OnLoadPropertyChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is SafeRemoteImage image && image.IsLoaded) image.StartLoad();
    }

    private static void OnMutedChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is SafeRemoteImage image) image.ApplyPresentation();
    }

    [SuppressMessage("Performance", "CA1859", Justification =
        "DependencyProperty.CoerceValueCallback requires an object return value.")]
    private static object CoerceDecodePixelWidth(DependencyObject target, object value) =>
        Math.Clamp((int)value, 1, 256);

    private void StartLoad()
    {
        CancelLoad();
        // Owner-reported (31 July 2026): a tab switch rebuilds the visual tree and
        // every image restarted blank from disk. A memo hit re-presents the
        // already-validated decode instantly — frozen bitmaps are shareable — and
        // only genuinely new content walks the async pipeline below.
        if (!string.IsNullOrWhiteSpace(Url) && Memo.TryGet(
                DecodedImageMemo.Key(Url, DecodePixelWidth)) is BitmapSource cached)
        {
            _colourSource = cached;
            _mutedSource = null;
            ApplyPresentation();
            return;
        }

        _colourSource = null;
        _mutedSource = null;
        ApplyPresentation();
        if (!IsLoaded || string.IsNullOrWhiteSpace(Url)) return;

        var cancellation = new CancellationTokenSource();
        _loadCancellation = cancellation;
        _ = LoadAsync(cancellation);
    }

    private void CancelLoad()
    {
        _loadCancellation?.Cancel();
        _loadCancellation = null;
    }

    [SuppressMessage("Design", "CA1031", Justification =
        "External image decode is cosmetic and must never break the WPF binding or notification path.")]
    [SuppressMessage("Reliability", "CA2007", Justification =
        "The continuation must return to the WPF dispatcher before assigning Image.Source.")]
    private async Task LoadAsync(CancellationTokenSource cancellation)
    {
        try
        {
            // The 0.52.7 negative memo: a primary the memo knows is missing — this URL
            // already 404'd this session, or a couple of its game's sibling greys did —
            // skips straight to its stand-in instead of re-spending the failed round
            // trip (owner-reported: a brand-new title's 33-row pane took ~a minute).
            // Only a primary with a distinct stand-in may skip; a lone URL always tries.
            var fallback = FallbackUrl;
            var hasStandIn = !string.IsNullOrWhiteSpace(fallback)
                && !string.Equals(fallback, Url, StringComparison.OrdinalIgnoreCase);
            var skipPrimary = hasStandIn && ArtMisses.ShouldSkip(Url!);
            var standInServed = false;
            byte[]? bytes = null;
            if (!skipPrimary)
            {
                bytes = await App.Images.DownloadAsync(Url, cancellation.Token);
                if (!ReferenceEquals(_loadCancellation, cancellation)) return;
            }
            if (bytes is null)
            {
                // The 0.52.6 fallback walk: the primary yielded nothing (policy-rejected,
                // 404, or unreadable), so try the declared stand-in through the identical
                // safe path.
                if (!hasStandIn) return;
                bytes = await App.Images.DownloadAsync(fallback, cancellation.Token);
                if (bytes is null || !ReferenceEquals(_loadCancellation, cancellation)) return;
                standInServed = true;
                // Recorded only here, with the stand-in's success in hand: a failed
                // primary beside a failed stand-in is what an outage looks like, and
                // memoising an outage would skip real art for the rest of the session.
                if (!skipPrimary && Url is { Length: > 0 } missedUrl)
                    ArtMisses.RecordMiss(missedUrl);
            }

            // Owner-reported (31 July 2026): the decode used to run on the UI
            // thread, so a tab re-entry decoding dozens of big Xbox tiles froze
            // the app until the burst drained. The decode result is frozen, so
            // producing it on a worker thread is safe; only the Source
            // assignment below needs the dispatcher. The dependency property is
            // read here, on the UI thread, before hopping.
            var tilePixels = DecodePixelWidth;
            var muteStandIn = standInServed && MuteFallback;
            var image = await Task.Run(() =>
            {
                var tile = CreateTileSource(bytes, tilePixels);
                // 0.52.7 (owner decision): the colour icon standing in for missing
                // grey art greyscales at decode time, so a locked row never reads
                // unlocked at a glance — and the memo store below stays
                // self-consistent when a tab switch re-presents it.
                return muteStandIn ? CreateMutedSource(tile) : tile;
            }, cancellation.Token);
            if (ReferenceEquals(_loadCancellation, cancellation))
            {
                // Still the current request, so Url is the one this load fetched.
                if (Url is { Length: > 0 } loadedUrl)
                    Memo.Set(DecodedImageMemo.Key(loadedUrl, tilePixels), image);
                _colourSource = image;
                _mutedSource = null;
                ApplyPresentation();
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException(
                "Application", "ExternalImage.Decode", ex, severity: "Warning");
        }
        finally
        {
            if (ReferenceEquals(_loadCancellation, cancellation)) _loadCancellation = null;
            cancellation.Dispose();
        }
    }

    /// <summary>Presents the downloaded image in its current muted/normal state.</summary>
    private void ApplyPresentation()
    {
        if (_colourSource is null)
        {
            Source = null;
            Opacity = 1.0;
            return;
        }
        if (Muted)
        {
            _mutedSource ??= CreateMutedSource(_colourSource);
            Source = _mutedSource;
            Opacity = 0.75;
        }
        else
        {
            Source = _colourSource;
            Opacity = 1.0;
        }
    }

    /// <summary>
    /// Decodes downloaded image bytes for a square tile. The limiting dimension is decoded to
    /// the tile size so a non-square source keeps its full sharpness — a fixed decode width
    /// left the PS3/PS4-era 320×176 PlayStation banners 18 px tall, which the 32×32 tile then
    /// upscaled blurry — and a non-square result is centre-cropped to square, because
    /// Image.Stretch=UniformToFill clips the right/bottom, so the visible square used to be
    /// the banner's left edge rather than its middle (owner-reported 24 July 2026).
    /// </summary>
    public static BitmapSource CreateTileSource(byte[] bytes, int tilePixels)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        bool wide;
        using (var headerStream = new MemoryStream(bytes, writable: false))
        {
            var header = BitmapDecoder.Create(
                headerStream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            wide = header.PixelWidth >= header.PixelHeight;
        }

        using var stream = new MemoryStream(bytes, writable: false);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        if (wide) image.DecodePixelHeight = tilePixels;
        else image.DecodePixelWidth = tilePixels;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        if (image.PixelWidth == image.PixelHeight) return image;

        var side = Math.Min(image.PixelWidth, image.PixelHeight);
        var crop = new CroppedBitmap(image, new Int32Rect(
            (image.PixelWidth - side) / 2, (image.PixelHeight - side) / 2, side, side));
        crop.Freeze();
        return crop;
    }

    /// <summary>
    /// Greyscale copy of an already-decoded image (ITU-R BT.601 luma, alpha preserved).
    /// Used for locked rows on platforms that supply no separate grey art, so a locked
    /// achievement/trophy never shows full-colour art that reads as unlocked.
    /// </summary>
    public static BitmapSource CreateMutedSource(BitmapSource source)
    {
        var bgra = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var width = bgra.PixelWidth;
        var height = bgra.PixelHeight;
        var stride = width * 4;
        var pixels = new byte[stride * height];
        bgra.CopyPixels(pixels, stride, 0);
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var luma = (byte)((pixels[i + 2] * 299 + pixels[i + 1] * 587 + pixels[i] * 114) / 1000);
            pixels[i] = luma;
            pixels[i + 1] = luma;
            pixels[i + 2] = luma;
        }
        var muted = BitmapSource.Create(width, height, bgra.DpiX, bgra.DpiY,
            PixelFormats.Bgra32, null, pixels, stride);
        muted.Freeze();
        return muted;
    }
}
