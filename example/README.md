# Accounts business application example

Accounts enforces who can operate an account and what may change its balance. The API can take a
deposit with the worker stopped. When the worker returns, the query balance catches up from its last
committed checkpoint. The API, worker, and tests use the same rules and handlers in
`Portia.Accounts.Core`. The hosts select their providers in `Portia.Accounts.Infrastructure`.
Follow the [developer journey](../docs/getting-started.md) to see
the rules and their tests before running the demo below.

The names describe distinct roles:

- `AccountReadModel` is the simple account ID and balance data returned to callers.
- `FitzAccountRepository` and `PostgresAccountRepository` supply the storage for those values.
- `AccountProjector` applies events through that repository using typed contexts and `Result` outcomes.
- The command handlers use the aggregate executor to load `Account` and commit its decisions.

Query handlers depend on `IAccountReadRepository`. The projector depends on
`IAccountProjectionRepository` for balance operations. Portia passes the scoped store to the
projector factory and uses that instance to commit the balance, source event evidence, and
checkpoint together.

Both hosts use Fitz for account events. The projection uses Fitz KV by default. To use PostgreSQL
for the balance, set `Accounts__ProjectionProvider=Postgres` and
`ConnectionStrings__AccountsProjection` on both hosts. The worker initializes the projection tables
at startup. The API can use a connection with read-only access to those tables.
A new projection database starts at its own checkpoint and rebuilds from retained events. Use a
complete retained history for a new projection. The API reads the requested account's balance and
source evidence in one snapshot. It verifies the account's opening and latest balance events and
checks the tail of that account's stream. Unprojected events in another account leave this balance
available. An uninitialized projection or a balance that is behind or cannot be verified returns
retryable `503`. A missing balance returns `404` when its source stream is empty.

A restored or replaced event source can reuse the same offsets. Portia checks the resume record
before a worker pass opens a write transaction. A missing or different record prevents that pass
from advancing. After changing source history, use a fresh generation and replay the retained
source before routing queries to it. Rebuild generations missing account-level evidence using
the same procedure.

For a cutover, keep the current API and worker running. Start the replacement worker with the new
projection settings, a distinct `Fitz__ApplicationName`, and an `Accounts__ProjectionGeneration`
such as `candidate`. Keep its Fitz event source and tenant settings the same as the live deployment.
Use [processor status](../docs/projectors-and-reactors.md#operator-inspection-of-a-projector-or-reactor)
on the replacement worker's application to confirm `AccountProjector` reports
`Progress.IsCaughtUp == true` for the tenant.
Probe a replacement API configured to read that provider and generation with read-only credentials.
After that API serves representative balances, direct reads to it and retire the old worker when
its projection is no longer serving reads. The replacement worker continues writing the selected
generation as new events commit.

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
dotnet test --project example/test/Portia.Accounts.Core.Tests --configuration Release --no-build
```

With Docker available, run the integration tests for Fitz tenant isolation and PostgreSQL rollback,
concurrency, and replay. The functional tests exercise API and worker together and run the
worker restart case on both projection stores. See the
[testing pyramid](../docs/testing.md#the-testing-pyramid) for the requirements each suite covers.

```sh
dotnet test --project example/test/Portia.Accounts.Integration.Tests --configuration Release --no-build
dotnet test --project example/test/Portia.Accounts.Functional.Tests --configuration Release --no-build
```

The HTTP tests use the API's demo credentials. They open an account before starting the Worker,
then wait for the balance over HTTP. They also check that a deposit committed while the Worker is
stopped becomes visible after it restarts, and that a grant for a different account is denied.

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
deposit_id=abcdefab-89ab-4cde-8fab-0123456789ab
curl --fail-with-body -i -X POST \
  -H 'Content-Type: application/json' -H 'X-Demo-Tenant: demo' -H "X-Demo-Account: $account_id" \
  -d '{"initial_balance_cents":500}' \
  "http://127.0.0.1:5088/tenants/demo/accounts/$account_id/open"
curl --fail-with-body -i -X POST \
  -H 'Content-Type: application/json' -H 'X-Demo-Tenant: demo' -H "X-Demo-Account: $account_id" \
  -d "{\"deposit_id\":\"$deposit_id\",\"amount_cents\":125}" \
  "http://127.0.0.1:5088/tenants/demo/accounts/$account_id/deposits"
curl --fail-with-body -H 'X-Demo-Tenant: demo' -H "X-Demo-Account: $account_id" \
  "http://127.0.0.1:5088/tenants/demo/accounts/$account_id"
```

Opening confirms the account event committed. The balance endpoint can return `503` until the
worker sees that event. A successful deposit confirms a committed credit.
If its response is lost or reports the problem type `urn:portia:problem:commit-outcome-unknown`,
retry as the same actor with the original deposit ID and amount. Use a new
ID for a new deposit. Reusing an ID with different terms returns a conflict. A write pause rejects
new deposits while authorized callers can still confirm an already accepted deposit by retrying it.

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
