using System.Text.Json;
using AchievementTracker.Core.Models;

namespace AchievementTracker.Core.Psn;

/// <summary>
/// Manages Sony's OAuth flow (verified against the psn-api reference library,
/// 12 July 2026): the user's NPSSO cookie is exchanged for an access code via
/// a 302 redirect, then for JWT tokens using the PlayStation mobile app's
/// public client credentials. Access tokens last ~1 h and are refreshed with
/// the refresh token (~2 months); when the whole chain dies the NPSSO itself
/// has expired and the user must paste a fresh one (roughly every 2 months).
/// Tokens live in memory only — the NPSSO is the only persisted secret.
/// </summary>
public sealed class PsnAuthenticator : IDisposable
{
    private const string AuthBaseUrl = "https://ca.account.sony.com/api/authz/v3/oauth";
    private const string ClientId = "09515159-7237-4370-9b40-3806e67c0891";
    private const string RedirectUri = "com.scee.psxandroid.scecompcall://redirect";
    private const string Scope = "psn:mobile.v2.core psn:clientapp";
    private const string BasicAuth = "MDk1MTUxNTktNzIzNy00MzcwLTliNDAtMzgwNmU2N2MwODkxOnVjUGprYTV0bnRCMktxc1A=";

    // The authorize endpoint answers with a 302 whose Location carries the
    // code — redirects must NOT be followed automatically.
    private static readonly HttpClient NoRedirectHttp = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        // L-06: revocation checking, matching the image client. A lookup failure surfaces
        // as a transient auth failure; cached trophies remain browsable.
        CheckCertificateRevocationList = true,
    })
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    private readonly string _npsso;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _accessExpires = DateTimeOffset.MinValue;
    private string? _refreshToken;
    private DateTimeOffset _refreshExpires = DateTimeOffset.MinValue;

    /// <summary><paramref name="http"/> is injectable for offline checks; it must not auto-follow redirects.</summary>
    public PsnAuthenticator(string npsso, HttpClient? http = null)
    {
        _npsso = npsso.Trim();
        _http = http ?? NoRedirectHttp;
    }

    /// <summary>Returns a valid access token, refreshing or re-authenticating as needed.</summary>
    public async Task<string> GetAccessTokenAsync(CancellationToken ct = default)
    {
        // Fast path without the lock.
        if (_accessToken is { } token && DateTimeOffset.UtcNow < _accessExpires)
            return token;

        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Disposed mid-flight during reconfigure/shutdown. The owner cancels
            // in-flight work before disposing, so surface it as that cancellation;
            // anything else is a genuine lifetime bug and must stay visible.
            ct.ThrowIfCancellationRequested();
            throw;
        }
        try
        {
            if (_accessToken is { } fresh && DateTimeOffset.UtcNow < _accessExpires)
                return fresh;

            if (_refreshToken is not null && DateTimeOffset.UtcNow < _refreshExpires)
            {
                try
                {
                    await ExchangeTokenAsync(new Dictionary<string, string>
                    {
                        ["refresh_token"] = _refreshToken,
                        ["grant_type"] = "refresh_token",
                        ["token_format"] = "jwt",
                        ["scope"] = Scope,
                    }, ct).ConfigureAwait(false);
                    return _accessToken!;
                }
                catch (PsnApiException)
                {
                    // Refresh chain broken — fall through to a full NPSSO exchange.
                }
            }

            var code = await ExchangeNpssoForCodeAsync(ct).ConfigureAwait(false);
            await ExchangeTokenAsync(new Dictionary<string, string>
            {
                ["code"] = code,
                ["redirect_uri"] = RedirectUri,
                ["grant_type"] = "authorization_code",
                ["token_format"] = "jwt",
            }, ct).ConfigureAwait(false);
            return _accessToken!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the cached access token so the next call re-authenticates.</summary>
    public void InvalidateAccessToken() => _accessExpires = DateTimeOffset.MinValue;

    public void Dispose() => _gate.Dispose();

    private async Task<string> ExchangeNpssoForCodeAsync(CancellationToken ct)
    {
        var url = $"{AuthBaseUrl}/authorize" +
                  "?access_type=offline" +
                  $"&client_id={ClientId}" +
                  $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
                  "&response_type=code" +
                  $"&scope={Uri.EscapeDataString(Scope)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"npsso={_npsso}");

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new PsnApiException(
                "The PlayStation sign-in request timed out.", kind: ApiFailureKind.Timeout, inner: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new PsnApiException(
                "Could not reach PlayStation's sign-in service. Check your internet connection.",
                kind: ApiFailureKind.TransientNetwork, inner: ex);
        }

        using (response)
        {
            var location = response.Headers.Location?.ToString()
                           ?? (response.Headers.TryGetValues("Location", out var values) ? values.FirstOrDefault() : null);
            if (location is null || !location.Contains("code=", StringComparison.Ordinal))
            {
                throw new PsnApiException(PsnApiException.ExpiredNpssoMessage, unauthorized: true);
            }

            // Location: com.scee.psxandroid.scecompcall://redirect?code=v3.XXXX&cipher=...
            var query = location[(location.IndexOf('?') + 1)..];
            foreach (var pair in query.Split('&'))
            {
                var separator = pair.IndexOf('=');
                if (separator > 0 && pair[..separator] == "code")
                    return Uri.UnescapeDataString(pair[(separator + 1)..]);
            }
            throw new PsnApiException(PsnApiException.ExpiredNpssoMessage, unauthorized: true);
        }
    }

    private async Task ExchangeTokenAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{AuthBaseUrl}/token")
        {
            Content = new FormUrlEncodedContent(form),
        };
        request.Headers.Add("Authorization", $"Basic {BasicAuth}");

        HttpResponseMessage response;
        string body;
        try
        {
            response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new PsnApiException(
                "The PlayStation token request timed out.", kind: ApiFailureKind.Timeout, inner: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new PsnApiException(
                "Could not reach PlayStation's token service. Check your internet connection.",
                kind: ApiFailureKind.TransientNetwork, inner: ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var unauthorized = response.StatusCode is System.Net.HttpStatusCode.BadRequest
                    or System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden;
                throw new PsnApiException(
                    unauthorized
                        ? PsnApiException.ExpiredNpssoMessage
                        : $"PlayStation token exchange failed ({(int)response.StatusCode}).",
                    unauthorized: unauthorized);
            }

            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                _accessToken = root.GetProperty("access_token").GetString();
                var expiresIn = root.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3600;
                _accessExpires = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, expiresIn - 60));
                if (root.TryGetProperty("refresh_token", out var refresh))
                {
                    _refreshToken = refresh.GetString();
                    var refreshIn = root.TryGetProperty("refresh_token_expires_in", out var rexp)
                        ? rexp.GetInt32()
                        : 60 * 60 * 24 * 30;
                    _refreshExpires = DateTimeOffset.UtcNow.AddSeconds(Math.Max(3600, refreshIn - 3600));
                }
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                throw new PsnApiException(
                    "PlayStation returned a token response the app couldn't parse.",
                    kind: ApiFailureKind.MalformedResponse, inner: ex);
            }
        }
    }
}
