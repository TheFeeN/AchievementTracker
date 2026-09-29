using System.Globalization;
using System.Text;
using System.Text.Json;
using AchievementTracker.Core.Models;
using AchievementTracker.Core.Services;

namespace AchievementTracker.Core.XboxLive;

/// <summary>
/// Manages the Xbox Live user-auth chain the RTA WebSocket needs (verified live by the
/// 25 July 2026 read-only probe — docs/RTA-RESEARCH.md, Probe results): a login.live.com
/// device-code sign-in with the Xbox App's public client id yields MSA access + refresh
/// tokens; the access token exchanges for an Xbox user token; that exchanges for an XSTS
/// token (RelyingParty http://xboxlive.com, sandbox RETAIL); requests present
/// "XBL3.0 x=&lt;uhs&gt;;&lt;xsts&gt;". The refresh token is the ONLY persisted secret
/// (DPAPI via SettingsStore — the NPSSO precedent); access/user/XSTS tokens are
/// memory-only and re-mint on demand. This is a separate identity path from OpenXBL:
/// the xbl.io API key and its request budget are untouched.
/// </summary>
public sealed class XboxLiveAuth : IDisposable
{
    /// <summary>The Xbox App's public MSA client id — a public-client flow; no secret exists.</summary>
    private const string ClientId = "000000004c12ae6f";
    private const string Scope = "service::user.auth.xboxlive.com::MBI_SSL";
    private const string DeviceCodeUrl = "https://login.live.com/oauth20_connect.srf";
    private const string TokenUrl = "https://login.live.com/oauth20_token.srf";
    private const string UserAuthUrl = "https://user.auth.xboxlive.com/user/authenticate";
    private const string XstsAuthUrl = "https://xsts.auth.xboxlive.com/xsts/authorize";
    private const string DefaultVerificationUri = "https://www.microsoft.com/link";

    // L-02/L-06 conventions: version-derived User-Agent, certificate revocation checking.
    private static readonly HttpClient DefaultHttp = CreateDefaultHttp();

    // Internal (code review XBX-12, 29 September 2026): the contract-6 group client sends the
    // same XSTS header to Microsoft and builds its default client here, so both get revocation
    // checking, no cookies and the app's User-Agent (Phase 3 L-02/L-06).
    internal static HttpClient CreateDefaultHttp()
    {
        var http = new HttpClient(new HttpClientHandler
        {
            UseCookies = false,
            CheckCertificateRevocationList = true,
        })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(AppUserAgent.Value);
        return http;
    }

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string? _expectedXuid;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    private string? _refreshToken;
    private string? _accessToken;
    private DateTimeOffset _accessExpires = DateTimeOffset.MinValue;
    private string? _userToken;
    private DateTimeOffset _userExpires = DateTimeOffset.MinValue;
    private string? _authHeader;
    private DateTimeOffset _authExpires = DateTimeOffset.MinValue;

    /// <summary>
    /// <paramref name="refreshToken"/> is the persisted DPAPI secret from a previous
    /// connect (null = not connected yet; run the device-code flow). When
    /// <paramref name="expectedXuid"/> is set, every XSTS mint refuses a signed-in
    /// account whose XUID differs (wrong-Microsoft-account guard). <paramref name="http"/>
    /// is injectable for offline checks; <paramref name="utcNow"/>/<paramref name="delay"/>
    /// are the M-13 scheduling seams (production defaults are real time).
    /// </summary>
    public XboxLiveAuth(string? refreshToken = null, string? expectedXuid = null,
        HttpClient? http = null,
        Func<DateTimeOffset>? utcNow = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _refreshToken = string.IsNullOrWhiteSpace(refreshToken) ? null : refreshToken.Trim();
        _expectedXuid = string.IsNullOrWhiteSpace(expectedXuid) ? null : expectedXuid.Trim();
        _http = http ?? DefaultHttp;
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
        _delay = delay ?? (static (duration, ct) => Task.Delay(duration, ct));
    }

    /// <summary>
    /// Raised whenever Microsoft returns a refresh token that differs from the current
    /// one (initial connect and every silent refresh). The subscriber persists it via
    /// SettingsStore so the newest token is always the saved one. Handlers must not call
    /// back into this instance — the internal gate is held while the event fires.
    /// </summary>
    public event Action<string>? RefreshTokenUpdated;

    /// <summary>XUID of the signed-in account, known after the first successful XSTS mint.</summary>
    public string? Xuid { get; private set; }

    /// <summary>Gamertag of the signed-in account, known after the first successful XSTS mint.</summary>
    public string? Gamertag { get; private set; }

    /// <summary>True once a refresh token exists (persisted or from a completed connect).</summary>
    public bool IsConnected => _refreshToken is not null;

