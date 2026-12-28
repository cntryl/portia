# Integration and functional tests with xUnit v3

Choose the packages that match the behavior under test. See the
[testing pyramid](testing.md#the-testing-pyramid) for when to use each fixture.

| Test needs | Package | Fixture |
| --- | --- | --- |
| Application services and in-memory event processing | `Cntryl.Portia.Testing` | `ApplicationFixture` |
| Real API or worker entry points | `Cntryl.Portia.Testing.Xunit` | `PortiaXunitFixture` |
| ASP.NET Core on TestServer | `Cntryl.Portia.Testing.Xunit.AspNetCore` | `PortiaXunitFixture` with `StartWebHostAsync` |
| A dedicated Fitz broker | `Cntryl.Portia.Testing.Fitz` | `FitzTestFixture` |
| A fresh Cassie database or dedicated server | `Cntryl.Portia.Testing.Cassie` | `CassieTestFixture` |

Register only the fixtures your suite uses with xUnit v3
(`[assembly: AssemblyFixture(typeof(PortiaXunitFixture))]`) and inject them into test classes.
You can also construct and dispose the provider fixtures directly in any test runner.

Integration environments use the latest Fitz, Cassie, and Sqrzl images. Set an image environment
variable before starting Compose or a fixture to reproduce a failure with a candidate build.

| Environment variable | Default image | Read by |
| --- | --- | --- |
| `CASSIE_TEST_IMAGE` | `ghcr.io/cntryl/cassie:latest` | `CassieTestFixture` and Compose |
| `FITZ_TEST_IMAGE` | `ghcr.io/cntryl/fitz:latest` | `FitzTestFixture` and Compose |
| `SQRZL_TEST_IMAGE` | `ghcr.io/sqrzl/sqrzl:latest` | Compose |

Each Fitz or Cassie fixture pulls its configured `:latest` image on the first container start.
Later starts in that fixture use the same image ID, including when tests start concurrently.
A new fixture checks for the latest image again. If the pull fails, the caller sees the error
and the next start can retry. For other tags and digests, the fixture pulls only when the image
is missing locally.

## Repository tests

Call `cassie.CreateDatabaseAsync` with the same `AddCassieSchema` registrations used by the application.
The fixture registers Cassie, initializes the schema, and returns a scoped provider for the test's
repository services through `database.Application`.

```csharp
await using var database = await cassie.CreateDatabaseAsync(
    portia => portia.AddOrderStorage(), ct: TestContext.Current.CancellationToken);
var orders = database.Application.Services.GetRequiredService<IOrderRepository>();
```

To seed projection rows for a native query test, use the repository's application write methods.
The fixture opens a fresh scope and batch, commits the rows at the current checkpoint, and rolls
back if the callback fails. The identity must match the component, stream pattern, and generation
the query uses.

```csharp
await database.WriteProjectionAsync<OrderRepository>(identity,
    (repository, token) => repository.UpsertAsync(order, token), ct);
```

For a projector journey, seed the source events and run
`database.Application.RunUntilIdleAsync(tenants, ct)` so the real processor commits state and advances
its checkpoint. The fixture composes in-memory events with the real Cassie repository by default.

The Cassie fixture starts one shared in-memory Cassie server on the first database request. Each
test gets a unique database. Both `CreateDatabaseAsync` and `AddDatabaseAsync` supply an unpooled
connection string so disposing application connections releases the server sessions. Fixture disposal
closes its scoped services, removes graphs and tables through one connection, then closes it and
verifies the database was dropped. Use `AddServerAsync` with a dedicated server to test connection
pooling. The default write policy uses Cassie's configured policy. Specify
`CassieProjectionWritePolicy.Replayable` when the application intentionally uses replayable writes.

Set `CASSIE_TEST_CONNECTION_STRING` to use an existing server with its configured storage mode. The
connection must point at an administrative database and have permission to create and drop databases
and initialize schemas. Shared servers need Cassie's catalog isolation fix for overlapping schema setup.
The fixture still runs the registered schema callbacks for every database. Use the feature's schema
and its dependencies for repository cases and measure setup cost before raising concurrency.
The fixture reports an unconfirmed create or cleanup with the test database name.
[Cassie catalog fix and setup measurements](https://github.com/cntryl/cassie/pull/1646)

For a host-free Fitz test, compose the feature and its storage on one ready SDK client. Each
application fixture owns its own broker. The [Accounts repository tests](../example/test/Acme.Accounts.Integration.Tests/AccountRepositoryTests.cs)
exercise both committed balance updates and tenant isolation.

```csharp
await using var app = await fitz.CreateApplicationAsync(portia =>
    portia.AddAccountsFeature(tenant, configuration).AddAccountsFitzStorage(configuration), ct);
```

`ProjectorScenario` is an alternative for arranging a read model from a synthetic history. Bind
the registered projector to its tenant and use the real repository to read the result.

## Integration tests with in-memory events and real Cassie

Use `CreateDatabaseAsync` when a request or processor needs Cassie's query or transaction behavior.
The fixture supplies in-memory events by default. Use the feature's usual registration and schema
setup. Send the request through `database.Application`, then run the registered processors to idle for the tenants
in the test. Assert the stored row or business outcome that answers the test's question.

```csharp
await using var database = await cassie.CreateDatabaseAsync(
    portia => portia.AddOrderFeature().AddOrderStorage(), ct: ct);
var result = await database.Application.SendAsync(placeOrder, member, ct);
Assert.True(result.IsSuccess);
await database.Application.RunUntilIdleAsync([tenant], ct);
```

The [Cassie fixture integration test](../test/Portia.Testing.Tests/Testing/CassieTestFixtureIntegrationTests.cs)
uses this composition to commit a read model and its checkpoint using only a Cassie database and in-memory events.

## Functional tests

The generic fixture starts application hosts with the resources you register for that test.
Call `CreateTestAsync(ct: ct)` for a host that needs no provisioned resources. Pass
`fitz.AddBrokerAsync` for Fitz or `cassie.AddDatabaseAsync` for a fresh Cassie database.
The Cassie database starts empty so the hosted application can run its own schema initialization.

```csharp
var ct = TestContext.Current.CancellationToken;
var options = new PortiaHostOptions
{
    Settings = new Dictionary<string, string> { ["Fitz:ApplicationName"] = "orders-tests" }
};
await using var test = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
await using var api = await test.StartWebHostAsync<ApiEntryPoint>("api", options, ct);
using var client = api.CreateClient();
// Submit a command through the API.
await using var worker = await test.StartHostAsync<WorkerEntryPoint>("worker", options, ct);
var order = await PortiaTest.WaitForOutcomeAsync("order to be visible over HTTP",
    token => ReadOrderAsync(client, orderId, token), observed => observed is not null, ct: ct);
Assert.Equal(orderId, order?.Id);
```

Name a type in each executable assembly and pass the entry point's `args` to its .NET host builder.
The provider fixtures supply `Fitz:Endpoint` and `ConnectionStrings:Cassie` as defaults for all hosts
in the test. Use `PortiaHostOptions` to override settings for one host, set its content root, or
override its services. Set `Fitz:ApplicationName` explicitly if the application uses it for fleet coordination. Dispose a
host handle to stop that host. Start a new handle with the same name after it stops. Environment
disposal waits for its hosts before destroying providers. The fixture disables the .NET host's
`HostOptions.ShutdownTimeout` and uses its own deadline for the caller's wait. If that wait times out,
the hosted services can continue draining while the fixture holds the providers and concurrency
permit until the entry point returns.

`CreateClient()` uses the application's authentication services. Use
`await api.CreateClientAsAsync(principal, "SchemeName")` to supply a test principal for a registered
scheme. A client scoped to one scheme continues to use the application's handlers for other schemes.

`WaitForProcessorAsync<T>` waits for the selected processor to handle events committed before the
call. Use it on the host that runs the processor and pass the tenant for a per-tenant processor.
Use `PortiaTest.WaitForOutcomeAsync` to observe a read model or a later business decision through
the application. When a reactor starts a longer workflow, assert the
participant's committed business decision and the final outcome. See [validation authority](validation-authority.md).

## Compose or restart test infrastructure

To use multiple providers, call their setup methods in one `CreateTestAsync` callback. For a custom
provider, register its `IAsyncDisposable` resource with `resources.Own(...)` and supply any shared host
settings with `resources.AddSetting(...)`. The environment disposes its hosts first and its resources
in reverse registration order. If setup fails, it disposes the resources already registered.

```csharp
await using var test = await fixture.CreateTestAsync(async (resources, token) =>
{
    await fitz.AddBrokerAsync(resources, token);
    await cassie.AddServerAsync(resources, persistent: true, ct: token);
}, ct);
var server = test.GetResource<CassieTestServer>();
await server.RestartAsync(ct);
```

Use `FitzTestBroker.RestartAsync` to restart Fitz at the same endpoint with its data intact.
The fixture sets a one-second session drain so Fitz can release its local storage lease
before Docker stops the container. Setup and restart wait for an authenticated SDK connection.
`CassieTestServer.RestartAsync` uses the same address. A Cassie server started with
`persistent: true` keeps its data, and a memory server starts empty.
Portia's provider conformance tests also accept `FITZ_TEST_ENDPOINT` to target a running
broker. `FitzTestFixture` always provisions a dedicated broker so tests can reuse the same routes safely.

The [Accounts functional tests](../example/test/Acme.Accounts.Functional.Tests/AccountHostTests.cs)
use one Fitz broker per test and contribute PostgreSQL to the same environment when exercising a
replacement projection store. The [packed testing consumer](../smoke/Portia.Testing.Xunit.PackageConsumer/README.md) exercises
Cassie schema callbacks, graph cleanup, and Fitz-to-Cassie workloads.
