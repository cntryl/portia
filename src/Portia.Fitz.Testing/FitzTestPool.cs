using System.Runtime.ExceptionServices;
using Cntryl.Fitz;

namespace Cntryl.Portia.Fitz.Testing;

/// <summary>Gives each test a fresh owned broker, client, and realm.</summary>
/// <remarks>The factory must start an independently owned broker and destroy its state on disposal.
/// Stop all application hosts and workers before returning a lease. A broker or client cleanup
/// failure faults the pool so that another test cannot reuse uncertain state.</remarks>
public sealed class FitzTestPool : IAsyncDisposable
{
    readonly FitzBrokerPool _brokers;

    /// <summary>Creates a bounded pool that starts an independently owned broker per lease.</summary>
    /// <param name="capacity">Maximum number of concurrently leased brokers.</param>
    /// <param name="start">Starts a fresh broker and transfers its ownership to the pool.</param>
    public FitzTestPool(int capacity, Func<CancellationToken, ValueTask<FitzTestBroker>> start)
        => _brokers = new FitzBrokerPool(capacity, start);

    /// <summary>Starts a fresh broker and connects a client with a unique realm.</summary>
    /// <param name="ct">Cancels waiting, broker startup, or client connection.</param>
    /// <returns>A lease whose disposal destroys the broker and its state.</returns>
    public async ValueTask<FitzTestLease> RentAsync(CancellationToken ct = default)
    {
        var broker = await _brokers.RentAsync(ct).ConfigureAwait(false);
        FitzClient? client = null;

        try
        {
            client = new FitzClient(broker.Config);
            await client.ConnectWhenReadyAsync(ct: ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return new FitzTestLease(broker, client, "portia-test-" + Guid.NewGuid().ToString("N"));
        }
        catch (Exception original)
        {
            if (client is not null)
            {
                try
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception cleanup)
                {
                    broker.Quarantine(cleanup);
                    original.Data["Portia.ClientCleanupException"] = cleanup;
                }
            }

            try
            {
                await broker.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanup)
            {
                original.Data["Portia.BrokerCleanupException"] = cleanup;
            }

            throw;
        }
    }

    /// <summary>Waits for leases and destroys all owned brokers.</summary>
    public ValueTask DisposeAsync() => _brokers.DisposeAsync();
}

/// <summary>An exclusive test-owned Fitz broker, client, and generated realm.</summary>
public sealed class FitzTestLease : IAsyncDisposable
{
    readonly object _gate = new();
    readonly FitzBrokerLease _broker;
    Task? _disposal;

    internal FitzTestLease(FitzBrokerLease broker, FitzClient client, string realm)
    {
        _broker = broker;
        Client = client;
        Realm = realm;
    }

    /// <summary>Gets the connected client.</summary>
    public FitzClient Client { get; }

    /// <summary>Gets the realm for this test's narrowly scoped routes and subscriptions.</summary>
    public string Realm { get; }

    /// <summary>Closes the client and destroys the broker exactly once.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
            return new ValueTask(_disposal ??= DisposeCoreAsync());
    }

    async Task DisposeCoreAsync()
    {
        await Task.Yield();
        Exception? failure = null;

        try
        {
            await Client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
            _broker.Quarantine(ex);
        }

        try
        {
            await _broker.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception cleanup) when (failure is not null)
        {
            if (!ReferenceEquals(cleanup, failure))
                failure.Data["Portia.BrokerCleanupException"] = cleanup;
        }

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
