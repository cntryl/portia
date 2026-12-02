namespace Cntryl.Portia.Testing;

/// <summary>Limits the number of active test environments across all provider pools.</summary>
/// <remarks>Hold one permit for the entire test, including worker shutdown and resource reset.</remarks>
public sealed class TestSuiteBudget : IAsyncDisposable
{
    readonly object _gate = new();
    readonly SemaphoreSlim _available;
    readonly CancellationTokenSource _shutdown = new();
    readonly Dictionary<long, string> _holders = [];
    readonly TaskCompletionSource _quiescent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    long _nextId;
    int _waiters;
    bool _stopping;
    Task? _disposal;

    /// <summary>Creates a suite budget with the specified number of concurrent tests.</summary>
    /// <param name="capacity">The maximum number of active test environments.</param>
    public TestSuiteBudget(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _available = new SemaphoreSlim(capacity, capacity);
    }

    /// <summary>Waits for a suite-wide test permit.</summary>
    /// <param name="holder">A diagnostic name for the test holding the permit.</param>
    /// <param name="timeout">The maximum time to wait for a permit.</param>
    /// <param name="ct">Cancels the wait.</param>
    /// <returns>A permit returned exactly once when disposed.</returns>
    public async ValueTask<IAsyncDisposable> AcquireAsync(string holder, TimeSpan timeout, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(holder);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            _waiters++;
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
            bool acquired;

            try
            {
                acquired = await _available.WaitAsync(timeout, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && _shutdown.IsCancellationRequested)
            {
                throw new ObjectDisposedException(nameof(TestSuiteBudget));
            }

            lock (_gate)
            {
                if (_stopping)
                {
                    if (acquired)
                        _available.Release();

                    throw new ObjectDisposedException(nameof(TestSuiteBudget));
                }

                if (!acquired)
                    throw new TimeoutException($"Test '{holder}' timed out waiting for the suite budget. Current holders: {string.Join(", ", _holders.Values)}.");

                var id = ++_nextId;
                _holders.Add(id, holder);
                return new Lease(this, id);
            }
        }
        finally
        {
            lock (_gate)
            {
                _waiters--;
                SignalQuiescence();
            }
        }
    }

    void Return(long id)
    {
        lock (_gate)
        {
            if (_holders.Remove(id))
                _available.Release();

            SignalQuiescence();
        }
    }

    void SignalQuiescence()
    {
        if (_stopping && _waiters == 0 && _holders.Count == 0)
            _quiescent.TrySetResult();
    }

    /// <summary>Stops new permits and waits for active tests to return theirs.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposal is null)
            {
                _stopping = true;
                SignalQuiescence();
                _disposal = DisposeCoreAsync();
            }

            return new ValueTask(_disposal);
        }
    }

    async Task DisposeCoreAsync()
    {
        await Task.Yield();
        _shutdown.Cancel();
        await _quiescent.Task.ConfigureAwait(false);
        _shutdown.Dispose();
        _available.Dispose();
    }

    sealed class Lease(TestSuiteBudget owner, long id) : IAsyncDisposable
    {
        int _returned;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _returned, 1) == 0)
                owner.Return(id);

            return ValueTask.CompletedTask;
        }
    }
}
