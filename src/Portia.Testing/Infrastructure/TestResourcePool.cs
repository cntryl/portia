using System.Threading.Channels;

namespace Cntryl.Portia.Testing;

/// <summary>Shares a bounded set of isolated resources between concurrent tests.</summary>
/// <remarks>Stop all work using a resource before returning its lease. A failed reset faults the
/// whole pool, so no subsequent test can observe potentially contaminated state. Dispose the pool
/// after every lease has been returned; disposal waits for outstanding leases.</remarks>
/// <typeparam name="T">The type of resource owned by the pool.</typeparam>
public sealed class TestResourcePool<T> : IAsyncDisposable where T : class
{
    readonly object _gate = new();
    readonly T[] _resources;
    readonly Channel<T> _available = Channel.CreateUnbounded<T>();
    readonly Func<T, CancellationToken, ValueTask> _reset;
    readonly Func<T, ValueTask> _dispose;
    readonly TaskCompletionSource _quiescent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int _readers;
    int _leases;
    bool _stopping;
    Exception? _failure;
    Task? _disposal;

    /// <summary>Creates a pool that owns the supplied resources.</summary>
    /// <param name="resources">Distinct, fully initialized resources; at least one is required.</param>
    /// <param name="reset">Restores a returned resource before it can be rented again.</param>
    /// <param name="dispose">Disposes each owned resource after all leases have returned.</param>
    public TestResourcePool(IEnumerable<T> resources, Func<T, CancellationToken, ValueTask> reset, Func<T, ValueTask> dispose)
    {
        ArgumentNullException.ThrowIfNull(resources);
        ArgumentNullException.ThrowIfNull(reset);
        ArgumentNullException.ThrowIfNull(dispose);
        _resources = resources.ToArray();

        if (_resources.Length == 0 || _resources.Any(static resource => resource is null)
                                   || _resources.Distinct(ReferenceEqualityComparer.Instance).Count() != _resources.Length)
            throw new ArgumentException("Resources must be non-null, distinct instances and cannot be empty.", nameof(resources));

        _reset = reset;
        _dispose = dispose;

        foreach (var resource in _resources)
            _ = _available.Writer.TryWrite(resource);
    }

    /// <summary>Waits for an exclusive resource lease.</summary>
    /// <param name="ct">Cancels the wait without taking ownership.</param>
    /// <returns>An exclusive lease; dispose it when the test and its workers have stopped.</returns>
    public async ValueTask<TestResourceLease<T>> RentAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            ThrowIfUnavailable();
            _readers++;
        }

        try
        {
            T resource;

            try
            {
                resource = await _available.Reader.ReadAsync(ct).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                lock (_gate)
                    ThrowIfUnavailable();
                throw;
            }

            lock (_gate)
            {
                ThrowIfUnavailable();
                _leases++;
                return new TestResourceLease<T>(resource, ReturnAsync);
            }
        }
        finally
        {
            lock (_gate)
            {
                _readers--;
                SignalQuiescence();
            }
        }
    }

    async Task ReturnAsync(T resource)
    {
        // Do not invoke application reset code while the lease's disposal lock is held.
        await Task.Yield();

        try
        {
            bool reset;
            lock (_gate)
                reset = !_stopping && _failure is null;

            if (reset)
                await _reset(resource, CancellationToken.None).ConfigureAwait(false);

            lock (_gate)
            {
                if (!_stopping && _failure is null)
                    _ = _available.Writer.TryWrite(resource);
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _failure ??= ex;
                _available.Writer.TryComplete(ex);
            }
            throw;
        }
        finally
        {
            lock (_gate)
            {
                _leases--;
                SignalQuiescence();
            }
        }
    }

    void ThrowIfUnavailable()
    {
        ObjectDisposedException.ThrowIf(_stopping, this);

        if (_failure is not null)
            throw new InvalidOperationException("The test resource pool is unusable because a resource reset failed.", _failure);
    }

    void SignalQuiescence()
    {
        if (_stopping && _readers == 0 && _leases == 0)
            _quiescent.TrySetResult();
    }

    /// <summary>Stops new leases, waits for active leases, and disposes every resource.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposal is null)
            {
                _stopping = true;
                _available.Writer.TryComplete();
                SignalQuiescence();
                _disposal = DisposeResourcesAsync();
            }

            return new ValueTask(_disposal);
        }
    }

    async Task DisposeResourcesAsync()
    {
        await Task.Yield();
        await _quiescent.Task.ConfigureAwait(false);
        List<Exception>? errors = null;

        foreach (var resource in _resources)
        {
            try
            {
                await _dispose(resource).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                (errors ??= []).Add(ex);
            }
        }

        if (errors is not null)
            throw new AggregateException("Failed to dispose test resources.", errors);
    }
}

/// <summary>An exclusive resource borrowed from a <see cref="TestResourcePool{T}" />.</summary>
/// <typeparam name="T">The type of resource.</typeparam>
public sealed class TestResourceLease<T> : IAsyncDisposable where T : class
{
    readonly object _gate = new();
    readonly Func<T, Task> _return;
    Task? _disposal;

    internal TestResourceLease(T resource, Func<T, Task> returnResource)
    {
        Resource = resource;
        _return = returnResource;
    }

    /// <summary>Gets the resource while this lease is held.</summary>
    public T Resource { get; }

    /// <summary>Resets and returns the resource to its pool exactly once.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
            return new ValueTask(_disposal ??= _return(Resource));
    }
}
