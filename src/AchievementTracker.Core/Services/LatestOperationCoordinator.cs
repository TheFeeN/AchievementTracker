namespace AchievementTracker.Core.Services;

/// <summary>
/// Owns one cancellable operation. Starting a newer operation cancels the old
/// one, and leases expose whether they still own UI status/busy state.
/// </summary>
public sealed class LatestOperationCoordinator
{
    private readonly object _gate = new();
    private CancellationTokenSource? _current;
    private long _generation;

    public Lease Begin()
    {
        CancellationTokenSource? previous;
        CancellationTokenSource current;
        long generation;
        lock (_gate)
        {
            previous = _current;
            current = new CancellationTokenSource();
            _current = current;
            generation = ++_generation;
        }
        previous?.Cancel();
        return new Lease(this, current, generation);
    }

    public void CancelCurrent()
    {
        CancellationTokenSource? current;
        lock (_gate)
        {
            current = _current;
            _current = null;
            _generation++;
        }
        current?.Cancel();
    }

    private bool Owns(CancellationTokenSource source, long generation)
    {
        lock (_gate)
            return generation == _generation && ReferenceEquals(source, _current);
    }

    private void Complete(CancellationTokenSource source, long generation)
    {
        lock (_gate)
        {
            if (generation == _generation && ReferenceEquals(source, _current))
                _current = null;
        }
        source.Dispose();
    }

    public sealed class Lease : IDisposable
    {
        private readonly LatestOperationCoordinator _owner;
        private CancellationTokenSource? _source;
        private readonly long _generation;

        internal Lease(LatestOperationCoordinator owner, CancellationTokenSource source, long generation)
        {
            _owner = owner;
            _source = source;
            _generation = generation;
        }

        public CancellationToken Token =>
            _source?.Token ?? throw new ObjectDisposedException(nameof(Lease));

        public bool IsCurrent => _source is { } source && _owner.Owns(source, _generation);

        public void Dispose()
        {
            var source = Interlocked.Exchange(ref _source, null);
            if (source is not null) _owner.Complete(source, _generation);
        }
    }
}
