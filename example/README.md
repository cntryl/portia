# Accounts CQRS and OpenTelemetry example

This example puts one Account feature composition in `Portia.Accounts.Application`. The API,
worker, and application tests all use it. The feature opens accounts and deposits funds through an
aggregate repository, projects committed events with a pure reducer into an ordinary Fitz KV
repository, and serves a read query from that projection. The request pipeline applies Portia's tenant authorization
and the feature's account authorization, a behavior, a configured-tenant guard, an operational guard,
and then the handler.

The names describe distinct roles:

- `AccountReadModel` is the simple account ID and balance data returned to callers.
- `AccountRepository` reads and writes those values and owns the projection transaction and checkpoint.
- `AccountProjector` applies events through that repository using typed contexts and `Result` outcomes.
- `AccountCommandRepository` delegates authoritative account commands to the aggregate executor.

Query handlers depend on `IAccountReadRepository`; the projector depends on
`IAccountProjectionRepository`, which also supplies `IProjectionStore`. Both resolve to the same
scoped `AccountRepository`. The projector receives one repository dependency and passes it to
`BatchProjector`. Its handlers use `context.Trigger` and return `Result.Success` after applying
the event. Portia owns the batch commit and failure recovery.

The account's balance rules are local aggregate invariants. Features that add cross-aggregate
checks, such as credit eligibility or a reservation in another aggregate, may use repository reads
advisorially. They must still obtain authoritative participant outcomes through choreography and
explicitly reject, compensate, or flag failed operations. A successful read alone cannot complete
that business requirement; see [validation authority](../docs/validation-authority.md).

The API enables its demo header authentication only in Development. Send both `X-Demo-Tenant` and
`X-Demo-Account`; the account grant is scoped to that tenant. Configure real authentication and
account authorization for other environments. The `Accounts:Tenant` setting defaults to `demo` only
in Development and must be set explicitly in every other environment. Fitz and the OTLP collector
are local demo services; Fitz queue/KV/event state uses a disposable local filesystem.

## Build and test

From the repository root, build the standalone Accounts solution and run the Docker-free unit tests.

```sh
dotnet build example/Account.slnx --configuration Release
dotnet test --project example/test/Portia.Accounts.Tests --configuration Release --no-build
```

Run the API, Worker, and rebuild integration tests with Docker available.

```sh
dotnet test --project example/test/Portia.Accounts.IntegrationTests --configuration Release --no-build
```

The HTTP tests use the API's demo credentials. They open an account before starting the Worker,
wait for the tenant's projector, and assert the balance over HTTP. They also exercise a deposit
during Worker downtime, authorization denial, and a second broker with the same account ID.

To exercise the same solution as a package consumer, pack Portia into the local feed and choose the
packed version when building Accounts. The following commands use the repository's current package version.

```sh
dotnet pack Portia.slnx --configuration Release --output artifacts/packages
portia_version="$(dotnet msbuild src/Portia.Abstractions -getProperty:PackageVersion -nologo)"
dotnet build example/Account.slnx --configuration Release -p:PortiaSmokePackageVersion="$portia_version"
dotnet test --solution example/Account.slnx --configuration Release --no-build
```

## Run the telemetry demo

```sh
docker compose -f example/compose.yaml up -d --wait
```

Run the worker in one terminal:

```sh
Accounts__Tenant=demo \
Fitz__Endpoint=ws://127.0.0.1:4090/ws \
Fitz__ApplicationName=portia-accounts \
OTEL_EXPORTER_OTLP_ENDPOINT=http://127.0.0.1:4317 \
OTEL_EXPORTER_OTLP_PROTOCOL=grpc \
dotnet run --project example/src/Portia.Accounts.Worker \
  --configuration Release
```

Run the API in another terminal:

```sh
Accounts__Tenant=demo \
Fitz__Endpoint=ws://127.0.0.1:4090/ws \
Fitz__ApplicationName=portia-accounts \
OTEL_EXPORTER_OTLP_ENDPOINT=http://127.0.0.1:4317 \
OTEL_EXPORTER_OTLP_PROTOCOL=grpc \
ASPNETCORE_URLS=http://127.0.0.1:5088 \
ASPNETCORE_ENVIRONMENT=Development \
dotnet run --project example/src/Portia.Accounts.Api \
  --configuration Release
```

Open an account, deposit funds, and read the asynchronously projected balance:

```sh
account_id=01234567-89ab-4cde-8fab-0123456789ab
curl --fail-with-body -i -X POST \
  -H 'Content-Type: application/json' -H 'X-Demo-Tenant: demo' -H "X-Demo-Account: $account_id" \
  -d "{\"account_id\":\"$account_id\",\"initial_balance_cents\":500}" \
  "http://127.0.0.1:5088/tenants/demo/accounts/$account_id/open"
curl --fail-with-body -i -X POST \
  -H 'Content-Type: application/json' -H 'X-Demo-Tenant: demo' -H "X-Demo-Account: $account_id" \
  -d "{\"account_id\":\"$account_id\",\"amount_cents\":125}" \
  "http://127.0.0.1:5088/tenants/demo/accounts/$account_id/deposits"
curl --fail-with-body -H 'X-Demo-Tenant: demo' -H "X-Demo-Account: $account_id" \
  "http://127.0.0.1:5088/tenants/demo/accounts/$account_id"
```

The query should return `balance_cents: 625` after the worker projects both events. Stop both .NET
hosts with Ctrl+C so they flush telemetry, inspect the receiver output, and stop the local services:

```sh
docker compose -f example/compose.yaml logs --no-color otel-collector
docker compose -f example/compose.yaml down
```

The shared `AccountsTelemetry.AddAccountsTelemetry` setup configures both executable hosts with
Portia tracing, metrics, structured-log instrumentation, and OTLP exporters. The API adds the
host-specific `OpenTelemetry.Instrumentation.AspNetCore` package and instrumentation through that
same setup helper, so HTTP server spans provide the sampling parent for Portia request spans. The
worker exports its structured startup log and worker metrics under its own service name. The
collector receives all three signal types and prints service resources, trace/span IDs, metrics,
and structured log attributes. Both executable hosts dispose their telemetry providers after graceful shutdown. Portia telemetry tests in the solution separately
exercise the fast in-memory exporter controls.
