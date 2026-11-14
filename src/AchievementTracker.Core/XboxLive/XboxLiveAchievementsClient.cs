using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AchievementTracker.Core.Models;
using AchievementTracker.Core.Xbox;

namespace AchievementTracker.Core.XboxLive;

/// <summary>A per-title source of contract-6 achievement group data.</summary>
public interface IXboxGroupSource
{
    Task<XboxGroupReport> GetGroupsAsync(string xuid, string titleId, CancellationToken ct = default);
}

/// <summary>
/// The app's own call to Microsoft's achievements REST service, authorised by the same XSTS
/// chain the real-time socket uses (<see cref="XboxLiveAuth"/>). It exists because the
/// "Mythic" group data arrives only at <c>x-xbl-contract-version: 6</c>, and the OpenXBL
/// bridge's contract version is not ours to set (docs/XBOX-MYTHIC-RESEARCH.md §2). Verified
/// live on 24 September 2026: the header the socket presents is accepted here at contract 4
/// and 6 for the signed-in account's own XUID. Costs nothing on the OpenXBL budget.
/// </summary>
/// <remarks>
/// Single-title requests only (the Xbox app skips group parsing on multi-title calls). The
/// call is made WITHOUT <c>possibleOnly</c>: that flag returns definitions with every state
/// NotStarted, and player state is what a completion block is about (captured both ways).
/// </remarks>
public sealed class XboxLiveAchievementsClient : IXboxGroupSource
{
    public const string ContractVersion = "6";
    public const int MaxPages = 20;
    private const string Host = "https://achievements.xboxlive.com";
    // XBX-12: the sign-in's hardened client (revocation checking, no cookies, the app's
    // User-Agent); a bare HttpClient here skipped all three while carrying the XSTS header.
    private static readonly HttpClient DefaultHttp = XboxLiveAuth.CreateDefaultHttp();

    private readonly Func<CancellationToken, Task<string>> _authHeader;
    private readonly Action? _invalidateAuth;
    private readonly HttpClient _http;
    private readonly Func<DateTimeOffset> _utcNow;

    /// <param name="authHeader">Mints the <c>XBL3.0 x=</c> header (normally <see cref="XboxLiveAuth.GetAuthHeaderAsync"/>).</param>
    /// <param name="invalidateAuth">Drops the cached header so one 401 re-mints and retries once.</param>
    public XboxLiveAchievementsClient(
        Func<CancellationToken, Task<string>> authHeader,
        Action? invalidateAuth = null,
        HttpClient? http = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        _authHeader = authHeader ?? throw new ArgumentNullException(nameof(authHeader));
        _invalidateAuth = invalidateAuth;
        _http = http ?? DefaultHttp;
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
    }

    public static string RequestUrl(string xuid, string titleId, string? continuationToken = null)
    {
        var url = $"{Host}/users/xuid({xuid})/achievements?titleId={Uri.EscapeDataString(titleId)}&maxItems=500";
        return continuationToken is null
            ? url
            : $"{url}&continuationToken={Uri.EscapeDataString(continuationToken)}";
    }

    /// <summary>
    /// The contract asked when contract 6 answers a title with nothing at all. Probed live on
    /// 14 November 2026 (an Xbox 360 title, 2006 FIFA World Cup, 5 of 5 earned): contract 6
    /// returned no achievements and an empty completion list, contract 5 returned the five
    /// achievements with their groupIds AND the completion block marking the BaseGame group
    /// complete. Contract 6 had answered 360 titles with a completion block from 1 to 5
    /// October; from 17 October it answered every 360 title empty.
    /// </summary>
    public const string Legacy360ContractVersion = "5";

    public async Task<XboxGroupReport> GetGroupsAsync(string xuid, string titleId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(xuid);
        ArgumentException.ThrowIfNullOrWhiteSpace(titleId);

        var report = await GetGroupsAtAsync(xuid, titleId, ContractVersion, ct).ConfigureAwait(false);
        // Only an answer with no achievements and no completion block is re-asked: a modern
        // title, and any title the server describes at contract 6, costs exactly what it did.
        if (report.MembershipByAchievement.Count == 0 && !report.CompletionPresent)
            report = await GetGroupsAtAsync(xuid, titleId, Legacy360ContractVersion, ct).ConfigureAwait(false);
        return report;
    }

