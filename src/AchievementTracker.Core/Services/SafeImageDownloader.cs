using System.Net;
using System.Diagnostics.CodeAnalysis;

namespace AchievementTracker.Core.Services;

/// <summary>Bounds for controlled external-image downloads.</summary>
public sealed record SafeImageDownloadOptions(int MaxRedirects, int MaxResponseBytes)
{
    public static SafeImageDownloadOptions Default { get; } = new(5, 8 * 1024 * 1024);
}

/// <summary>
/// Downloads an allow-listed service image without automatic redirects. Every redirect destination
/// is normalized and revalidated through <see cref="IconUrlPolicy"/> before another request is made.
/// </summary>
public sealed class SafeImageDownloader : IDisposable
{
    private readonly HttpClient _http;
    private readonly SafeImageDownloadOptions _options;
    private readonly bool _ownsHttp;

    public SafeImageDownloader(HttpClient http, SafeImageDownloadOptions? options = null)
        : this(http, options ?? SafeImageDownloadOptions.Default, ownsHttp: false)
    {
    }

    private SafeImageDownloader(HttpClient http, SafeImageDownloadOptions options, bool ownsHttp)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (options.MaxRedirects < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxRedirects cannot be negative.");
        if (options.MaxResponseBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxResponseBytes must be positive.");

        _http = http;
        _options = options;
        _ownsHttp = ownsHttp;
    }

    /// <summary>Creates the production client. Redirects must remain disabled at the handler.</summary>
    [SuppressMessage("Reliability", "CA2000", Justification =
        "HttpClient takes ownership of the handler and this downloader disposes that client.")]
    public static SafeImageDownloader CreateDefault()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            CheckCertificateRevocationList = true,
            UseCookies = false,
        };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("AchievementTracker/0.1");
        return new SafeImageDownloader(http, SafeImageDownloadOptions.Default, ownsHttp: true);
    }

    /// <summary>Returns bounded image bytes, or null for any rejected/failed response.</summary>
    [SuppressMessage("Design", "CA1054", Justification =
        "This string overload is the validation boundary for untrusted service-supplied image locations; converting to Uri first would bypass IconUrlPolicy.")]
    public async Task<byte[]?> DownloadAsync(string? url, CancellationToken cancellationToken = default)
    {
        var current = IconUrlPolicy.TryCreateDisplayUri(url);
        if (current is null) return null;

        try
        {
            var redirects = 0;
            while (true)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                using var response = await _http.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);

                if (IsRedirect(response.StatusCode))
                {
                    if (redirects >= _options.MaxRedirects || response.Headers.Location is not { } location)
                        return null;

                    Uri destinationUri;
                    try
                    {
                        destinationUri = location.IsAbsoluteUri ? location : new Uri(current, location);
                    }
                    catch (UriFormatException)
                    {
                        return null;
                    }

                    current = IconUrlPolicy.TryCreateDisplayUri(destinationUri.AbsoluteUri);
                    if (current is null) return null;
                    redirects++;
                    continue;
                }

                if (!response.IsSuccessStatusCode) return null;
                var contentLength = response.Content.Headers.ContentLength;
                if (contentLength is > 0 && contentLength > _options.MaxResponseBytes)
                {
                    return null;
                }

                using var source = await response.Content.ReadAsStreamAsync(cancellationToken)
                    .ConfigureAwait(false);
                using var destination = new MemoryStream();
                var buffer = new byte[81920];
                var total = 0;
                while (true)
                {
                    var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read == 0) break;
                    total += read;
                    if (total > _options.MaxResponseBytes) return null;
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                        .ConfigureAwait(false);
                }

                return total == 0 ? null : destination.ToArray();
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null; // Per-request timeout: a missing icon is cosmetic.
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }

    private static bool IsRedirect(HttpStatusCode statusCode) => statusCode is
        HttpStatusCode.MovedPermanently or
        HttpStatusCode.Found or
        HttpStatusCode.SeeOther or
        HttpStatusCode.TemporaryRedirect or
        HttpStatusCode.PermanentRedirect;
}
