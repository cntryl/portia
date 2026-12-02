using Cntryl.Fitz;
using Cntryl.Fitz.Domains.Kv;
using Cntryl.Fitz.Domains.Stream;

namespace Cntryl.Portia.Fitz.Testing;

/// <summary>Bounds parallel tests and gives each lease a fresh Fitz client and realm.</summary>
/// <remarks>Use a test-owned broker. Scope every route and subscription to the lease's realm;
/// wildcard workers and broker-wide state require a dedicated broker. Stop all workers and other
/// clients before returning the lease. Cleanup removes stream and KV data only; applications own
/// cleanup of other Fitz domains. A cleanup failure faults the pool and is not retried.</remarks>
public sealed class FitzTestPool : IAsyncDisposable
{
    readonly ClientConfig _config;
    readonly TestResourcePool<Slot> _pool;

    /// <summary>Creates a bounded pool using a caller-provided broker configuration.</summary>
    /// <param name="config">Configuration for a test-owned broker.</param>
    /// <param name="capacity">Maximum number of concurrently leased clients.</param>
    public FitzTestPool(ClientConfig config, int capacity)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _config = config;
        var slots = new Slot[capacity];

        for (var i = 0; i < slots.Length; i++)
            slots[i] = new Slot();

        _pool = new TestResourcePool<Slot>(slots, static (slot, _) => slot.ClearAsync(), static slot => slot.ClearAsync());
    }

    /// <summary>Opens a new isolated client after a slot becomes available.</summary>
    /// <param name="ct">Cancels waiting or connecting.</param>
    /// <returns>A lease with a unique realm and connected client.</returns>
    public async ValueTask<FitzTestLease> RentAsync(CancellationToken ct = default)
    {
        var lease = await _pool.RentAsync(ct).ConfigureAwait(false);
        FitzClient? client = null;

        try
        {
            client = new FitzClient(_config);
            await client.ConnectWhenReadyAsync(ct: ct).ConfigureAwait(false);
            var realm = "portia-test-" + Guid.NewGuid().ToString("N");
            lease.Resource.Client = client;
            lease.Resource.Realm = realm;
            return new FitzTestLease(lease, client, realm);
        }
        catch
        {
            try
            {
                if (client is not null)
                    await client.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    /// <summary>Waits for leases and closes all remaining clients.</summary>
    public ValueTask DisposeAsync() => _pool.DisposeAsync();

    internal sealed class Slot
    {
        internal FitzClient? Client { get; set; }
        internal string? Realm { get; set; }

        internal async ValueTask ClearAsync()
        {
            var client = Client;
            var realm = Realm;
            Client = null;
            Realm = null;

            if (client is null || realm is null)
                return;

            var errors = new System.Collections.Generic.List<Exception>();

            try
            {
                await client.Stream.DropAsync("stream://" + realm + "/*", StreamCommitMode.Sync).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }

            try
            {
                await client.Kv.DropAsync("kv://" + realm + "/*", KvDurability.Sync).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }

            try
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }

            if (errors.Count > 0)
                throw new AggregateException("Failed to clean up the Fitz test realm; the outcome may be unknown.", errors);
        }
    }
}

/// <summary>An exclusive Fitz test client and its generated realm.</summary>
public sealed class FitzTestLease : IAsyncDisposable
{
    readonly TestResourceLease<FitzTestPool.Slot> _lease;

    internal FitzTestLease(TestResourceLease<FitzTestPool.Slot> lease, FitzClient client, string realm)
    {
        _lease = lease;
        Client = client;
        Realm = realm;
    }

    /// <summary>Gets the connected client.</summary>
    public FitzClient Client { get; }

    /// <summary>Gets the realm that must scope this test's routes and subscriptions.</summary>
    public string Realm { get; }

    /// <summary>Deletes stream and KV data for this realm and returns the slot.</summary>
    public ValueTask DisposeAsync() => _lease.DisposeAsync();
}
