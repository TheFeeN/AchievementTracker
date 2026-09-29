using AchievementTracker.Core.Services;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.Core.Rpcs3;

/// <summary>
/// Notices a trophy earned in RPCS3 (0.55.16). Nothing is polled against a service and nothing
/// is budgeted: this watches one folder on this PC.
/// <para>
/// What the owner's install showed on 21 September 2026, and why this is shaped as it is:
/// <b>only TROPUSR.DAT means an unlock.</b> RPCS3 rewrote the set's PNGs and TROPCONF.SFM five
/// minutes AFTER an unlock, and booting a game touches none of them, so every other file in the
/// folder is noise. A write arrives as a burst of change events while RPCS3 still holds the
/// file, so a set is re-read once, a moment after its last event (<see cref="Settle"/>), and a
/// read that fails is simply tried again on the next event or sweep.
/// </para>
/// <para>
/// File-system events can be missed (a full buffer, a network or removable drive), so a slow
/// sweep compares each set's TROPUSR.DAT write time with the last one seen. That is a directory
/// listing every <see cref="SweepInterval"/>, not a read of any trophy file.
/// </para>
/// </summary>
public sealed class Rpcs3Watcher : IAsyncDisposable
{
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(60);

    private readonly CacheDb _cache;
    private readonly string _profile;
    private readonly string _installFolder;
    private readonly string _trophyRoot;
    private DateTime _playtimeSeen;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTime> _seenWriteTimes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _pendingGeneration = new(StringComparer.OrdinalIgnoreCase);
    private readonly Rpcs3LogFollower _log;
    private readonly Func<string?> _windowTitle;
    private readonly Dictionary<string, Rpcs3GameLink> _pendingLinks = new(StringComparer.OrdinalIgnoreCase);
    private Rpcs3Presence? _presence;

    /// <summary>
    /// Reads in a row without a game before a running game counts as stopped (code review M19,
    /// approved default: the Xbox and PlayStation rule). The title read is whichever RPCS3 window
    /// is on top, so clicking RPCS3's own main window mid-game gave one title with no game in it,
    /// and that single read ended the session: a split session, a provisional recap mid-game and
    /// a second "now playing" toast. A switch straight to ANOTHER game still counts at once.
    /// </summary>
    internal const int ReadsWithoutGameToStop = 2;

    private int _readsWithoutGame;

    // Reads of trophy files, one at a time, and every one of them known to DisposeAsync
    // (27 September 2026, found chasing the RPCS3 check's flake). A read takes the file as it is
    // at that moment and then SAVES it ("the files are the truth": it overwrites). Two reads could
    // overlap (the file watcher and the sweep, or the check's own trigger), and a disposed watcher's
    // read could still be running when its replacement had started. Either way an OLDER read could
    // commit after a newer one: the trophy went back to unearned, and the next read announced it
    // AGAIN; or an old read marked it earned first, and the real one then announced nothing.
    private readonly SemaphoreSlim _readGate = new(1, 1);
    private readonly HashSet<Task> _reads = [];

    /// <summary>
    /// The one read of one set: parse the files, save, report what is newly earned. A seam so a
    /// check can make a read slow on purpose; production never replaces it.
    /// </summary>
    internal Func<CacheDb, string, string, IReadOnlyList<Rpcs3NewUnlock>?> ReadOne { get; set; } = Rpcs3LibrarySync.RunOne;

    private FileSystemWatcher? _files;
    private Task? _sweep;
    private Task? _presenceLoop;

    /// <summary>How often RPCS3's window title and the tail of its log are looked at. Local and cheap.</summary>
    public static readonly TimeSpan PresenceInterval = TimeSpan.FromSeconds(5);

    /// <summary>Newly earned trophies in one set. Raised on a worker thread.</summary>
    public event Action<IReadOnlyList<Rpcs3NewUnlock>>? TrophiesEarned;

    /// <summary>A set was re-read and stored (its folder name), whether or not anything was new.</summary>
    public event Action<string>? SetStored;

    /// <summary>A trophy set was tied to its game and the cache now says so.</summary>
    public event Action<Rpcs3GameLink>? GameLinked;

    /// <summary>The running game changed; null = RPCS3 is closed or idle.</summary>
    public event Action<Rpcs3Presence?>? PresenceChanged;

    /// <summary>RPCS3's play record moved and the cache now carries it: hours and last played (0.55.19).</summary>
    public event Action? PlaytimeUpdated;

