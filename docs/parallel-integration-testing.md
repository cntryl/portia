# Integration tests with xUnit v3

`Cntryl.Portia.Xunit` provides two assembly fixtures:

| Fixture | Each test gets | Use for |
|---|---|---|
| `CassieXunitFixture` | Its own database on a shared Cassie server, in milliseconds | Repositories, queries, projections' SQL, graphs |
| `PortiaXunitFixture` | Its own Cassie server and Fitz broker, with the application host running | End-to-end flows through requests, workers, and processors |

Both need Docker. Ports bind to loopback only.

## Database tests

```csharp
using Cntryl.Portia.Testing.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

[assembly: AssemblyFixture(typeof(ShopDatabase))]

public sealed class ShopDatabase : CassieXunitFixture
{
    protected override void ConfigureServices(IServiceCollection services, string connectionString) =>
        services.AddPortia()
            .AddCassie(connectionString)
            .AddCassieSchema("orders", OrdersSchema.InitializeAsync)
            .Services.AddSingleton<OrderRepository>();
}

public sealed class OrderRepositoryTests(ShopDatabase shop)
{
    [Fact]
    public async Task ShouldFindOrderGivenSavedOrder()
    {
        // Arrange
        await using var database = await shop.CreateDatabaseAsync(TestContext.Current.CancellationToken);
        var orders = database.Services.GetRequiredService<OrderRepository>();
        await orders.SaveAsync(new Order(OrderId), TestContext.Current.CancellationToken);

        // Act
        var found = await orders.FindAsync(OrderId, TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(found);
    }
}
```

`CreateDatabaseAsync` creates an empty database, builds the services you registered against it, and
runs every `AddCassieSchema` callback and Portia's checkpoint table setup. The returned database has:

| Member | Use |
|---|---|
| `Services` | The services registered in `ConfigureServices`; no host or workers run |
| `ConnectionString` | This test's database, for direct access |

Disposing it drops the database. Tests never share data, so they run in parallel and need no reset
code. A database costs about 30 ms, including a small schema; one server starts per test assembly in
about two seconds. Override `Timeout` (default 2 minutes) or `CassieImage` (pinned by digest) on the
fixture if needed.

## End-to-end tests

`PortiaXunitFixture` runs your real application host against a dedicated Cassie server and Fitz
broker per test, so tests run in parallel without sharing state.

```csharp
using Cntryl.Portia.Testing.Xunit;
using Microsoft.Extensions.Hosting;
using Xunit;

[assembly: AssemblyFixture(typeof(ShopServices))]

public sealed class ShopServices : PortiaXunitFixture
{
    protected override void ConfigureHost(IHostBuilder builder, ManagedTestEndpoints endpoints) =>
        builder.ConfigureServices(services =>
            Shop.Configure(services, endpoints.CassieConnectionString, endpoints.FitzEndpoint));
}

public sealed class OrderTests(ShopServices shop)
{
    [Fact]
    public async Task ShouldListPlacedOrderGivenPlaceOrder()
    {
        // Arrange
        await using var test = await shop.CreateTestAsync(TestContext.Current.CancellationToken);
        var bus = test.Services.GetRequiredService<IRequestBus>();

        // Act
        await bus.SendAsync(new PlaceOrder(OrderId), Customer, TestContext.Current.CancellationToken);
        await test.WaitForProcessorsAsync(ct: TestContext.Current.CancellationToken);

        // Assert
        var orders = await bus.SendAsync(new ListOrders(), Customer, TestContext.Current.CancellationToken);
        Assert.Single(orders.Value!);
    }
}
```

`Shop.Configure` is your application's normal composition, and `Customer` is a `ClaimsPrincipal` for the actor. `CreateTestAsync` starts the host,
including its hosted workers and Cassie schema initialization, and returns:

| Member | Use |
|---|---|
| `Services` | The application's scoped services |
| `Endpoints` | `CassieConnectionString` and `FitzEndpoint` for direct access |
| `WaitForProcessorsAsync(tenants)` | Waits until global workloads, and the listed tenants' workloads, have processed every event committed so far |
| `RestartCassieAsync()`, `RestartFitzAsync()` | Restart a service at the same endpoint |

Disposing the test stops the host and destroys both services; a fresh pair replaces them in the
background. `WaitForProcessorsAsync` waits for checkpoints, not for business outcomes that a
reactor resolves later; assert those directly.

### Settings

Override these on the fixture when the defaults don't fit:

| Property | Default |
|---|---|
| `Capacity` | Half the processor count, from 1 to 4 concurrent tests |
| `Timeout` | 2 minutes for startup and shutdown |
| `PersistentCassie` | `false`: Cassie keeps data in memory and loses it on restart. Set `true` for recovery tests |
| `CassieImage`, `FitzImage` | Public images pinned by digest |

## Without Docker

For tests that only need events and projections, use the in-memory scenarios in
[Testing applications](testing.md), or compose the application with `InMemoryEventStore` and run
`RunUntilIdleAsync`.
