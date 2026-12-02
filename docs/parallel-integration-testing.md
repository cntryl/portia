# Parallel integration tests with xUnit v3

`Cntryl.Portia.Cassie.Testing` and `Cntryl.Portia.Fitz.Testing` share a test-owned
service while giving each test an exclusive, async-disposable lease. Reference the
packages in the test project, start dedicated Cassie and Fitz services for the test
run, and register an xUnit v3 assembly fixture. An assembly fixture is shared by
concurrent test classes; it does not itself serialize them. Set the pool capacities
from measurements on your own CI machines and services.

```csharp
using Cntryl.Cassie.Connection;
using Cntryl.Fitz;
using Cntryl.Portia.Cassie.Testing;
using Cntryl.Portia.Fitz.Testing;
using Xunit;

[assembly: AssemblyFixture(typeof(IntegrationServices))]

public sealed class IntegrationServices : IAsyncLifetime
{
    public CassieTestPool Cassie { get; private set; } = null!;
    public FitzTestPool Fitz { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable("TEST_CASSIE_CONNECTION")
            ?? throw new InvalidOperationException("Set TEST_CASSIE_CONNECTION.");
        var endpoint = Environment.GetEnvironmentVariable("TEST_FITZ_ENDPOINT")
            ?? throw new InvalidOperationException("Set TEST_FITZ_ENDPOINT.");

        // Create every application table, checkpoint table, and graph before tests begin.
        // ResetAsync must remove every kind of state a test can leave behind.
        Fitz = new FitzTestPool(new ClientConfig(new Uri(endpoint)), capacity: 8);
        try
        {
            Cassie = await CassieTestPool.CreateAsync(connectionString, capacity: 8,
                initialize: ApplicationTestSchema.CreateAsync,
                reset: ApplicationTestSchema.ResetAsync,
                ct: TestContext.Current.CancellationToken);
        }
        catch
        {
            await Fitz.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (Fitz is not null)
                await Fitz.DisposeAsync();
        }
        finally
        {
            if (Cassie is not null)
                await Cassie.DisposeAsync();
        }
    }
}

public sealed class AccountTests(IntegrationServices services)
{
    [Fact]
    public async Task SavesAnAccount()
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        await using var database = await services.Cassie.RentAsync(deadline.Token);
        await using var broker = await services.Fitz.RentAsync(deadline.Token);
        // Configure the application with database.Resource.DataSource and broker.Client.
        // Scope all stream, KV, and worker selectors to broker.Realm.

        // Act
        var result = await ExerciseApplicationAsync(database.Resource.DataSource,
            broker.Client, broker.Realm, deadline.Token);

        // Assert
        Assert.True(result);
    }
}
```

`ApplicationTestSchema` and `ExerciseApplicationAsync` are application code. The
schema callbacks have the signature `ValueTask (CassieDataSource, CancellationToken)`.
Initialize all schema objects once and reset all mutable state before reuse; Portia
cannot infer the application's tables, checkpoints, graph state, or reset order. A
reset failure faults the pool and fails waiting tests instead of reusing dirty data.
The pool creates and drops only its generated schemas. It waits for outstanding
leases before disposing them, so return every lease even when test setup fails.
If a connection fails during schema creation, the exception names the schema and
reports that its creation outcome may be unknown; inspect the test server before
cleaning it up.
Finish test-owned connections, transactions, application hosts, and workers before
returning a lease. The cancellation token bounds acquisition; cleanup runs without
the test's canceled token so it can finish. Give your cleanup callbacks their own
appropriate timeouts.

Cassie schema DDL can interfere with concurrent work on the same server. Initialize
all slots before starting tests, avoid schema changes while tests run, and dedicate
the server to the run. A schema search path isolates unqualified objects; it is not
a security boundary against explicitly qualified names. Tests that require different
schemas can use separate pools created during fixture initialization.

Each Fitz lease connects a client and generates a fresh realm. Returning the lease
removes stream and KV data in that realm, closes the client, and returns its bounded
slot. A cleanup error may have an unknown outcome: it faults the pool and is not
retried. The fixture does not remove queues, schedules, or other Fitz domains;
applications must clean up their own state there. Realm names do not isolate
broker-wide subscriptions, wildcard selectors, or global resources. Scope workers
and subscriptions to the leased realm, or use a dedicated broker for those tests.
Never point cleanup at a production service.

### Full hosts and multiple tenants

Use `FitzBrokerPool` when a test starts workers that scan global routes or must
exercise more than one tenant. Portia tenant IDs conventionally occupy separate
Fitz realms, and applications can also use fixed global realms. A single generated
realm cannot isolate that topology. Each broker lease below owns a fresh broker, so
all of those realms and global streams belong to one test; the broker is destroyed
on return. The example's factory is application code that starts a dedicated test
container or process and destroys its data on disposal.

```csharp
var pool = new FitzBrokerPool(capacity: 2, async ct =>
{
    var process = await TestBroker.StartAsync(ct);
    // The factory must clean up a partially started process if StartAsync throws.
    return new FitzTestBroker(new ClientConfig(process.Endpoint), process.DisposeAsync);
});

await using (pool)
await using (var broker = await pool.RentAsync(TestContext.Current.CancellationToken))
{
    // Pass broker.Config.Url to each API and worker host in this test.
    // Register two real tenants and exercise their isolation and shared/global workflows.
    // Dispose all hosts before returning the broker lease.
}
```

The factory starts a broker for each lease; this favors complete isolation over
startup speed. Set the capacity to what the machine and its storage can sustain.
The caller must ensure that every factory result owns an independent broker and
that its disposal removes the broker's state. The fixture does not provision Docker
or enforce isolation for a factory that returns a shared broker.

When multiple bounded pools are acquired together, use one consistent acquisition
order across the suite and a cancellation deadline to avoid deadlocks. Do not cache
`TestContext.Current` across xUnit lifecycle methods; get its cancellation token in
the method that needs it. If initialization owns several resources, dispose already
created resources if a later initialization step fails.

For other services, `Cntryl.Portia.Testing.TestResourcePool<T>` provides the same
exclusive-lease, bounded-wait, reset, and shutdown contract for pre-created resources.
