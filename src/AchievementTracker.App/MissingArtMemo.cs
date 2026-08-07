using System.Diagnostics.CodeAnalysis;

namespace AchievementTracker.App;

/// <summary>
/// Session-scoped negative memo of art URLs known to have yielded nothing while a
/// stand-in then loaded (0.52.7, owner-reported: a brand-new Steam title's 33-row
/// pane took about a minute, every locked row paying a grey-icon 404 round trip
/// before its colour fallback, and the recap card re-spent its two dead store URLs
/// on every render). A URL is skipped when it has already missed this session, or
/// when enough distinct siblings in its scope — the URL's directory, which for
/// Steam art is <c>…/apps/{appid}/</c>, so one scope is one game with no
/// platform-specific parsing — have missed. Callers only consult it for a URL that
/// has a stand-in to fall to, so a skip can cost art quality but never art.
/// Nothing is persisted: Steam generates the missing variants within hours, and a
/// restart retries everything. UI-free for the deterministic checks.
/// </summary>
public sealed class MissingArtMemo(int scopeMissesToSkip = 2, int capacity = 1024)
{
    private readonly object _gate = new();
    private readonly HashSet<string> _missedUrls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _distinctMissesByScope = new(StringComparer.Ordinal);

    /// <summary>
    /// The URL's directory (through its final slash), or null for a URL with no
    /// path segment to group by.
    /// </summary>
    [SuppressMessage("Design", "CA1055", Justification =
        "Scopes are dictionary keys derived from untrusted service URL strings, not addresses anything requests.")]
    public static string? Scope(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        var lastSlash = url.LastIndexOf('/');
        if (schemeEnd < 0 || lastSlash <= schemeEnd + 2) return null;
        return url[..(lastSlash + 1)];
    }

    /// <summary>
    /// Records a URL that yielded nothing. Call ONLY once a stand-in has actually
    /// loaded: a failed URL beside a failed stand-in is what a network outage looks
    /// like, and memoising an outage would skip real art for the rest of the session.
    /// </summary>
    [SuppressMessage("Design", "CA1054", Justification =
        "The memo keys on the same untrusted service URL strings its callers pass to SafeImageDownloader.")]
    public void RecordMiss(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        lock (_gate)
        {
            if (_missedUrls.Count >= capacity || !_missedUrls.Add(url)) return;
            if (Scope(url) is { } scope)
                _distinctMissesByScope[scope] =
                    _distinctMissesByScope.GetValueOrDefault(scope) + 1;
        }
    }

    /// <summary>
    /// True when this exact URL already missed this session, or when its scope has
    /// accumulated enough distinct misses that its siblings are presumed missing too.
    /// </summary>
    [SuppressMessage("Design", "CA1054", Justification =
        "The memo keys on the same untrusted service URL strings its callers pass to SafeImageDownloader.")]
    public bool ShouldSkip(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        lock (_gate)
        {
            if (_missedUrls.Contains(url)) return true;
            return Scope(url) is { } scope
                && _distinctMissesByScope.GetValueOrDefault(scope) >= scopeMissesToSkip;
        }
    }

    /// <summary>
    /// Walks an ordered art chain: each non-empty rung is tried in turn, a rung the
    /// memo knows is missing is skipped — except the LAST candidate, which is always
    /// tried, so a stale memo can never blank the surface outright — and the rungs
    /// that missed are recorded only once a later rung actually loaded.
    /// </summary>
    public async Task<T?> WalkAsync<T>(
        IReadOnlyList<string?> urls, Func<string, Task<T?>> load) where T : class
    {
        ArgumentNullException.ThrowIfNull(urls);
        ArgumentNullException.ThrowIfNull(load);
        var candidates = new List<string>();
        foreach (var url in urls)
            if (!string.IsNullOrWhiteSpace(url)) candidates.Add(url);

        T? result = null;
        var missed = new List<string>();
        for (var i = 0; i < candidates.Count; i++)
        {
            var url = candidates[i];
            var last = i == candidates.Count - 1;
            if (!last && ShouldSkip(url)) continue;
            var loaded = await load(url).ConfigureAwait(false);
            if (loaded is null)
            {
                missed.Add(url);
                continue;
            }
            result = loaded;
            break;
        }

        if (result is not null)
            foreach (var url in missed) RecordMiss(url);
        return result;
    }
}
