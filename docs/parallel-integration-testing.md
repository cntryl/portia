# Parallel integration tests with xUnit v3

The `Cntryl.Portia.Xunit` package provides a managed xUnit v3 assembly fixture. Derive from
`PortiaXunitFixture` and call the same application composition used by your host:

```csharp
using Cntryl.Portia.Testing.Xunit;
using Microsoft.Extensions.Hosting;
using Xunit;

[assembly: AssemblyFixture(typeof(ApplicationServices))]

public sealed class ApplicationServices : PortiaXunitFixture
{
    protected override int Capacity => 4;

    protected override void ConfigureHost(IHostBuilder builder, ManagedTestEndpoints endpoints) =>
        builder.ConfigureServices(services =>
            MyApplication.Configure(services, endpoints.CassieConnectionString, endpoints.FitzEndpoint));
}

public sealed class AccountTests(ApplicationServices fixture)
{
    [Fact]
    public async Task SavesAnAccount()
    {
        // Arrange
        await using var test = await fixture.CreateTestAsync(nameof(SavesAnAccount),
            TestContext.Current.CancellationToken);

        // Act
        var result = await ExerciseApplicationAsync(test.Services);

        // Assert
        Assert.True(result);
    }
}
```

`MyApplication.Configure` and `ExerciseApplicationAsync` are application code. The fixture
prestarts `Capacity` pairs, each with a memory-backed Cassie server and a separate Fitz broker.
It waits for both protocols, validates and starts the application host, and exposes the scoped services and named
endpoints. Returning a test stops its host and destroys both services before replacing the pair.
Container ports are bound to loopback on the Docker host; the default images are pinned by digest.
Override `Timeout`, `CassieImage`, and `FitzImage` when the test environment requires different
settings. This managed profile uses fresh whole servers; it does not implement automatic schema-level
reuse.

For recovery tests, override `PersistentCassie` to return `true` and call
`test.ServiceControl!.RestartAsync(ManagedTestEndpoints.Cassie, cancellationToken)` or the equivalent
with `ManagedTestEndpoints.Fitz`. The fixture retains each container's writable storage during a
controlled restart and keeps the exposed endpoints stable. Active connections are interrupted and
must reconnect. Memory-backed Cassie intentionally loses its data on restart. A controlled restart
does not simulate power loss, and a service-control handle becomes invalid when its test returns.

## Low-level resource pools

`Cntryl.Portia.Cassie.Testing` and `Cntryl.Portia.Fitz.Testing` give each test an
exclusive, async-disposable lease. Reference the packages in the test project, start
a dedicated Cassie service, supply a factory for independently owned Fitz brokers,
and register an xUnit v3 assembly fixture. An assembly fixture is shared by
concurrent test classes; it does not itself serialize them. Set the pool capacities
from measurements on your own CI machines and services.

`PortiaTestFixture` provides runner-neutral host and permit ownership when an application already
has an environment factory. The factory supplies an unstarted host and a release callback in a
`PortiaTestEnvironment`; it remains responsible for cleaning up a partially provisioned environment
if the factory itself fails. `CreateTestAsync` starts the host and returns a scoped service provider.
Disposing the context disposes the scope, stops and disposes the host, releases the infrastructure,
and returns the suite permit, in that order. A failed cleanup retains the permit and quarantines the
environment. A startup timeout reports the stalled stage and retains the permit until the late startup,
cancellation callbacks, and cleanup have completed. `ShutdownAsync` reports the holders if a test has
not returned its permit. `PortiaXunitFixture` still destroys every idle service pair
when shutdown times out; only the stuck test keeps its pair. The factory still supplies service provisioning and isolation.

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
        // Create every application table, checkpoint table, and graph before tests begin.
        // ResetAsync must remove every kind of state a test can leave behind.
        Fitz = new FitzTestPool(capacity: 8, start: TestBroker.StartAsync);
        try
        {
            Cassie = await CassieTestPool.CreateAsync(connectionString, capacity: 8,
                initialize: ApplicationTestSchema.CreateAsync,
                reset: ApplicationTestSchema.ResetAsync,
                invalidateServer: TestCassieServer.DestroyAsync,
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

`TestBroker.StartAsync`, `TestCassieServer.DestroyAsync`, `ApplicationTestSchema`, and
`ExerciseApplicationAsync` are application code.
The broker factory returns a `FitzTestBroker` that owns a fresh broker and destroys
all its state on disposal; it must clean up a partial startup on failure. The schema
initializer receives a `CassieTestDatabase` and cancellation token; the reset callback
receives a `CassieDataSource` and cancellation token. During pool initialization, create
the application's normal service provider with `database.SchemaCoordinator` registered
as a singleton and call `InitializeCassieSchemasAsync`. Register that same coordinator in
every test host for the leased database, so those hosts use the verified initialization
without issuing DDL again. The connection string, checkpoint table, explicit schema contract
identities, callback delegates, and dependency declarations must match between providers;
the coordinator rejects a different plan rather than silently skipping it. Contract identities
must cover all configuration that affects schema creation.
Initialize all schema objects once and reset all mutable state before reuse; Portia
cannot infer the application's tables, checkpoints, graph state, or reset order. A
reset failure faults the pool and fails waiting tests instead of reusing dirty data.
The pool creates and drops only its generated schemas. Disposal destroys idle resources at
once and waits for outstanding leases before destroying theirs, so return every lease even
when test setup fails.
If a connection fails during schema creation and the outcome is unknown, the pool
invokes `invalidateServer` to destroy the dedicated test server and all its state.
It never drops a schema whose ownership cannot be established. If invalidation fails,
the exception reports that the server must not be reused. Initialize pools before
starting tests or workers, so invalidation cannot destroy a server in active use. The
same callback must stop all server users before destruction if later pool teardown
cannot confirm cleanup.
Finish test-owned connections, transactions, application hosts, and workers before
returning a lease. The cancellation token bounds acquisition; cleanup runs without
the test's canceled token so it can finish. Give your cleanup callbacks their own
appropriate timeouts.

Cassie schema DDL can interfere with concurrent work on the same server. Initialize
all slots before starting tests, avoid schema changes while tests run, and dedicate
the server to the run. A schema search path isolates unqualified objects; it is not
a security boundary against explicitly qualified names. Tests that require different
schemas can use separate pools created during fixture initialization.

Each Fitz lease starts an independently owned broker, connects a client, and generates
a fresh realm. Returning the lease closes the client and destroys the broker and all
its state, including queues and schedules. A cleanup error faults the pool so another
test cannot use uncertain state. Scope workers and subscriptions to the leased realm
for narrow tests; use the broker lease below when multiple tenants or global routes
are needed. Never point cleanup at a production service.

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
