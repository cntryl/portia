using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

/// <summary>Shares concurrent reads by key and optionally retains immutable results within one host.</summary>
/// <remarks>Use keys that include every input affecting visibility, tenant, generation, and the returned value.</remarks>
public sealed class LocalReadCache<TKey, TValue> : IDisposable, IAsyncDisposable where TKey : notnull
{
    readonly string _name;
    readonly LocalReadCacheOptions _options;
    readonly IServiceScopeFactory _scopes;
    readonly Func<IServiceProvider, TKey, CancellationToken, ValueTask<TValue?>> _load;
    readonly TimeProvider _clock;
    readonly CancellationTokenSource _lifetime;
    readonly CancellationToken _stopping;
    readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly SemaphoreSlim _loadAdmission;
    readonly Lock _gate = new();
    readonly Dictionary<TKey, TaskCompletionSource<TValue?>> _pending = [];
    readonly Dictionary<TKey, LinkedListNode<Entry>> _retained = [];
    readonly LinkedList<Entry> _order = [];
    int _overflowLoads;
    int _sharedWaiters;
    bool _disposed;
    bool _cancellationFinished;

    internal LocalReadCache(
        string name,
        LocalReadCacheOptions options,
        IServiceScopeFactory scopes,
        Func<IServiceProvider, TKey, CancellationToken, ValueTask<TValue?>> load,
        TimeProvider clock,
        CancellationToken stopping
    )
    {
        _name = name;
        _options = options;
        _scopes = scopes;
        _load = load;
        _clock = clock;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        _stopping = _lifetime.Token;
        _loadAdmission = new SemaphoreSlim(options.PendingLimit, options.PendingLimit);
    }

    /// <summary>Gets the cached value or loads it using an application scope and this key.</summary>
    /// <param name="key">The complete immutable lookup key.</param>
    /// <param name="ct">Cancels this wait. Shared loads observe the host lifetime.</param>
    /// <returns>The loaded value. Null results stay eligible for a new load.</returns>
    /// <exception cref="LocalReadCacheCapacityException">Load and waiter capacity is full.</exception>
    public ValueTask<TValue?> GetAsync(TKey key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ct.ThrowIfCancellationRequested();
        TaskCompletionSource<TValue?>? pending = null;
        TValue? value = default;
        var evicted = false;
        var startsLoad = false;
        var hit = false;
        var joinsPending = false;
        var capacityRejected = false;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _stopping.ThrowIfCancellationRequested();

            if (_retained.TryGetValue(key, out var entry))
            {
                if (IsCurrent(entry.Value.Started))
                {
                    value = entry.Value.Value;
                    hit = true;
                }
                else
                {
                    Remove(entry);
                    evicted = true;
                }
            }

            if (!hit)
            {
                if (_pending.TryGetValue(key, out pending))
                {
                    if (_sharedWaiters < _options.PendingLimit)
                    {
                        _sharedWaiters++;
                        joinsPending = true;
                    }
                    else
                    {
                        pending = null;
                        capacityRejected = true;
                    }
                }
                else if (_pending.Count < _options.PendingLimit)
                {
                    pending = new TaskCompletionSource<TValue?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _pending.Add(key, pending);
                    startsLoad = true;
                }
                else if (_overflowLoads < _options.PendingLimit)
                {
                    _overflowLoads++;
                }
                else
                {
                    capacityRejected = true;
                }
            }
        }

        if (evicted)
            Record("eviction");

        if (hit)
        {
            Record("hit");
            return ValueTask.FromResult(value);
        }

        if (capacityRejected)
        {
            Record("capacity-rejected");
            return ValueTask.FromException<TValue?>(new LocalReadCacheCapacityException(_name));
        }

        if (pending is null)
        {
            Record("bypass");
            return LoadBypassAsync(key, ct);
        }