    private async Task<XboxGroupReport> GetGroupsAtAsync(
        string xuid, string titleId, string contract, CancellationToken ct)
    {
        var achievements = new List<JsonElement>();
        JsonElement? completion = null;
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);
        string? token = null;
        for (var page = 0; page < MaxPages; page++)
        {
            using var doc = await GetPageAsync(RequestUrl(xuid, titleId, token), contract, ct).ConfigureAwait(false);
            var root = doc.RootElement;
            if (root.TryGetProperty("achievements", out var items) && items.ValueKind == JsonValueKind.Array)
                achievements.AddRange(items.EnumerateArray().Select(static item => item.Clone()));
            if (completion is null && root.TryGetProperty("completion", out var block))
                completion = block.Clone();

            var next = root.TryGetProperty("pagingInfo", out var paging) &&
                       paging.ValueKind == JsonValueKind.Object &&
                       paging.TryGetProperty("continuationToken", out var tokenEl) &&
                       tokenEl.ValueKind == JsonValueKind.String
                ? tokenEl.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(next))
            {
                using var merged = Merge(achievements, completion);
                return XboxAchievementGroupParser.Parse(
                    merged.RootElement, titleId, _utcNow(), XboxGroupReport.SourceXboxLive);
            }
            if (!seenTokens.Add(next))
            {
                throw new XboxApiException(
                    "Xbox Live repeated a continuation token while paging achievement groups.",
                    kind: ApiFailureKind.MalformedResponse);
            }
            token = next;
        }
        throw new XboxApiException(
            $"Xbox Live exceeded the {MaxPages}-page safety limit for achievement groups.",
            kind: ApiFailureKind.MalformedResponse);
    }

    private async Task<JsonDocument> GetPageAsync(string url, string contract, CancellationToken ct)
    {
        var retried = false;
        while (true)
        {
            var header = await _authHeader(ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Authorization", header);
            request.Headers.TryAddWithoutValidation("x-xbl-contract-version", contract);
            request.Headers.TryAddWithoutValidation("Accept-Language", "en-GB, en");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                throw new XboxApiException("Xbox Live could not be reached for achievement groups.",
                    kind: ApiFailureKind.TransientNetwork, inner: ex);
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new XboxApiException("Xbox Live timed out answering an achievement group request.",
                    kind: ApiFailureKind.Timeout, inner: ex);
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized && !retried && _invalidateAuth is not null)
                {
                    // One re-mint: the cached XSTS may simply have expired mid-session.
                    _invalidateAuth();
                    retried = true;
                    continue;
                }
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    throw new XboxApiException(
                        "Xbox Live rejected the real-time sign-in for achievement groups; reconnect it in Settings.",
                        unauthorized: true);
                }
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var retryAfter = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1);
                    throw new XboxApiException("Xbox Live is rate-limiting achievement group requests.",
                        retryAfter: retryAfter, kind: ApiFailureKind.RateLimited);
                }
                if ((int)response.StatusCode >= 500)
                {
                    throw new XboxApiException(
                        $"Xbox Live failed an achievement group request ({(int)response.StatusCode}).",
                        kind: ApiFailureKind.Service);
                }
                if (!response.IsSuccessStatusCode)
                {
                    throw new XboxApiException(
                        $"Xbox Live refused an achievement group request ({(int)response.StatusCode}).",
                        kind: ApiFailureKind.Unsupported);
                }

                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                try
                {
                    return JsonDocument.Parse(body);
                }
                catch (JsonException ex)
                {
                    throw new XboxApiException("Xbox Live returned an unreadable achievement group response.",
                        kind: ApiFailureKind.MalformedResponse, inner: ex);
                }
            }
        }
    }

    /// <summary>One document holding every page's achievements plus the completion block.</summary>
    private static JsonDocument Merge(IReadOnlyList<JsonElement> achievements, JsonElement? completion)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("achievements");
            writer.WriteStartArray();
            foreach (var item in achievements) item.WriteTo(writer);
            writer.WriteEndArray();
            if (completion is { } block)
            {
                writer.WritePropertyName("completion");
                block.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return JsonDocument.Parse(Encoding.UTF8.GetString(stream.ToArray()));
    }
}
