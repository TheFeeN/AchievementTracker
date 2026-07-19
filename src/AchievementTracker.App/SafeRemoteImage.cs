using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using AchievementTracker.Core.Services;

namespace AchievementTracker.App;

/// <summary>
/// WPF image whose remote bytes are fetched through the redirect-validating, size-bounded service
/// image downloader before WPF sees them. Invalid or failed images render blank.
/// </summary>
public sealed class SafeRemoteImage : Image
{
    public static readonly DependencyProperty UrlProperty = DependencyProperty.Register(
        nameof(Url), typeof(string), typeof(SafeRemoteImage),
        new PropertyMetadata(null, OnLoadPropertyChanged));

    public static readonly DependencyProperty DecodePixelWidthProperty = DependencyProperty.Register(
        nameof(DecodePixelWidth), typeof(int), typeof(SafeRemoteImage),
        new PropertyMetadata(64, OnLoadPropertyChanged, CoerceDecodePixelWidth));

    private CancellationTokenSource? _loadCancellation;

    public SafeRemoteImage()
    {
        Loaded += (_, _) => StartLoad();
        Unloaded += (_, _) => CancelLoad();
    }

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

    private static void OnLoadPropertyChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is SafeRemoteImage image && image.IsLoaded) image.StartLoad();
    }

    private static object CoerceDecodePixelWidth(DependencyObject target, object value) =>
        Math.Clamp((int)value, 1, 256);

    private void StartLoad()
    {
        CancelLoad();
        Source = null;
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
    private async Task LoadAsync(CancellationTokenSource cancellation)
    {
        try
        {
            var bytes = await App.Images.DownloadAsync(Url, cancellation.Token);
            if (bytes is null || !ReferenceEquals(_loadCancellation, cancellation)) return;

            using var stream = new MemoryStream(bytes, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = DecodePixelWidth;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            if (ReferenceEquals(_loadCancellation, cancellation)) Source = image;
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
}