    /// <param name="delay">Seam for checks; production waits for real.</param>
    /// <param name="windowTitle">Seam for checks; production reads the rpcs3 process's main window title.</param>
    public Rpcs3Watcher(
        CacheDb cache, string installFolder, string profile,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<string?>? windowTitle = null)
    {
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _profile = profile;
        _installFolder = installFolder;
        _trophyRoot = Rpcs3Install.TrophyRoot(installFolder, profile);
        _delay = delay ?? Task.Delay;
        _log = new Rpcs3LogFollower(installFolder);
        _windowTitle = windowTitle ?? ReadRpcs3WindowTitle;
    }

    /// <summary>
    /// The rpcs3 process's main window title, or null when it is not running. Reads a title and
    /// nothing else: no handle is kept, nothing is injected, and RPCS3 is never started or closed.
    /// </summary>
    private static string? ReadRpcs3WindowTitle()
    {
        try
        {
            foreach (var process in System.Diagnostics.Process.GetProcessesByName("rpcs3"))
            {
                using (process)
                {
                    if (!string.IsNullOrWhiteSpace(process.MainWindowTitle)) return process.MainWindowTitle;
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
        return null;
    }

    /// <summary>
    /// One look at RPCS3: who is playing, and any game links its log has completed since the last
    /// look. A link for a set the cache has not stored yet is KEPT and retried, because the log
    /// line is only ever read once and the set's folder can appear a moment after it.
    /// </summary>
    internal void PollPresenceOnce()
    {
        if (_stop.IsCancellationRequested) return;
        try
        {
            foreach (var link in _log.ReadNewLinks())
                lock (_gate) _pendingLinks[link.NpCommId] = link;
            ApplyPendingLinks();

            var presence = Rpcs3LogLinkParser.ParseWindowTitle(_windowTitle());
            bool changed;
            Rpcs3Presence? previous;
            lock (_gate)
            {
                if (presence is null && _presence is not null
                    && ++_readsWithoutGame < ReadsWithoutGameToStop)
                {
                    return; // not yet: one read without the game is not a stop
                }
                _readsWithoutGame = 0;
                previous = _presence;
                changed = presence != _presence;
                _presence = presence;
            }
            if (!changed) return;
            PresenceChanged?.Invoke(presence);
            // A game just stopped (or gave way to another): RPCS3 writes its play record at that
            // moment, so it is read once the write has settled. The sweep is the safety net.
            if (previous is not null) SchedulePlaytimeRead();
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            DiagnosticLog.Current.WriteException("RPCS3", "Watcher.Presence", ex, severity: "Warning");
        }
    }

    private void ApplyPendingLinks()
    {
        List<Rpcs3GameLink> pending;
        lock (_gate) pending = [.. _pendingLinks.Values];
        if (pending.Count == 0) return;
        var known = _cache.GetRpcs3Games(_profile).ToDictionary(g => g.NpCommId, StringComparer.OrdinalIgnoreCase);
        var landed = false;
        foreach (var link in pending)
        {
            if (!known.TryGetValue(link.NpCommId, out var game)) continue; // not stored yet: keep it
            lock (_gate) _pendingLinks.Remove(link.NpCommId);
            if (game.Serial == link.Serial && game.GameName == link.GameName) continue;
            if (!_cache.LinkRpcs3Game(_profile, link.NpCommId, link.Serial, link.GameName)) continue;
            landed = true;
            GameLinked?.Invoke(link);
        }
        // A row that has just learned its serial can take the hours RPCS3 already has for it.
        if (landed) ApplyPlaytime();
    }

    private void SchedulePlaytimeRead()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await _delay(Settle, _stop.Token).ConfigureAwait(false);
                ApplyPlaytime();
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    /// <summary>
    /// Reads RPCS3's play record and stores it; announces only when a row actually moved. The
    /// write time is remembered so the sweep can tell a fresh write from one already taken.
    /// </summary>
    private void ApplyPlaytime()
    {
        if (_stop.IsCancellationRequested) return;
        try
        {
            var written = Rpcs3Playtime.WriteTimeUtc(_installFolder);
            if (Rpcs3Playtime.Read(_installFolder) is not { } records) return;
            lock (_gate) _playtimeSeen = written;
            if (_cache.ApplyRpcs3Playtime(_profile, records.Values) > 0) PlaytimeUpdated?.Invoke();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or Microsoft.Data.Sqlite.SqliteException)
        {
            DiagnosticLog.Current.WriteException("RPCS3", "Watcher.Playtime", ex, severity: "Warning");
        }
    }

    private readonly TaskCompletionSource _primed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Completes once the presence loop has taken its first look (or the watcher stopped).
    /// For the checks: their own <see cref="PollPresenceOnce"/> calls race that first look
    /// otherwise, and a change the loop's thread saw first is POSTED to the tab rather than
    /// handled in line, so a count taken straight after the check's own poll can read zero.
    /// </summary>
    internal Task PresencePrimed => _primed.Task;

    private async Task PresenceLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                PollPresenceOnce();
                _primed.TrySetResult();
                await _delay(PresenceInterval, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _primed.TrySetResult();
        }
    }

    /// <summary>
    /// Starts watching. The baseline is what the rescan before this read: whatever was already
    /// on disk then was stored by it and must not be announced. Without a baseline, the write
    /// times present NOW stand in. A trophy root that does not exist yet (a fresh RPCS3) is
    /// watched for by the sweep.
    /// </summary>
    /// <param name="baseline">
    /// The write times taken BEFORE that rescan read anything (code review PSR-07, 29 September
    /// 2026): a set RPCS3 wrote while the rescan ran (a trophy earned mid-scan) differs from it
    /// and is read at once, where a baseline taken now marked the write as seen and the trophy
    /// waited, unstored and unannounced, for that set's next write.
    /// </param>
    public void Start(IReadOnlyDictionary<string, DateTime>? baseline = null)
    {
        foreach (var (folder, written) in baseline ?? SnapshotWriteTimes(_trophyRoot).ToDictionary())
            _seenWriteTimes[folder] = written;
        // The rescan that runs before this already took the play record as it stands.
        _playtimeSeen = Rpcs3Playtime.WriteTimeUtc(_installFolder);
        TryAttachFileWatcher();
        if (baseline is not null) ScheduleChangedSets();
        _sweep = Task.Run(SweepLoopAsync);
        // Looks first, then waits: the log may already hold links from a game played before the
        // app started, and they are worth having at once.
        _presenceLoop = Task.Run(PresenceLoopAsync);
    }

    private void TryAttachFileWatcher()
    {
        if (_files is not null || !Directory.Exists(_trophyRoot)) return;
        try
        {
            var files = new FileSystemWatcher(_trophyRoot, Rpcs3TrophyReader.UserFileName)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            };
            files.Changed += (_, e) => OnUserFileEvent(e.FullPath);
            files.Created += (_, e) => OnUserFileEvent(e.FullPath);
            files.Renamed += (_, e) => OnUserFileEvent(e.FullPath);
            files.Error += (_, e) => DiagnosticLog.Current.WriteException(
                "RPCS3", "Watcher.FileEvents", e.GetException(), severity: "Warning");
            files.EnableRaisingEvents = true;
            _files = files;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // The sweep still covers everything; events are only the fast path.
            DiagnosticLog.Current.WriteException("RPCS3", "Watcher.Attach", ex, severity: "Warning");
        }
    }

    private void OnUserFileEvent(string userFilePath)
    {
        if (Path.GetDirectoryName(userFilePath) is { } setFolder) Schedule(setFolder);
    }

    /// <summary>
    /// One settled re-read per burst: every event restarts the set's wait, and only the last
    /// one's wait reads. Internal so a check can stand in for the file system.
    /// </summary>
    internal void Schedule(string setFolder)
    {
        // A file event queued before the watcher was disposed must not start a read after it.
        if (_stop.IsCancellationRequested) return;
        var name = Path.GetFileName(setFolder);
        if (name.Length == 0 || name.StartsWith('_')) return;
        int generation;
        lock (_gate)
        {
            _pendingGeneration.TryGetValue(name, out var current);
            generation = current + 1;
            _pendingGeneration[name] = generation;
        }
        var token = _stop.Token;
        var read = Task.Run(async () =>
        {
            try
            {
                await _delay(Settle, token).ConfigureAwait(false);
                lock (_gate)
                {
                    if (_pendingGeneration.GetValueOrDefault(name) != generation) return;
                    _pendingGeneration.Remove(name);
                }
                ReadSet(setFolder);
            }
            catch (OperationCanceledException)
            {
            }
        });
        lock (_reads) _reads.Add(read);
        _ = read.ContinueWith(done => { lock (_reads) _reads.Remove(done); },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void ReadSet(string setFolder)
    {
        _readGate.Wait();
        try
        {
            ReadSetInOrder(setFolder);
        }
        finally
        {
            _readGate.Release();
        }
    }

    private void ReadSetInOrder(string setFolder)
    {
        // Checked again inside the gate: a read that waited for another may find the watcher gone.
        if (_stop.IsCancellationRequested) return;
        try
        {
            var name = Path.GetFileName(setFolder);
            var userFile = Path.Combine(setFolder, Rpcs3TrophyReader.UserFileName);
            var written = File.Exists(userFile) ? File.GetLastWriteTimeUtc(userFile) : DateTime.MinValue;
            var unlocks = ReadOne(_cache, _profile, setFolder);
            // Null = not readable right now (RPCS3 midway through a write). The write time is
            // deliberately NOT recorded, so the next event or the next sweep tries again.
            if (unlocks is null) return;
            lock (_gate) _seenWriteTimes[name] = written;
            // A link that was waiting for this very set can land now.
            ApplyPendingLinks();
            SetStored?.Invoke(name);
            if (unlocks.Count > 0) TrophiesEarned?.Invoke(unlocks);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or Microsoft.Data.Sqlite.SqliteException)
        {
            DiagnosticLog.Current.WriteException("RPCS3", "Watcher.ReadSet", ex, severity: "Warning");
        }
    }

    private async Task SweepLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await _delay(SweepInterval, _stop.Token).ConfigureAwait(false);
                SweepOnce();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>The safety net, once: any set whose TROPUSR.DAT moved since it was last seen is scheduled.</summary>
    internal void SweepOnce()
    {
        TryAttachFileWatcher();
        ScheduleChangedSets();
        // The play record too: a stop the presence poll missed is caught here within a minute.
        bool playtimeMoved;
        lock (_gate) playtimeMoved = Rpcs3Playtime.WriteTimeUtc(_installFolder) != _playtimeSeen;
        if (playtimeMoved) ApplyPlaytime();
    }

    /// <summary>Every set whose TROPUSR.DAT moved since it was last seen is scheduled for a read.</summary>
    private void ScheduleChangedSets()
    {
        foreach (var (folder, written) in SnapshotWriteTimes(_trophyRoot))
        {
            bool changed;
            lock (_gate) changed = !_seenWriteTimes.TryGetValue(folder, out var seen) || seen != written;
            if (changed) Schedule(Path.Combine(_trophyRoot, folder));
        }
    }

    /// <summary>
    /// The baseline for <see cref="Start"/>: each set's TROPUSR.DAT write time, taken before the
    /// rescan reads anything (PSR-07). Empty for an unreadable or missing folder.
    /// </summary>
    public static IReadOnlyDictionary<string, DateTime> WriteTimes(string installFolder, string profile) =>
        SnapshotWriteTimes(Rpcs3Install.TrophyRoot(installFolder, profile))
            .ToDictionary(t => t.Folder, t => t.Written, StringComparer.OrdinalIgnoreCase);

    private static List<(string Folder, DateTime Written)> SnapshotWriteTimes(string trophyRoot)
    {
        var found = new List<(string, DateTime)>();
        try
        {
            if (!Directory.Exists(trophyRoot)) return found;
            foreach (var setFolder in Directory.EnumerateDirectories(trophyRoot))
            {
                var name = Path.GetFileName(setFolder);
                if (name.StartsWith('_')) continue;
                var userFile = Path.Combine(setFolder, Rpcs3TrophyReader.UserFileName);
                if (File.Exists(userFile)) found.Add((name, File.GetLastWriteTimeUtc(userFile)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unplugged drive: nothing to report, and nothing is retired by not looking.
        }
        return found;
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_files is { } files)
        {
            files.EnableRaisingEvents = false;
            files.Dispose();
            _files = null;
        }
        foreach (var loop in (Task?[])[_sweep, _presenceLoop])
        {
            if (loop is null) continue;
            try { await loop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        // Every read this watcher started ends before it is gone: one already saving finishes,
        // one not yet started sees the stop and does nothing, so nothing of ours lands after the
        // replacement watcher's rescan.
        Task[] reads;
        lock (_reads) reads = [.. _reads];
        await Task.WhenAll(reads).ConfigureAwait(false);
        _stop.Dispose();
    }
}
