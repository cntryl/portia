# Accounts business application example

Accounts enforces who can operate an account and what postings it accepts. The API can take a
deposit with the worker stopped. When the worker returns, the query balance catches up from its last
committed checkpoint. The API, worker, MCP host, and tests use the same rules and handlers in
`Acme.Accounts.Core`. Follow the [developer journey](../docs/getting-started.md) to see
the rules and their tests before running the demo below.

`Account` commits ownership once. `Transaction` commits one signed posting under a caller-supplied
ID. The balance projector adds credits and subtracts debits. Each aggregate replays at most one
event, so opening or posting takes bounded replay work as activity grows. [Aggregate lifecycle and replay](../docs/aggregates.md#bound-the-aggregates-work)

The solution follows the [Portia application layout](../docs/project-structure.md).

| Project under `src/` | Responsibility |
| --- | --- |
| `Acme.Accounts.Common` | Account and transaction contracts and the balance read model. |
| `Acme.Accounts.Core` | Ownership and posting rules, handlers, authorization, and the balance projector. |
| `Acme.Accounts.Adapters.Cassie`, `.Fitz`, `.Postgres` | Provider repositories behind Core's `IAccountProjectionView` and projection ports. |
| `Acme.Accounts.Host` | Shared provider selection, startup wiring, and telemetry. |
| `Acme.Accounts.Host.Api` | HTTP routes and authentication. |
| `Acme.Accounts.Host.Mcp` | Authenticated MCP access to the existing balance query. |
| `Acme.Accounts.Host.Worker` | Background projection and bootstrap execution. |

The projects under `test/` exercise Core rules, repository integrations, and the running hosts.
The application enables Portia's structure analyzer. The revised ledger uses the `ledger` event
scope and `account_ledger_*` PostgreSQL tables. Deployments of the previous example need an explicit
data migration if they want to carry that history into the revised ledger.

- `AccountReadModel` is the simple account ID and balance data returned to callers.
- `FitzAccountRepository`, `PostgresAccountRepository`, and `CassieAccountRepository` supply the storage for those values.
- `AccountProjector` applies events through that repository using typed contexts and `Result` outcomes.
- The command handlers use the aggregate executor to commit to the `Account` or `Transaction` stream.

Query handlers depend on `IAccountReadRepository`. The projector depends on
`IAccountProjectionRepository` for balance operations. Portia passes the scoped store to the
projector constructor and uses that instance to commit the balance, source event evidence, and
checkpoint together.

The hosts use Fitz for ledger events. The projection uses Fitz KV by default. To use PostgreSQL
for the balance, set `Accounts__ProjectionProvider=Postgres` and
`ConnectionStrings__AccountsProjection` on the API, MCP, and worker hosts. The worker initializes the projection tables
at startup. The API can use a connection with read-only access to those tables.
A new projection database starts at its own checkpoint and rebuilds from retained events. Use a
complete retained history for a new projection. The API reads the requested account's balance and
source evidence together. It verifies the opening and the last applied posting. The query can
return that verified balance while later postings are pending. An uninitialized projection, an
opening awaiting projection, or unverifiable evidence returns retryable `503`. A missing balance
returns `404` when there is no committed opening.

The scoped read repository exposes `ReadWithFreshnessAsync(tenant, accountId, ct)` for advisory
checks. The reader and worker use the same configured `CheckpointIdentity`. The read returns the
captured balance and freshness across the tenant's selected projection generation. The observation can report pending events for another account while the
balance endpoint still serves the requested account. Fitz measures projection lag with a bounded
source sample and an exact event lookup. Opening and deposit can commit when the worker is stopped.
[Advisory reads](../docs/projectors-and-reactors.md#observe-freshness-for-an-advisory-read)

A restored or replaced event source can reuse the same offsets. Portia checks the resume record
before a worker pass opens a write transaction. A missing or different record prevents that pass
from advancing. After changing source history, use a fresh generation and replay the retained
source before routing queries to it. Rebuild generations missing account-level evidence using
the same procedure.

For a Fitz KV or PostgreSQL cutover, keep the current API and worker running. Start the replacement worker with the new
projection settings, a distinct `Fitz__ApplicationName`, and an `Accounts__ProjectionGeneration`
such as `candidate`. Keep its Fitz event source and tenant settings the same as the live deployment.
This rebuild is required for a Fitz projection created before the versioned balance format. The
candidate identifies that format from its checkpoint source evidence. A reader aimed at an older
generation returns retryable `503`, and the candidate worker leaves that generation's checkpoint in place.
Use [processor status](../docs/projectors-and-reactors.md#operator-inspection-of-a-projector-or-reactor)
on the replacement worker's application to confirm `AccountProjector` reports
`Progress.IsCaughtUp == true` for the tenant.

Probe the replacement API and MCP hosts with the candidate's provider and generation settings.
Compare representative balances on both generations, including accounts that have recent postings.
Route reads to the candidate hosts after the worker catches up and both hosts verify those balances.
Keep the original binary and generation available through cutover, with the original worker consuming
the same event source. To roll back, route reads to those original API and MCP hosts. Retire the old
worker after the rollback window closes.

Set `Accounts__ShareBalanceReads=true` on the API and MCP hosts to share overlapping snapshot
loads within each process. Each authorized caller independently verifies the balance against Fitz.
This setting keeps zero completed snapshots in memory. Set `Accounts__BalanceConditionalRequests=true`
on the API to send a weak `ETag` and `Cache-Control: private, no-cache` on a verified balance. A
matching `If-None-Match` yields an empty `304` after the query succeeds, and a changed balance yields
`200` with the current model. [Read reuse recipe](../docs/agent-recipes.md#reuse-a-local-read) ·
[HTTP conditional requests](https://www.rfc-editor.org/rfc/rfc9110.html#section-13)

Deposit checks the account's committed opening before posting the credit. Withdrawal also requires
a caught-up balance for a new debit. It returns `503` when it cannot confirm freshness and `409`
when a caught-up balance shows insufficient funds. Two withdrawals can pass the same preflight
and both commit. The projection then shows the negative balance. For a strict business requirement,
such as reserving limited stock, the participant must commit its decision before the calling
workflow resolves. [Withdrawal tests](test/Acme.Accounts.Core.Tests/TransactionFeatureTests.cs) ·
[Validation authority](../docs/validation-authority.md)

The API enables its demo header authentication only in Development. Send both `X-Demo-Tenant` and
`X-Demo-Account`; the account grant is scoped to that tenant. Configure real authentication and
account authorization for other environments. The `Accounts:Tenant` setting defaults to `demo` only
in Development and must be set explicitly in every other environment. Fitz and the OTLP collector
are local demo services; Fitz queue/KV/event state uses a disposable local filesystem.

## Build and test

From the repository root, build the standalone Accounts solution and run the Docker-free unit tests.

```sh
dotnet build example/Account.slnx --configuration Release
dotnet test --project example/test/Acme.Accounts.Core.Tests --configuration Release --no-build
```

With Docker available, run the integration tests for Fitz tenant isolation and PostgreSQL rollback,
concurrency, and replay. The functional tests exercise the API and Worker together with real providers.
See the
[testing pyramid](../docs/testing.md#the-testing-pyramid) for the requirements each suite covers.

```sh
dotnet test --project example/test/Acme.Accounts.Integration.Tests --configuration Release --no-build
dotnet test --project example/test/Acme.Accounts.Functional.Tests --configuration Release --no-build
```

The HTTP tests use the API's demo credentials. They open an account before starting the Worker,
then wait for the balance over HTTP. They cover worker restart, tenant authorization, and Cassie
balance paging and withdrawal preflight. The focused [broker-free test](../test/Portia.Cassie.Tests/Cassie/CassieProjectionReplayTests.cs)
uses a native Cassie repository with synthetic committed history.

To exercise the same solution as a package consumer, pack Portia into the local feed and choose the
packed version when building Accounts. The following commands use the repository's current package version.

```sh
dotnet pack Portia.slnx --configuration Release --output artifacts/packages
portia_version="$(dotnet msbuild src/Portia.Abstractions -getProperty:PackageVersion -nologo)"
dotnet build example/Account.slnx --configuration Release -p:PortiaSmokePackageVersion="$portia_version"
dotnet test --solution example/Account.slnx --configuration Release --no-build \
  -p:PortiaSmokePackageVersion="$portia_version"
```

## Launch the hosts before Fitz

Build the Accounts solution first, then leave Fitz stopped. In three terminals, start the Worker,
API, and MCP HTTP processes using the same environment. The two web hosts bind immediately.
The longer budget below leaves time to run the manual probes.

```sh
export DOTNET_ENVIRONMENT=Development
export Accounts__Tenant=demo
export Fitz__Endpoint=ws://127.0.0.1:4090/ws
export Fitz__ApplicationName=portia-accounts
export Portia__Startup__Timeout=00:02:00
```

Run one command per terminal after setting those variables.

```sh
dotnet run --no-build -c Release --project example/src/Acme.Accounts.Host.Worker
ASPNETCORE_URLS=http://127.0.0.1:5088 dotnet run --no-build -c Release --project example/src/Acme.Accounts.Host.Api
ASPNETCORE_URLS=http://127.0.0.1:5089 dotnet run --no-build -c Release --project example/src/Acme.Accounts.Host.Mcp
```

Use `/healthz` as the load balancer's readiness probe on both hosts. It returns `503` while
Fitz is down, and `/livez` returns `200`. Authorized requests to Accounts and `/mcp` receive
`503` during startup. The Worker logs that it is waiting for Fitz before starting its workloads.

```sh
curl -i http://127.0.0.1:5088/healthz
curl -i http://127.0.0.1:5089/healthz
curl -i http://127.0.0.1:5088/livez
docker compose -f example/compose.yaml up -d fitz
```

Repeat both readiness probes until they return `200`. The original Worker starts projecting and
both original web hosts can serve requests. Use the account commands below to see a committed
opening and its projected balance. Stop Fitz with `docker compose -f example/compose.yaml stop fitz`
to see readiness return to `503` while both liveness probes still answer. The same startup
contract applies when the processes and infrastructure run together in Compose or production.

## Run with a Cassie balance projection

Start the local Fitz event source and Cassie projection database after building Accounts.

```sh
docker compose -f example/compose.yaml up -d fitz cassie
export DOTNET_ENVIRONMENT=Development
export Accounts__Tenant=demo
export Fitz__Endpoint=ws://127.0.0.1:4090/ws
export Fitz__ApplicationName=portia-accounts
export Accounts__ProjectionProvider=Cassie
export ConnectionStrings__Cassie='Host=127.0.0.1;Port=5543;Database=postgres;Username=root;Password=portia-demo;SSL Mode=Disable'
```

Use those settings on the API, Worker, and MCP hosts and run the same commands as above.
Clear `Accounts__ProjectionGeneration` when choosing Cassie. The repository's declared version
controls the table shape and replay. Keep the same
single tenant on both API and Worker for that database. The Worker activates the version after it
replays retained Fitz events. Reads receive `503` until the version is active. Each balance batch
commits with its checkpoint and the applied source event. A restarted Worker verifies the source
event before it continues. See the [versioned rebuild contract](../docs/projection-rebuild-design.md)
before changing the projection schema.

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
dotnet run --project example/src/Acme.Accounts.Host.Worker \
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
dotnet run --project example/src/Acme.Accounts.Host.Api \
  --configuration Release
```

To try the MCP entry point, launch `example/src/Acme.Accounts.Host.Mcp` with the same tenant and
Fitz settings, set `ASPNETCORE_ENVIRONMENT=Development`, and choose a different local port. Connect
an MCP client to `/mcp` with the same demo tenant and account headers. The `accounts.get_account`
tool takes `tenant` and `account_id` and returns the projected balance after checking the caller's grant.

Open an account, deposit funds, and read the asynchronously projected balance:

```sh
account_id=01234567-89ab-4cde-8fab-0123456789ab
deposit_id=abcdefab-89ab-4cde-8fab-0123456789ab
curl --fail-with-body -i -X POST \
  -H 'X-Demo-Tenant: demo' -H "X-Demo-Account: $account_id" \
  "http://127.0.0.1:5088/tenants/demo/accounts/$account_id/open"
curl --fail-with-body -i -X POST \
  -H 'Content-Type: application/json' -H 'X-Demo-Tenant: demo' -H "X-Demo-Account: $account_id" \
  -d "{\"deposit_id\":\"$deposit_id\",\"amount_cents\":500}" \
  "http://127.0.0.1:5088/tenants/demo/accounts/$account_id/deposits"
curl --fail-with-body -H 'X-Demo-Tenant: demo' -H "X-Demo-Account: $account_id" \
  "http://127.0.0.1:5088/tenants/demo/accounts/$account_id"
```

Wait for `balance_cents: 500`, then try a withdrawal with the projection-based preflight.

```sh
withdrawal_id=abcdefab-89ab-4cde-8fab-0123456789ac
curl --fail-with-body -i -X POST \
  -H 'Content-Type: application/json' -H 'X-Demo-Tenant: demo' -H "X-Demo-Account: $account_id" \
  -d "{\"withdrawal_id\":\"$withdrawal_id\",\"amount_cents\":125}" \
  "http://127.0.0.1:5088/tenants/demo/accounts/$account_id/withdrawals"
```

Deposit and withdrawal return `204` after the posting commits. Each posting accepts a positive
amount up to $1,000,000, in cents. If the response is lost or reports
`urn:portia:problem:commit-outcome-unknown`, retry as the same actor with the original posting ID,
account, and amount. Use a new ID for a new posting. Reusing an ID with different terms returns
a conflict. Authorized callers can confirm a committed posting even during a pause or projection lag.

The query should return `balance_cents: 375` after the worker projects the withdrawal. Stop the .NET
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
