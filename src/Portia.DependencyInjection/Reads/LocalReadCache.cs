using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

/// <summary>Shares concurrent reads by key and optionally retains immutable results within one host.</summary>
/// <remarks>Use keys that include every input affecting visibility, tenant, generation, and the returned value.</remarks>
public sealed class LocalReadCache<TKey, TValue> where TKey : notnull
{
    readonly string _name;
    readonly LocalReadCacheOptions _options;
    readonly IServiceScopeFactory _scopes;
    readonly Func<IServiceProvider, TKey, CancellationToken, ValueTask<TValue?>> _load;
    readonly TimeProvider _clock;
    readonly CancellationToken _stopping;
    readonly Lock _gate = new();
    readonly Dictionary<TKey, TaskCompletionSource<TValue?>> _pending = [];
    readonly Dictionary<TKey, LinkedListNode<Entry>> _retained = [];
    readonly LinkedList<Entry> _order = [];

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
        _stopping = stopping;
    }

    /// <summary>Gets the cached value or loads it using an application scope and this key.</summary>
    /// <param name="key">The complete immutable lookup key.</param>
    /// <param name="ct">Cancels this wait. Shared loads observe the host lifetime.</param>
    /// <returns>The loaded value. Null results stay eligible for a new load.</returns>
    public ValueTask<TValue?> GetAsync(TKey key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ct.ThrowIfCancellationRequested();
        TaskCompletionSource<TValue?>? pending = null;
        TValue? value = default;
        var evicted = false;
        var startsLoad = false;
        var hit = false;

        lock (_gate)
        {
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

            if (!hit && !_pending.TryGetValue(key, out pending) && _pending.Count < _options.PendingLimit)
            {
                pending = new TaskCompletionSource<TValue?>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pending.Add(key, pending);
                startsLoad = true;
            }
        }

        if (evicted)
            Record("eviction");

        if (hit)
        {
            Record("hit");
            return ValueTask.FromResult(value);
        }

        if (pending is null)
        {
            Record("bypass");
            return LoadAsync(key, ct);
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

        return new ValueTask<TValue?>(pending.Task.WaitAsync(ct));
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

            if (failure is null && value is not null && _options.MaximumAge > TimeSpan.Zero && IsCurrent(started))
            {
                if (_order.Count == _options.SizeLimit)
                {
                    Remove(_order.First!);
                    evicted = true;
                }

                _retained.Add(key, _order.AddLast(new Entry(key, value, started)));
            }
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
        ct.ThrowIfCancellationRequested();
        await using var scope = _scopes.CreateAsyncScope();
        var value = await _load(scope.ServiceProvider, key, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return value;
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
