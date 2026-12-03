# Integration tests with xUnit v3

Portia's xUnit v3 fixtures run tests against real Cassie and Fitz, in parallel, without reset code:

| Fixture | Package | Each test gets | Use for |
|---|---|---|---|
| `CassieXunitFixture` | `Cntryl.Portia.Testing.Xunit` | Its own database on a shared Cassie server, in milliseconds | Repositories, queries, projection SQL, graphs |
| `PortiaXunitFixture<TProgram>` | `Cntryl.Portia.Testing.Xunit` | Your real application, started from its `Program`, against its own Cassie server and Fitz broker | Workers, processors, end-to-end flows |
| `PortiaWebXunitFixture<TProgram>` | `Cntryl.Portia.Testing.Xunit.AspNetCore` | The same, served on TestServer, with an `HttpClient` that can act as any user | HTTP routes, authorization |

All three need Docker; images are pinned by digest and ports bind to loopback only. For logic that
needs no infrastructure, use the in-memory scenarios in [Testing applications](testing.md).

## Database tests

```csharp
using Cntryl.Portia.Testing;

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
runs every `AddCassieSchema` callback along with Portia's checkpoint setup. No host or workers run.
`ConnectionString` gives direct access. Disposing the database drops it.

A database costs about 30 ms, including a small schema, and one server starts per test assembly in
about two seconds. Override `Timeout` (default 2 minutes) or `CassieImage` if needed.

## Application tests

The fixture starts your application's real entry point, the way `WebApplicationFactory` does, so
tests exercise the same composition, configuration, and workers as production:

```csharp
[assembly: AssemblyFixture(typeof(ShopApp))]

public sealed class ShopApp : PortiaWebXunitFixture<Program>
{
    protected override IReadOnlyDictionary<string, string> GetSettings(ManagedTestEndpoints endpoints) =>
        new Dictionary<string, string>
        {
            ["ConnectionStrings:Cassie"] = endpoints.CassieConnectionString,
            ["Fitz:Endpoint"] = endpoints.FitzEndpoint.ToString()
        };
}

public sealed class OrderTests(ShopApp shop)
{
    [Fact]
    public async Task ShouldListPlacedOrderGivenCustomer()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var test = await shop.CreateTestAsync(ct);
        using var http = test.CreateClient(Customer);

        // Act
        using var placed = await http.PostAsJsonAsync("/orders", new PlaceOrder(OrderId), ct);
        await test.WaitForProcessorsAsync(ct: ct);

        // Assert
        var orders = await http.GetFromJsonAsync<OrderSummary[]>("/orders", ct);
        Assert.Single(orders!);
    }
}
```

`GetSettings` maps the test's endpoints onto the configuration keys your application already reads.
They are passed as command-line arguments, so `Program` must pass `args` to its builder, as the
templates do. The test project references the application project, and `Program` must be visible to
it: add `public partial class Program;` or `InternalsVisibleTo`. Use the application's `Program`,
not the test project's own; the fixture rejects a type from the test assembly.

Each test's application:

- runs in the `Development` environment, binds a free loopback port, and validates its service
  provider on build;
- writes its logs to the test's xUnit output;
- is stopped through its normal shutdown when the test disposes it, after which both services are
  destroyed and replaced in the background.

The test exposes:

| Member | Use |
|---|---|
| `Services` | The application's services, in a scope for this test |
| `Endpoints` | `CassieConnectionString` and `FitzEndpoint` for direct access |
| `WaitForProcessorsAsync(tenants)` | Waits until global workloads, and the listed tenants' workloads, have processed every event committed so far |
| `RestartCassieAsync()`, `RestartFitzAsync()` | Restart a service at the same endpoint |
| `CreateClient(user)` | Web fixture only: an `HttpClient` for TestServer |

`WaitForProcessorsAsync` waits for checkpoints, not for business outcomes that a reactor resolves
later; assert those directly.

### Acting as a user

`CreateClient(user)` authenticates every request as `user` through whichever scheme the endpoint
asks for, including policies that name your application's own schemes, so authorization policies run
unchanged and no tokens are minted. A principal whose identity has no authentication type is treated
as signed in. `CreateClient()` sends anonymous requests that your real schemes handle, so you can
assert 401 and 403 responses.

### Replacing services

Override `ConfigureHost` to change the host after your application's own composition, for example
to replace an external dependency:

```csharp
protected override void ConfigureHost(IHostBuilder builder) =>
    builder.ConfigureServices(services => services.AddSingleton<IPaymentGateway, FakePaymentGateway>());
```

Use `PortiaXunitFixture<TProgram>` instead of the web fixture for worker-only applications, or to
keep ASP.NET Core out of the test project.

### Settings

| Property | Default |
|---|---|
| `Capacity` | Half the processor count, from 1 to 4 concurrent tests |
| `Timeout` | 2 minutes for startup and shutdown |
| `PersistentCassie` | `false`: Cassie keeps data in memory and loses it on restart. Set `true` for recovery tests |
| `CassieImage`, `FitzImage` | Public images pinned by digest |
