using System.Net;
using System.Diagnostics.CodeAnalysis;

namespace AchievementTracker.Core.Services;

/// <summary>Bounds for controlled external-image downloads.</summary>
public sealed record SafeImageDownloadOptions(int MaxRedirects, int MaxResponseBytes)
{
    public static SafeImageDownloadOptions Default { get; } = new(5, 8 * 1024 * 1024);

    /// <summary>
    /// The whole download's time limit, every redirect hop and the body included (code review
    /// PSR-14, owner default "a time limit", 15 November 2026). The client's own timeout stops at
    /// the headers under <see cref="HttpCompletionOption.ResponseHeadersRead"/>, so a download that
    /// stalled mid-body used to hang forever: on the recap card, that held the render gate and no
    /// later card was drawn until a restart. A download past the limit is a missing image.
    /// </summary>
    public TimeSpan Deadline { get; init; } = TimeSpan.FromSeconds(20);
}

/// <summary>
/// Downloads an allow-listed service image without automatic redirects. Every redirect destination
/// is normalized and revalidated through <see cref="IconUrlPolicy"/> before another request is made.
/// An optional <see cref="IconDiskCache"/> short-circuits repeat downloads: only bytes this
/// controlled path produced are ever cached, and a miss behaves exactly as if no cache existed.
/// </summary>
public sealed class SafeImageDownloader : IDisposable
{
    private readonly HttpClient _http;
    private readonly SafeImageDownloadOptions _options;
    private readonly bool _ownsHttp;
    private readonly IconDiskCache? _cache;
    private readonly bool _ownsCache;

    public SafeImageDownloader(HttpClient http, SafeImageDownloadOptions? options = null,
        IconDiskCache? cache = null)
        : this(http, options ?? SafeImageDownloadOptions.Default, ownsHttp: false, cache, ownsCache: false)
    {
    }

    private SafeImageDownloader(HttpClient http, SafeImageDownloadOptions options, bool ownsHttp,
        IconDiskCache? cache, bool ownsCache)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (options.MaxRedirects < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxRedirects cannot be negative.");
        if (options.MaxResponseBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxResponseBytes must be positive.");
        if (options.Deadline <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "Deadline must be positive.");

        _http = http;
        _options = options;
        _ownsHttp = ownsHttp;
        _cache = cache;
        _ownsCache = ownsCache;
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
        http.DefaultRequestHeaders.UserAgent.ParseAdd(AppUserAgent.Value);
        return new SafeImageDownloader(http, SafeImageDownloadOptions.Default, ownsHttp: true,
            new IconDiskCache(IconDiskCacheOptions.CreateDefault()), ownsCache: true);
    }

    /// <summary>Returns bounded image bytes, or null for any rejected/failed response.</summary>
    [SuppressMessage("Design", "CA1054", Justification =
        "This string overload is the validation boundary for untrusted service-supplied image locations; converting to Uri first would bypass IconUrlPolicy.")]
    public async Task<byte[]?> DownloadAsync(string? url, CancellationToken cancellationToken = default)
    {
        // RPCS3's icons are files on this PC (0.55.14). Its own scheme, checked before the URL
        // policy and never after it, so nothing here can be reached by a redirect; the narrow
        // rule about WHICH file may be read lives with the scheme, in Rpcs3IconSource.
        if (Rpcs3.Rpcs3IconSource.IsLocal(url))
            return await Task.Run(() => Rpcs3.Rpcs3IconSource.TryRead(url, _options.MaxResponseBytes), cancellationToken)
                .ConfigureAwait(false);

        var current = IconUrlPolicy.TryCreateDisplayUri(url);
        if (current is null) return null;

        // Cache key is the validated pre-redirect URI: a URL the policy rejects can never
        // reach the cache, and a hash-verified hit costs zero requests.
        var requested = current;
        if (_cache is not null)
        {
            var cached = await _cache.TryReadAsync(requested, cancellationToken).ConfigureAwait(false);
            if (cached is not null) return cached;
        }

        // PSR-14: one deadline over every hop and the body; the caller's own cancellation still
        // surfaces as cancellation (the catch below tells the two apart).
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_options.Deadline);
        var ct = deadline.Token;
        try
        {
            var redirects = 0;
            while (true)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                using var response = await _http.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, ct)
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

                using var source = await response.Content.ReadAsStreamAsync(ct)
                    .ConfigureAwait(false);
                using var destination = new MemoryStream();
                var buffer = new byte[81920];
                var total = 0;
                while (true)
                {
                    var read = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read == 0) break;
                    total += read;
                    if (total > _options.MaxResponseBytes) return null;
                    await destination.WriteAsync(buffer.AsMemory(0, read), ct)
                        .ConfigureAwait(false);
                }

                if (total == 0) return null;
                var bytes = destination.ToArray();
                if (_cache is not null)
                    await _cache.StoreAsync(requested, bytes).ConfigureAwait(false);
                return bytes;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null; // The deadline or the client's timeout: a missing icon is cosmetic.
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
        if (_ownsCache) _cache?.Dispose();
    }

    private static bool IsRedirect(HttpStatusCode statusCode) => statusCode is
        HttpStatusCode.MovedPermanently or
        HttpStatusCode.Found or
        HttpStatusCode.SeeOther or
        HttpStatusCode.TemporaryRedirect or
        HttpStatusCode.PermanentRedirect;
}
