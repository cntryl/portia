# Contributing

Portia builds with warnings treated as errors. Install a stable .NET 11 SDK at or above the
`global.json` floor (11.0.100); the SDK resolver rolls forward within .NET 11 to the latest
installed feature band. Run the fast, broker-free suite first, then run the
separately classified integration suite against Fitz:

```shell
dotnet format Portia.slnx --verify-no-changes
dotnet build Portia.slnx --configuration Release
dotnet test --solution Portia.slnx --configuration Release --no-build \
  --filter-not-trait "Category=BrokerIntegration" --filter-not-trait "Category=StorageIntegration" \
  --filter-not-trait "Category=CassieIntegration" --filter-not-trait "Category=DurabilityIntegration"
docker compose up -d --wait
dotnet test --project test/Portia.Tests/Portia.Tests.csproj --configuration Release --no-build --filter-trait "Category=BrokerIntegration"
dotnet test --project test/Portia.Consumer.Tests/Portia.Consumer.Tests.csproj --configuration Release --no-build --filter-trait "Category=BrokerIntegration"
docker compose down --volumes
```

Use `--coverlet` to collect coverage from a test project that references Coverlet.
The shared test configuration limits coverage to Portia assemblies.

```shell
dotnet test --project test/Portia.ReflectionDisabled.Tests/Portia.ReflectionDisabled.Tests.csproj \
  --configuration Release --coverlet --coverlet-output-format cobertura
```

The Compose broker listens on `127.0.0.1:4090` with authentication disabled. Set
`FITZ_TEST_ENDPOINT` to use a different one — a broker that requires credentials is not a
substitute, and the broker keeps state between runs, so bring it down with `--volumes` rather than
reusing it across suites.

Cassie integration tests use `cassie:latest` from `compose.yaml` and the `Cntryl.Cassie` version in
[`Directory.Packages.props`](Directory.Packages.props).
Start both databases and run the complete Fitz event to Portia projector to Cassie query path:

```shell
docker compose up -d --wait fitz cassie
curl --fail --silent --show-error --retry 30 --retry-delay 1 --retry-connrefused --max-time 2 http://127.0.0.1:8080/readyz
FITZ_TEST_ENDPOINT=ws://127.0.0.1:4090/ws \
CASSIE_TEST_CONNECTION_STRING='Host=127.0.0.1;Port=5432;Database=postgres;Username=root;Password=portia-cassie-test;SSL Mode=Disable;Timeout=15' \
dotnet test --project test/Portia.Tests/Portia.Tests.csproj --configuration Release --no-build --filter-trait "Category=CassieIntegration"
docker compose down --volumes
```

`CASSIE_TEST_PORT` and `CASSIE_TEST_HTTP_PORT` override local Compose port bindings; update the
connection string and readiness URL to match. The service uses ephemeral memory storage. Tests
create unique tables and event realms and drop only their own tables. They qualify SQL transaction
atomicity, stale-writer rejection, rollback, generation and pattern isolation, repository recreation,
and the hosted retry policy. They do not qualify persistence across a Cassie server restart.

Mark tests that use the shared Compose Fitz broker with `[Trait("Category", "BrokerIntegration")]`.
Broker fakes and configuration-only tests remain in the broker-free suite.

Operational crash qualification is an xUnit integration test with an isolated persistent Fitz volume
and a child test-worker process. It owns container creation, hard termination, broker recreation,
assertions, and cleanup; it does not use the shared tmpfs broker:

```shell
dotnet test --project test/Portia.Tests/Portia.Tests.csproj -c Release --no-build --filter-trait "Category=DurabilityIntegration"
```

See [processor operations](docs/operations.md) for the recovery and approval contract.

Run `dotnet format Portia.slnx` before committing. The build enforces formatting through `IDE0055`.

Product projects under `src/` opt into packaging. Projects that ship runtime assemblies track their
public APIs and include generated XML documentation in their packages. Create `PublicAPI.Shipped.txt`
and `PublicAPI.Unshipped.txt` beside each project file, each initially containing `#nullable enable`.
Add new symbols to `PublicAPI.Unshipped.txt` and move them to `PublicAPI.Shipped.txt` as part of
release preparation.

Application conventions and their opt-in compiler diagnostics are documented in
[application project structure](docs/project-structure.md). Keep enforcement in analyzers and
test their observable diagnostics and code fixes; do not add tests that inspect repository layout.
## Explain your use case

In your issue or pull request, explain how you use or plan to use this project, what problem you encountered, and how the proposed change helps.

Follow this repository’s setup and validation instructions, and report relevant checks you ran.
