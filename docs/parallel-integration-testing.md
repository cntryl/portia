# Integration tests with xUnit v3

`Cntryl.Portia.Xunit` runs your real application host against real Cassie and Fitz. Each test gets
its own Cassie server and Fitz broker, so tests run in parallel without sharing state.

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

## Settings

Override these on the fixture when the defaults don't fit:

| Property | Default |
|---|---|
| `Capacity` | Half the processor count, from 1 to 4 concurrent tests |
| `Timeout` | 2 minutes for startup and shutdown |
| `PersistentCassie` | `false`: Cassie keeps data in memory and loses it on restart. Set `true` for recovery tests |
| `CassieImage`, `FitzImage` | Public images pinned by digest |

Docker must be available. Ports bind to loopback only.

## Without Docker

For tests that only need events and projections, use the in-memory scenarios in
[Testing applications](testing.md), or compose the application with `InMemoryEventStore` and run
`RunUntilIdleAsync`.
