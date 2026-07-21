using System.IO.Pipes;
using System.Security.Principal;

namespace AchievementTracker.Core.Services;

/// <summary>
/// Elects one process as the per-user owner and lets later processes request
/// that the owner's window be activated. The mutex is used as a named lifetime
/// handle rather than a thread-affine lock.
/// </summary>
public sealed class SingleInstanceCoordinator : IDisposable
{
    private readonly Mutex _mutex;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _cts = new();
    private Task? _listener;
    private int _disposed;

    public SingleInstanceCoordinator(string mutexName, string pipeName)
    {
        _mutex = new Mutex(false, mutexName, out var createdNew);
        _pipeName = pipeName;
        IsPrimary = createdNew;
    }

    public bool IsPrimary { get; }

    public event Action? ActivationRequested;

    public static SingleInstanceCoordinator ForCurrentWindowsUser(string productName)
    {
        var sid = WindowsIdentity.GetCurrent().User?.Value
                  ?? throw new InvalidOperationException("The current Windows user SID is unavailable.");
        var safeProduct = new string(productName.Where(char.IsLetterOrDigit).ToArray());
        var suffix = $"{safeProduct}-{sid}";
        return new SingleInstanceCoordinator($"Local\\{suffix}", suffix);
    }

    public void StartListening()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!IsPrimary)
            throw new InvalidOperationException("Only the primary instance can listen for activation.");
        _listener ??= Task.Run(() => ListenAsync(_cts.Token));
    }

    public async Task<bool> SignalPrimaryAsync(
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        if (IsPrimary) return false;
        var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(3));

        while (DateTimeOffset.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var client = new NamedPipeClientStream(
                    ".", _pipeName, PipeDirection.Out, PipeOptions.Asynchronous);
                await client.ConnectAsync(250, cancellationToken).ConfigureAwait(false);
                await client.WriteAsync(new byte[] { 1 }, cancellationToken).ConfigureAwait(false);
                await client.FlushAsync(cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException)
            {
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException)
            {
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }
        return false;
    }

    private async Task ListenAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // `await using var x = …` cannot be configured directly; the discard form
                // attaches ConfigureAwait(false) to the same scope-end disposal.
                var server = new NamedPipeServerStream(
                    _pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await using var _ = server.ConfigureAwait(false);
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                var signal = new byte[1];
                if (await server.ReadAsync(signal, ct).ConfigureAwait(false) > 0)
                    ActivationRequested?.Invoke();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (IOException) when (!ct.IsCancellationRequested)
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        _mutex.Dispose();
        _cts.Dispose();
    }
}
