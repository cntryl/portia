using System.Runtime.ExceptionServices;
using Cntryl.Fitz;

namespace Cntryl.Portia.Fitz.Testing;

/// <summary>Bounds the number of independently owned Fitz brokers used by concurrent tests.</summary>
/// <remarks>Each lease starts a fresh broker and returning it destroys that broker. A test can use
/// multiple tenant realms and global routes inside its broker, including wildcard workers. The
/// factory owns startup and must clean up a partially started broker if it throws. Stop all hosts
/// and clients before returning the lease. Failure to destroy a broker faults the pool.</remarks>
public sealed class FitzBrokerPool : IAsyncDisposable
{
    readonly Func<CancellationToken, ValueTask<FitzTestBroker>> _start;
    readonly TestResourcePool<Slot> _pool;

    /// <summary>Creates a pool that starts a test-owned broker for each lease.</summary>
    /// <param name="capacity">Maximum number of brokers leased at once.</param>
    /// <param name="start">Starts a fresh, isolated broker and transfers its ownership to the pool.</param>
    public FitzBrokerPool(int capacity, Func<CancellationToken, ValueTask<FitzTestBroker>> start)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentNullException.ThrowIfNull(start);
        _start = start;
        var slots = new Slot[capacity];

        for (var i = 0; i < slots.Length; i++)
            slots[i] = new Slot();

        _pool = new TestResourcePool<Slot>(slots, static (slot, _) => slot.ClearAsync(), static slot => slot.ClearAsync());
    }

    /// <summary>Starts and leases a fresh broker.</summary>
    /// <param name="ct">Cancels waiting or broker startup.</param>
    /// <returns>An exclusive broker lease.</returns>
    public async ValueTask<FitzBrokerLease> RentAsync(CancellationToken ct = default)
    {
        var lease = await _pool.RentAsync(ct).ConfigureAwait(false);

        try
        {
            var broker = await _start(ct).ConfigureAwait(false)
                         ?? throw new InvalidOperationException("The broker factory returned null.");
            lease.Resource.Broker = broker;
            ct.ThrowIfCancellationRequested();
            return new FitzBrokerLease(lease, broker.Config);
        }
        catch (Exception original)
        {
            try
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanup)
            {
                original.Data["Portia.CleanupException"] = cleanup;
            }

            throw;
        }
    }

    /// <summary>Waits for all active broker leases to finish.</summary>
    public ValueTask DisposeAsync() => _pool.DisposeAsync();

    internal sealed class Slot
    {
        internal FitzTestBroker? Broker { get; set; }
        internal Exception? Failure { get; set; }

        internal async ValueTask ClearAsync()
        {
            var broker = Broker;
            var failure = Failure;
            Broker = null;
            Failure = null;

            if (broker is not null)
            {
                try
                {
                    await broker.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception cleanup) when (failure is not null)
                {
                    failure.Data["Portia.CleanupException"] = cleanup;
                }
            }

            if (failure is not null)
                ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}

/// <summary>A freshly started, test-owned broker and the callback that destroys it.</summary>
public sealed class FitzTestBroker : IAsyncDisposable
{
    readonly Func<ValueTask> _stop;
    readonly object _gate = new();
    Task? _disposal;

    /// <summary>Transfers ownership of a broker to the fixture.</summary>
    /// <param name="config">The client configuration for this broker.</param>
    /// <param name="stop">Destroys this broker and its test-owned state.</param>
    public FitzTestBroker(ClientConfig config, Func<ValueTask> stop)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(stop);
        Config = config;
        _stop = stop;
    }

    /// <summary>Gets the configuration shared by hosts and clients within the test.</summary>
    public ClientConfig Config { get; }

    /// <summary>Destroys the broker exactly once.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
            return new ValueTask(_disposal ??= StopAsync());
    }

    async Task StopAsync()
    {
        await Task.Yield();
        await _stop().ConfigureAwait(false);
    }
}

/// <summary>Exclusive ownership of one broker for a test.</summary>
public sealed class FitzBrokerLease : IAsyncDisposable
{
    readonly TestResourceLease<FitzBrokerPool.Slot> _lease;

    internal FitzBrokerLease(TestResourceLease<FitzBrokerPool.Slot> lease, ClientConfig config)
    {
        _lease = lease;
        Config = config;
    }

    /// <summary>Gets the configuration shared by this test's hosts and clients.</summary>
    public ClientConfig Config { get; }

    internal void Quarantine(Exception failure) => _lease.Resource.Failure ??= failure;

    /// <summary>Destroys the broker and returns the concurrency slot.</summary>
    public ValueTask DisposeAsync() => _lease.DisposeAsync();
}
