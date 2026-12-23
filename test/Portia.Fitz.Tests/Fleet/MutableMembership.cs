namespace Cntryl.Portia;

/// <summary>A fleet inventory that a test changes directly. Like the client's, each refresh replaces the view.</summary>
sealed class MutableMembership(string selector, params string[] initialWorkers) : IFleetMembership, IAsyncDisposable
{
    readonly TaskCompletionSource _left = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Observer _observer = new(selector, initialWorkers);

    /// <summary>Completes when the worker first gives up its membership.</summary>
    internal Task Left => _left.Task;

    public async Task RunAsync(
        FleetRunOptions options,
        Func<ILeaseInventoryObserver, CancellationToken, Task> callback,
        CancellationToken ct = default
    )
    {
        try
        {
            await callback(_observer, ct);
        }
        catch when (ct.IsCancellationRequested)
        {
            // The client reports the cancellation, whatever the callback threw.
            throw new OperationCanceledException(ct);
        }
        finally
        {
            _ = _left.TrySetResult();
        }
    }

    internal void SetWorkers(params string[] workers) => _observer.SetWorkers(workers);

    /// <summary>Gives a visible worker a new membership lease, as if it restarted between two snapshots.</summary>
    internal void Restart(string worker) => _observer.Restart(selector[..^1] + worker);

    internal void SetReady(bool ready) => _observer.SetReady(ready);

    /// <summary>Stops or resumes refreshing the inventory while it still reports ready.</summary>
    internal void SetStale(bool stale) => _observer.SetStale(stale);

    public ValueTask DisposeAsync() => _observer.DisposeAsync();

    sealed class Observer(string selector, string[] workers) : ILeaseInventoryObserver
    {
        readonly Lock _gate = new();
        IReadOnlyDictionary<string, LeaseListItem> _view = BuildView(selector, workers);
        ulong _restarts = 1;
        int _ready = 1;
        bool _stale;

        public bool IsReady => Volatile.Read(ref _ready) != 0;

        public IReadOnlyDictionary<string, LeaseListItem> View
        {
            get
            {
                lock (_gate)
                    return _stale ? _view : _view = new Dictionary<string, LeaseListItem>(_view, StringComparer.Ordinal);
            }
        }

        public IAsyncEnumerable<LeaseInventoryUpdate> Updates => throw new NotSupportedException();

        internal void SetWorkers(string[] values)
        {
            lock (_gate)
                _view = BuildView(selector, values);
        }

        internal void Restart(string route)
        {
            lock (_gate)
            {
                _view = new Dictionary<string, LeaseListItem>(_view, StringComparer.Ordinal)
                {
                    [route] = new(route, "owner", ++_restarts, DateTimeOffset.UnixEpoch, TimeSpan.FromSeconds(30), 0)
                };
            }
        }

        internal void SetStale(bool stale)
        {
            lock (_gate)
                _stale = stale;
        }

        internal void SetReady(bool ready) => Volatile.Write(ref _ready, ready ? 1 : 0);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        static Dictionary<string, LeaseListItem> BuildView(string prefix, IEnumerable<string> values) =>
            values.ToDictionary(worker => prefix[..^1] + worker,
                route => new LeaseListItem(route, "owner", 1, DateTimeOffset.UnixEpoch,
                    TimeSpan.FromSeconds(30), 0), StringComparer.Ordinal);
    }
}
