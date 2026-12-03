# Parallel integration tests with xUnit v3

Install `Cntryl.Portia.Testing.Xunit` in the test project. Add
`Cntryl.Portia.Testing.Xunit.AspNetCore` when starting an ASP.NET Core entry point on TestServer.
Register one fixture for the assembly and inject it into test classes.

```csharp
[assembly: AssemblyFixture(typeof(PortiaXunitFixture))]
```

## Repository tests

Call `CreateDatabaseAsync` with the same `AddCassieSchema` registrations used by the application.
The fixture registers Cassie, initializes the schema, and returns a scoped provider for the test's
repository services.

```csharp
await using var database = await fixture.CreateDatabaseAsync(
    portia => portia.AddOrderStorage(), ct: TestContext.Current.CancellationToken);
var orders = database.Services.GetRequiredService<IOrderRepository>();
```

The assembly fixture starts one shared in-memory Cassie server on the first database request. Each
test gets a unique database. Disposal closes its scoped services, removes graphs and tables, and
verifies the database was dropped. The default write policy uses Cassie's configured policy. Specify
`CassieProjectionWritePolicy.Replayable` when the application intentionally uses replayable writes.

Set `CASSIE_TEST_CONNECTION_STRING` to use an existing server with its configured storage mode. The
connection must point at an administrative database and have permission to create and drop databases
and initialize schemas. The fixture reports an unconfirmed create or cleanup with the test database name.

## Hosted tests

`CreateTestAsync` starts one isolated Fitz broker by default. Set `UseFitz = false` for a host
without Fitz. Choose `PortiaTestCassie.Database` to add a fresh database on the shared Cassie server.
For restart tests, `DedicatedMemory` starts a server that clears its data on restart and
`DedicatedPersistent` starts a local-disk server that retains its data. Dedicated Cassie and Fitz
servers can restart at stable endpoints. Fitz retains its data across a controlled restart. The
fixture removes the dedicated containers during environment disposal.

```csharp
var ct = TestContext.Current.CancellationToken;
var options = new PortiaHostOptions
{
    Settings = new Dictionary<string, string> { ["Fitz:ApplicationName"] = "orders-tests" }
};
await using var test = await fixture.CreateTestAsync(ct: ct);
await using var api = await test.StartWebHostAsync<ApiEntryPoint>("api", options, ct);
using var client = api.CreateClient();
// Submit a command through the API.
await using var worker = await test.StartHostAsync<WorkerEntryPoint>("worker", options, ct);
await worker.WaitForProcessorAsync(new WorkloadIdentity("OrderProjector", tenant), ct: ct);
// Read back and assert the projected business fact.
```

Name a type in each executable assembly and pass the entry point's `args` to its .NET host builder.
Hosts share the environment's `Fitz:Endpoint` and `ConnectionStrings:Cassie` when those providers are
selected. Set `Fitz:ApplicationName` explicitly if the application uses it for fleet coordination.
Use each host's `PortiaHostOptions` to pass settings, a content root, or service overrides. Dispose a
host handle to stop that host. Start a new handle with the same name after it stops. Environment
disposal waits for its hosts before destroying providers. The fixture disables the .NET host's
`HostOptions.ShutdownTimeout` and uses its own deadline for the caller's wait. If that wait times out,
the hosted services can continue draining while the fixture holds the providers and concurrency
permit until the entry point returns.

`CreateClient()` uses the application's authentication services. Use
`await api.CreateClientAsAsync(principal, "SchemeName")` to supply a test principal for a registered
scheme. A client scoped to one scheme continues to use the application's handlers for other schemes.

`WaitForProcessorAsync` captures the source tail and waits for the selected workload's checkpoint
with one timeout for both operations. Call it on the host running that workload and include the
tenant for a tenant workload. The fence covers events present at capture. A downstream event
appended later requires its own assertion or fence after the append. Verify the resulting business
fact or read model separately. See [validation authority](validation-authority.md).

The [Accounts example](../example/README.md) runs its API and Worker against one Fitz broker per test.
The [packed testing consumer](../smoke/Portia.Testing.Xunit.PackageConsumer/README.md) exercises
Cassie schema callbacks, graph cleanup, and Fitz-to-Cassie workloads.
