using System.Security.Cryptography;
using System.Text;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.Core.Services;

/// <summary>Bounds for the invisible on-disk icon cache.</summary>
public sealed record IconDiskCacheOptions(string Directory, long MaxTotalBytes)
{
    /// <summary>
    /// Production defaults: a fixed subfolder of the app data directory (so the check-runner
    /// quarantine covers it automatically) with a 200 MB cap. Resolved at call time because
    /// <see cref="AppPaths.DataDir"/> can be redirected process-wide.
    /// </summary>
    public static IconDiskCacheOptions CreateDefault() => new(
        Path.Combine(AppPaths.DataDir, "icon-cache"), 200L * 1024 * 1024);
}

/// <summary>
/// Invisible disk cache for downloaded service icons. Only bytes that already passed the
/// controlled download path (<see cref="SafeImageDownloader"/> — allow-listed host, revalidated
/// redirects, bounded size) are ever written, keyed by the validated request URI. Entries carry
/// a payload hash so corruption reads as a miss, the total size is capped with oldest-first
/// eviction (a hit refreshes an entry's age), and every failure path degrades to the uncached
/// behavior: a broken cache can cost a re-download, never a wrong or missing image.
/// </summary>
public sealed class IconDiskCache : IDisposable
{
    private const int HashLength = 32; // SHA-256 prefix guarding the payload.

    private readonly IconDiskCacheOptions _options;
    private readonly SemaphoreSlim _sizeGate = new(1, 1);
    private long? _totalBytes;

    public IconDiskCache(IconDiskCacheOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Directory))
            throw new ArgumentException("Directory is required.", nameof(options));
        if (options.MaxTotalBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxTotalBytes must be positive.");
        _options = options;
    }

    /// <summary>
    /// Returns the cached payload for a validated URI, or null on a miss. A file whose payload
    /// no longer matches its stored hash is deleted and treated as a miss. A hit refreshes the
    /// entry's last-write age so frequently shown icons outlive eviction.
    /// </summary>
    public async Task<byte[]?> TryReadAsync(Uri validatedUri, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(validatedUri);
        var path = EntryPath(validatedUri);
        try
        {
            if (!File.Exists(path)) return null;
            var stored = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            if (stored.Length <= HashLength || !HashMatches(stored))
            {
                TryDelete(path);
                return null;
            }

            try
            {
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return stored[HashLength..];
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Persists bytes that passed the controlled download path. Fail-soft: any storage problem
    /// leaves the cache no worse than a miss. The write is temp-file-then-move so a torn write
    /// can never be served, and the size cap is enforced afterwards by evicting the entries
    /// with the oldest last-write times first.
    /// </summary>
    public async Task StoreAsync(Uri validatedUri, byte[] validatedBytes)
    {
        ArgumentNullException.ThrowIfNull(validatedUri);
        ArgumentNullException.ThrowIfNull(validatedBytes);
        if (validatedBytes.Length == 0) return;

        var path = EntryPath(validatedUri);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(_options.Directory);
            var stored = new byte[HashLength + validatedBytes.Length];
            SHA256.HashData(validatedBytes, stored.AsSpan(0, HashLength));
            validatedBytes.CopyTo(stored, HashLength);
            await File.WriteAllBytesAsync(temp, stored).ConfigureAwait(false);

            long replacedLength = 0;
            try
            {
                var existing = new FileInfo(path);
                if (existing.Exists) replacedLength = existing.Length;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            File.Move(temp, path, overwrite: true);
            await AccountAndEvictAsync(stored.Length - replacedLength).ConfigureAwait(false);
        }
        catch (IOException)
        {
            TryDelete(temp);
        }
        catch (UnauthorizedAccessException)
        {
            TryDelete(temp);
        }
    }

    /// <summary>The full path an entry for this URI lives at. Exposed for the deterministic checks.</summary>
    public string EntryPath(Uri validatedUri)
    {
        ArgumentNullException.ThrowIfNull(validatedUri);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(validatedUri.AbsoluteUri));
        return Path.Combine(_options.Directory, Convert.ToHexString(hash) + ".bin");
    }

    public void Dispose() => _sizeGate.Dispose();

    private static bool HashMatches(byte[] stored)
    {
        Span<byte> computed = stackalloc byte[HashLength];
        SHA256.HashData(stored.AsSpan(HashLength), computed);
        return computed.SequenceEqual(stored.AsSpan(0, HashLength));
    }

    private async Task AccountAndEvictAsync(long deltaBytes)
    {
        await _sizeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            _totalBytes = _totalBytes is { } known ? known + deltaBytes : ScanTotalBytes();
            if (_totalBytes <= _options.MaxTotalBytes) return;

            // Recompute from disk before deleting anything so accounting drift
            // (external deletion, failed writes) can only cause a scan, not a bad eviction.
            SweepOrphanedTempFiles();
            var entries = ScanEntries();
            var total = entries.Sum(entry => entry.Length);
            foreach (var entry in entries.OrderBy(entry => entry.LastWriteTimeUtc))
            {
                if (total <= _options.MaxTotalBytes) break;
                try
                {
                    var length = entry.Length; // read before Delete invalidates the FileInfo
                    entry.Delete();
                    total -= length;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            _totalBytes = total;
        }
        finally
        {
            _sizeGate.Release();
        }
    }

    private List<FileInfo> ScanEntries()
    {
        try
        {
            return new DirectoryInfo(_options.Directory)
                .EnumerateFiles("*.bin", SearchOption.TopDirectoryOnly)
                .ToList();
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }

    private long ScanTotalBytes() => ScanEntries().Sum(entry => entry.Length);

    /// <summary>
    /// A crashed write can orphan a temp file that the "*.bin" accounting never sees; sweep
    /// them whenever eviction runs. Deleting a concurrent in-flight write's temp just fails
    /// that store fail-soft, costing one re-download.
    /// </summary>
    private void SweepOrphanedTempFiles()
    {
        try
        {
            foreach (var temp in Directory.EnumerateFiles(
                _options.Directory, "*.tmp", SearchOption.TopDirectoryOnly))
            {
                TryDelete(temp);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