        if (startsLoad)
        {
            Record("miss");
            // The load owns its scope and cannot inherit request-local services or identity from a waiter.
            _ = ThreadPool.UnsafeQueueUserWorkItem(static work => _ = work.Cache.FillAsync(work.Key, work.Pending),
                (Cache: this, Key: key, Pending: pending), preferLocal: false);
        }
        else
        {
            Record("shared-load");
        }

        return new ValueTask<TValue?>(joinsPending
            ? WaitForSharedLoadAsync(pending.Task, ct)
            : pending.Task.WaitAsync(ct));
    }

    async Task FillAsync(TKey key, TaskCompletionSource<TValue?> pending)
    {
        TValue? value = default;
        Exception? failure = null;
        var started = _clock.GetTimestamp();

        try
        {
            value = await LoadAsync(key, _stopping).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failure = error;
        }

        var evicted = false;

        lock (_gate)
        {
            _ = _pending.Remove(key);

            if (!_disposed && failure is null && value is not null && _options.MaximumAge > TimeSpan.Zero && IsCurrent(started))
            {
                if (_order.Count == _options.SizeLimit)
                {
                    Remove(_order.First!);
                    evicted = true;
                }

                _retained.Add(key, _order.AddLast(new Entry(key, value, started)));
            }

            FinishDisposalIfDrained();
        }

        if (evicted)
            Record("eviction");

        switch (failure)
        {
            case null:
                pending.SetResult(value);
                break;
            case OperationCanceledException canceled:
                pending.SetCanceled(canceled.CancellationToken);
                break;
            default:
                pending.SetException(failure);
                _ = pending.Task.Exception; // Every caller may have canceled its wait.
                break;
        }
    }

    async ValueTask<TValue?> LoadAsync(TKey key, CancellationToken ct)
    {
        await _loadAdmission.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            ct.ThrowIfCancellationRequested();
            TValue? value;

            await using (var scope = _scopes.CreateAsyncScope())
                value = await _load(scope.ServiceProvider, key, ct).ConfigureAwait(false);

            // Shutdown can occur during asynchronous disposal of a scoped dependency.
            ct.ThrowIfCancellationRequested();
            return value;
        }
        finally
        {
            _loadAdmission.Release();
        }
    }

    async ValueTask<TValue?> LoadBypassAsync(TKey key, CancellationToken ct)
    {
        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopping);
            return await LoadAsync(key, lifetime.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _overflowLoads--;
                FinishDisposalIfDrained();
            }
        }
    }

    async Task<TValue?> WaitForSharedLoadAsync(Task<TValue?> load, CancellationToken ct)
    {
        try
        {
            return await load.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
                _sharedWaiters--;
        }
    }

    void IDisposable.Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            _retained.Clear();
            _order.Clear();
        }

        // A load can still own a semaphore permit, or be queued on the thread pool. Do not
        // dispose its token or the semaphore until all admitted loads have left their scopes.
        try
        {
            _lifetime.Cancel();
        }
        finally
        {
            lock (_gate)
            {
                _cancellationFinished = true;
                FinishDisposalIfDrained();
            }
        }
    }

    ValueTask IAsyncDisposable.DisposeAsync()
    {
        ((IDisposable)this).Dispose();
        return new ValueTask(_drained.Task);
    }

    // Called under _gate. Each pending key and bypass owns one entry until LoadAsync has returned.
    void FinishDisposalIfDrained()
    {
        if (!_cancellationFinished || _pending.Count != 0 || _overflowLoads != 0)
            return;

        _loadAdmission.Dispose();
        _lifetime.Dispose();
        _drained.SetResult();
    }

    bool IsCurrent(long started) => _clock.GetElapsedTime(started) < _options.MaximumAge;

    void Remove(LinkedListNode<Entry> entry)
    {
        _ = _retained.Remove(entry.Value.Key);
        _order.Remove(entry);
    }

    void Record(string operation)
    {
        try
        {
            PortiaTelemetry.ReadCacheOperation(_name, operation);
        }
        catch (Exception)
        {
            // An observer runs inline. It cannot control a lookup or leave its waiters pending.
        }
    }

    sealed record Entry(TKey Key, TValue Value, long Started);
}
