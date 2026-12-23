namespace Cntryl.Portia;

/// <summary>A fleet inventory that a test changes directly.</summary>
sealed class MutableMembership(string selector, params string[] initialWorkers) : IFleetMembership, IAsyncDisposable
{
    readonly Observer _observer = new(selector, initialWorkers);

    public Task RunAsync(
        FleetRunOptions options,
        Func<ILeaseInventoryObserver, CancellationToken, Task> callback,
        CancellationToken ct = default
    ) => callback(_observer, ct);

    internal void SetWorkers(params string[] workers) => _observer.SetWorkers(workers);

    /// <summary>Gives a visible worker a new membership lease, as if it restarted between two snapshots.</summary>
    internal void Restart(string worker) => _observer.Restart(selector[..^1] + worker);

    internal void SetReady(bool ready) => _observer.SetReady(ready);

    public ValueTask DisposeAsync() => _observer.DisposeAsync();

    sealed class Observer(string selector, string[] workers) : ILeaseInventoryObserver
    {
        readonly Lock _gate = new();
        IReadOnlyDictionary<string, LeaseListItem> _view = BuildView(selector, workers);
        ulong _restarts = 1;
        int _ready = 1;

        public bool IsReady => Volatile.Read(ref _ready) != 0;

        public IReadOnlyDictionary<string, LeaseListItem> View
        {
            get
            {
                lock (_gate)
                    return _view;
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

        internal void SetReady(bool ready) => Volatile.Write(ref _ready, ready ? 1 : 0);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        static Dictionary<string, LeaseListItem> BuildView(string prefix, IEnumerable<string> values) =>
            values.ToDictionary(worker => prefix[..^1] + worker,
                route => new LeaseListItem(route, "owner", 1, DateTimeOffset.UnixEpoch,
                    TimeSpan.FromSeconds(30), 0), StringComparer.Ordinal);
    }
}