    /// <summary>
    /// Starts a device-code sign-in: returns the code the user enters at the verification
    /// URI. Follow with <see cref="WaitForDeviceCodeAsync"/> to poll for completion.
    /// </summary>
    public async Task<XboxLiveDeviceCodeSession> BeginDeviceCodeAsync(CancellationToken ct = default)
    {
        var body = await PostFormAsync(DeviceCodeUrl, new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["scope"] = Scope,
            ["response_type"] = "device_code",
        }, "device-code start", ct).ConfigureAwait(false);

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var userCode = root.GetProperty("user_code").GetString();
            var deviceCode = root.GetProperty("device_code").GetString();
            if (string.IsNullOrEmpty(userCode) || string.IsNullOrEmpty(deviceCode))
                throw new KeyNotFoundException("empty code");
            var verification = root.TryGetProperty("verification_uri", out var uri)
                ? uri.GetString() ?? DefaultVerificationUri
                : DefaultVerificationUri;
            var interval = root.TryGetProperty("interval", out var i) && i.TryGetInt32(out var seconds)
                ? Math.Clamp(seconds, 1, 60)
                : 5;
            var expiresIn = root.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var life)
                ? life
                : 900;
            return new XboxLiveDeviceCodeSession(
                userCode, verification, deviceCode, interval, _utcNow().AddSeconds(expiresIn));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new XboxLiveAuthException(
                "Microsoft returned a sign-in response the app couldn't parse.",
                kind: ApiFailureKind.MalformedResponse, inner: ex);
        }
    }

    /// <summary>
    /// Polls until the user finishes the device-code sign-in (or it is declined/expires).
    /// On success the MSA tokens are stored and <see cref="RefreshTokenUpdated"/> fires;
    /// call <see cref="GetAuthHeaderAsync"/> next to mint the chain and learn the identity.
    /// </summary>
    public async Task WaitForDeviceCodeAsync(XboxLiveDeviceCodeSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var interval = TimeSpan.FromSeconds(session.IntervalSeconds);
        while (_utcNow() < session.ExpiresAt)
        {
            ct.ThrowIfCancellationRequested();
            var body = await PostFormAsync(TokenUrl, new Dictionary<string, string>
            {
                ["client_id"] = ClientId,
                ["device_code"] = session.DeviceCode,
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
            }, "device-code poll", ct).ConfigureAwait(false);

            switch (ReadOAuthError(body))
            {
                case null:
                    StoreMsaTokens(body);
                    return;
                case "authorization_pending":
                    await _delay(interval, ct).ConfigureAwait(false);
                    continue;
                case "slow_down":
                    interval += TimeSpan.FromSeconds(5);
                    await _delay(interval, ct).ConfigureAwait(false);
                    continue;
                case "authorization_declined" or "expired_token" or "invalid_grant":
                    throw new XboxLiveAuthException(
                        "The sign-in was declined or the code expired. Start the connect again.",
                        unauthorized: true);
                default:
                    throw new XboxLiveAuthException(
                        "Microsoft rejected the sign-in poll unexpectedly.",
                        kind: ApiFailureKind.Service);
            }
        }

        throw new XboxLiveAuthException(
            "The sign-in code expired before it was entered. Start the connect again.",
            unauthorized: true);
    }

    /// <summary>
    /// Returns a valid "XBL3.0 x=&lt;uhs&gt;;&lt;xsts&gt;" header, minting whatever part of
    /// the chain is missing or expired. Throws <see cref="XboxLiveAuthException"/> with
    /// <c>Unauthorized</c> when only a fresh connect can fix it.
    /// </summary>
    public async Task<string> GetAuthHeaderAsync(CancellationToken ct = default)
    {
        // Fast path without the lock (the PsnAuthenticator idiom).
        if (_authHeader is { } header && _utcNow() < _authExpires)
            return header;

        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Disposed mid-flight during reconfigure/shutdown; surface as the
            // cancellation the owner initiated, else keep the lifetime bug visible.
            ct.ThrowIfCancellationRequested();
            throw;
        }
        try
        {
            if (_authHeader is { } fresh && _utcNow() < _authExpires)
                return fresh;

            if (_accessToken is null || _utcNow() >= _accessExpires)
                await RefreshAccessTokenAsync(ct).ConfigureAwait(false);
            if (_userToken is null || _utcNow() >= _userExpires)
                await MintUserTokenAsync(ct).ConfigureAwait(false);
            await MintXstsAsync(ct).ConfigureAwait(false);
            return _authHeader!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Drops the cached header and intermediate tokens (keeps the refresh token) so the
    /// next call re-mints the chain — the 401-mid-session recovery path.
    /// </summary>
    public void InvalidateAuthHeader()
    {
        _authExpires = DateTimeOffset.MinValue;
        _userExpires = DateTimeOffset.MinValue;
        _accessExpires = DateTimeOffset.MinValue;
    }

    /// <summary>
    /// The lighter 401 recovery for a service call made with a header the socket is also using
    /// (code review XBX-13, 27 September 2026): re-mints the user and XSTS tokens from the
    /// access token already held, and does NOT refresh the MSA access token. A full refresh
    /// rotates the refresh token and writes settings.json, which the achievement-group client's
    /// 401s did on every pane open while the endpoint refused. If the access token itself was
    /// rejected, the user-token mint fails, the (fail-soft) caller reports it, and the access
    /// token's own expiry refreshes it as usual.
    /// </summary>
    public void InvalidateServiceTokens()
    {
        _authExpires = DateTimeOffset.MinValue;
        _userExpires = DateTimeOffset.MinValue;
    }

    public void Dispose() => _gate.Dispose();

    private async Task RefreshAccessTokenAsync(CancellationToken ct)
    {
        if (_refreshToken is null)
            throw new XboxLiveAuthException(XboxLiveAuthException.NotConnectedMessage, unauthorized: true);

        var body = await PostFormAsync(TokenUrl, new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["refresh_token"] = _refreshToken,
            ["grant_type"] = "refresh_token",
            ["scope"] = Scope,
        }, "token refresh", ct).ConfigureAwait(false);

        if (ReadOAuthError(body) is { } error)
        {
            throw error is "invalid_grant" or "unauthorized_client" or "access_denied"
                ? new XboxLiveAuthException(XboxLiveAuthException.ReconnectMessage, unauthorized: true)
                : new XboxLiveAuthException(
                    "Microsoft's token refresh failed unexpectedly.", kind: ApiFailureKind.Service);
        }

        StoreMsaTokens(body);
    }

    private void StoreMsaTokens(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            _accessToken = root.GetProperty("access_token").GetString()
                ?? throw new KeyNotFoundException("access_token");
            var expiresIn = root.TryGetProperty("expires_in", out var exp) && exp.TryGetInt32(out var s)
                ? s
                : 3600;
            _accessExpires = _utcNow().AddSeconds(Math.Max(60, expiresIn - 60));

            if (root.TryGetProperty("refresh_token", out var refresh)
                && refresh.GetString() is { Length: > 0 } newRefresh
                && !string.Equals(newRefresh, _refreshToken, StringComparison.Ordinal))
            {
                // Microsoft rotates refresh tokens; the newest one is the only valid
                // persistence target. The subscriber saves it (DPAPI) immediately.
                _refreshToken = newRefresh;
                RefreshTokenUpdated?.Invoke(newRefresh);
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new XboxLiveAuthException(
                "Microsoft returned a token response the app couldn't parse.",
                kind: ApiFailureKind.MalformedResponse, inner: ex);
        }
    }

    private async Task MintUserTokenAsync(CancellationToken ct)
    {
        // The MBI_SSL scope produces a legacy RPS ticket, presented with the "t=" prefix
        // (probe-verified). Modern AAD tokens would use "d=" — do not "fix" this.
        var payload = JsonSerializer.Serialize(new
        {
            RelyingParty = "http://auth.xboxlive.com",
            TokenType = "JWT",
            Properties = new
            {
                AuthMethod = "RPS",
                SiteName = "user.auth.xboxlive.com",
                RpsTicket = $"t={_accessToken}",
            },
        });
        var body = await PostXblJsonAsync(UserAuthUrl, payload, "user token", ct).ConfigureAwait(false);

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            _userToken = root.GetProperty("Token").GetString()
                ?? throw new KeyNotFoundException("Token");
            _userExpires = ReadNotAfter(root);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new XboxLiveAuthException(
                "Xbox Live returned a user-token response the app couldn't parse.",
                kind: ApiFailureKind.MalformedResponse, inner: ex);
        }
    }

    private async Task MintXstsAsync(CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            RelyingParty = "http://xboxlive.com",
            TokenType = "JWT",
            Properties = new
            {
                SandboxId = "RETAIL",
                UserTokens = new[] { _userToken },
            },
        });
        var body = await PostXblJsonAsync(XstsAuthUrl, payload, "XSTS token", ct).ConfigureAwait(false);

        string token;
        string uhs;
        DateTimeOffset notAfter;
        string? xuid = null;
        string? gamertag = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            token = root.GetProperty("Token").GetString()
                ?? throw new KeyNotFoundException("Token");
            notAfter = ReadNotAfter(root);
            var xui = root.GetProperty("DisplayClaims").GetProperty("xui")[0];
            uhs = xui.GetProperty("uhs").GetString()
                ?? throw new KeyNotFoundException("uhs");
            if (xui.TryGetProperty("xid", out var xid)) xuid = xid.GetString();
            if (xui.TryGetProperty("gtg", out var gtg)) gamertag = gtg.GetString();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException
            or InvalidOperationException or IndexOutOfRangeException)
        {
            throw new XboxLiveAuthException(
                "Xbox Live returned an XSTS response the app couldn't parse.",
                kind: ApiFailureKind.MalformedResponse, inner: ex);
        }

        // Wrong-Microsoft-account guard: refuse to cache a header for a different
        // account than the one this app's Xbox connection tracks.
        if (_expectedXuid is not null && xuid is not null
            && !string.Equals(xuid, _expectedXuid, StringComparison.OrdinalIgnoreCase))
        {
            throw new XboxLiveAuthException(
                XboxLiveAuthException.IdentityMismatchMessage, unauthorized: true);
        }

        Xuid = xuid;
        Gamertag = gamertag;
        _authHeader = $"XBL3.0 x={uhs};{token}";
        _authExpires = notAfter;
    }

    private DateTimeOffset ReadNotAfter(JsonElement root)
    {
        // NotAfter governs the token's real lifetime; a five-minute margin avoids using
        // a token that expires mid-request. Unparseable → a conservative one hour.
        if (root.TryGetProperty("NotAfter", out var notAfter)
            && DateTimeOffset.TryParse(notAfter.GetString(), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var parsed))
        {
            return parsed.AddMinutes(-5);
        }
        return _utcNow().AddHours(1);
    }

    /// <summary>Reads the "error" field of an OAuth error body; null = success shape.</summary>
    private static string? ReadOAuthError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("error", out var error)
                ? error.GetString() ?? "unknown"
                : null;
        }
        catch (JsonException)
        {
            return "unparseable";
        }
    }

    private async Task<string> PostFormAsync(
        string url, Dictionary<string, string> form, string operation, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(form),
        };
        var response = await SendAsync(request, operation, ct).ConfigureAwait(false);
        using (response)
        {
            // OAuth error bodies arrive as 400s — the caller classifies via ReadOAuthError,
            // so only surface non-success statuses that carry no readable body.
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode && string.IsNullOrWhiteSpace(body))
            {
                throw new XboxLiveAuthException(
                    $"Microsoft's sign-in service failed the {operation} request " +
                    $"({(int)response.StatusCode}).", kind: ApiFailureKind.Service);
            }
            return body;
        }
    }

    private async Task<string> PostXblJsonAsync(
        string url, string payload, string operation, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("x-xbl-contract-version", "1");
        var response = await SendAsync(request, operation, ct).ConfigureAwait(false);
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return body;

            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized
                or System.Net.HttpStatusCode.Forbidden)
            {
                throw MapXstsRejection(body, operation);
            }
            throw new XboxLiveAuthException(
                $"Xbox Live failed the {operation} request ({(int)response.StatusCode}).",
                kind: ApiFailureKind.Service);
        }
    }

    /// <summary>
    /// Maps an XSTS/user-token 401 to a user-actionable message when the XErr code is a
    /// known account condition; otherwise classifies as a retryable service failure so a
    /// transient rejection cannot nag the owner to reconnect (a genuinely dead chain
    /// surfaces as Unauthorized from the refresh grant instead).
    /// </summary>
    private static XboxLiveAuthException MapXstsRejection(string body, string operation)
    {
        long xerr = 0;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("XErr", out var code))
                code.TryGetInt64(out xerr);
        }
        catch (JsonException)
        {
            // Fall through to the generic classification.
        }

        return xerr switch
        {
            2148916233 => new XboxLiveAuthException(
                "This Microsoft account has no Xbox profile. Sign in with the account " +
                "that owns the connected gamertag.", unauthorized: true),
            2148916238 => new XboxLiveAuthException(
                "This Microsoft account is a child account that Xbox Live refuses for " +
                "companion sign-in.", unauthorized: true),
            _ => new XboxLiveAuthException(
                $"Xbox Live rejected the {operation} request.", kind: ApiFailureKind.Service),
        };
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, string operation, CancellationToken ct)
    {
        try
        {
            return await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new XboxLiveAuthException(
                $"The Xbox Live {operation} request timed out.",
                kind: ApiFailureKind.Timeout, inner: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new XboxLiveAuthException(
                $"Could not reach the Xbox Live sign-in service for the {operation} " +
                "request. Check your internet connection.",
                kind: ApiFailureKind.TransientNetwork, inner: ex);
        }
    }
}
