# Accounts

Open an account, post a deposit, and watch the balance catch up after the worker starts. The API
commits ledger entries to Fitz. The worker replays those entries and commits the balance and its
checkpoint together. The API and MCP use the same Core handlers and authorization rules.
[Follow the deposit through the code](../docs/getting-started.md)

## Run a deposit

From the repository root, install the .NET 11 SDK, [configure package access](../docs/getting-started.md#configure-package-access),
and start Fitz with Docker.

```sh
docker compose -f example/compose.yaml up -d fitz
dotnet build example/Account.slnx -c Release
dotnet run --project example/src/Acme.Accounts.Host.Api -c Release --no-build
```

The launch profile configures Development and listens on `127.0.0.1:5088`. The demo headers
grant access to one account in the `demo` tenant. For a deployment, supply an explicit tenant,
Fitz settings, and application authentication. Use `--no-launch-profile` to run with deployment settings.

In a second terminal, open the account and post a deposit while the worker is stopped.

```sh
account_id=01234567-89ab-4cde-8fab-0123456789ab
deposit_id=abcdefab-89ab-4cde-8fab-0123456789ab
account_url="http://127.0.0.1:5088/tenants/demo/accounts/$account_id"

curl --fail-with-body -i -X POST -H 'X-Demo-Tenant: demo' -H "X-Demo-Account: $account_id" \
  "$account_url/open"
curl --fail-with-body -i -X POST -H 'X-Demo-Tenant: demo' -H "X-Demo-Account: $account_id" \
  -H 'Content-Type: application/json' -d "{\"deposit_id\":\"$deposit_id\",\"amount_cents\":500}" \
  "$account_url/deposits"
curl -i -H 'X-Demo-Tenant: demo' -H "X-Demo-Account: $account_id" "$account_url"
```

The deposit returns `204` after commit. On a fresh run, the read returns retryable `503` while
the opening awaits projection. Start the worker in a third terminal and repeat the GET until
it returns `200` with `"balance_cents": 500`. To repeat the demo with an empty ledger, stop
the hosts and run `docker compose -f example/compose.yaml down` before restarting Fitz.

```sh
dotnet run --project example/src/Acme.Accounts.Host.Worker -c Release --no-build
```

If the deposit response is lost or the commit outcome is unknown, send the original account,
deposit ID, and amount as the same actor. The recorded transaction confirms the posting once.
Changing the terms under the same ID returns a conflict. A previously verified balance can still
be served while later deposits await projection.

## Build and test

```sh
dotnet test --project example/test/Acme.Accounts.Core.Tests -c Release
```

Run the entire Accounts solution with Docker available. The provider and functional tests start
their own infrastructure. They cover tenant authorization, projection rollback and replay,
worker restart, and Cassie balance queries. [Test suite responsibilities](../docs/testing.md#the-testing-pyramid)

```sh
dotnet test --solution example/Account.slnx -c Release
```

### Iterate on an Accounts Core method body

After a full Release build and restore, build Core directly to compile a body-only edit in
`Acme.Accounts.Core` from the repository root.

```sh
dotnet build example/src/Acme.Accounts.Core/Acme.Accounts.Core.csproj -c Release --no-restore
```

For packed builds, pass the same `-p:PortiaSmokePackageVersion=<version>` on every build. Build
the solution again before running a host or test project with `--no-build`, or when an edit
changes a public contract, project references, or package dependencies. Restart any running
host to load the rebuilt assemblies.

## Find the code

| Responsibility | Project |
| --- | --- |
| Commands, queries, events, and read models | `Acme.Accounts.Common` |
| Ownership, posting, authorization, and the balance projector | `Acme.Accounts.Core` |
| Fitz KV, PostgreSQL, and Cassie repositories | `Acme.Accounts.Adapters.{Fitz,Postgres,Cassie}` |
| Shared provider and feature configuration | `Acme.Accounts.Host` |
| HTTP, MCP, and worker entry points | `Acme.Accounts.Host.{Api,Mcp,Worker}` |

The hosts compose the same feature, storage, and bootstrap declarations. The worker calls
`AddWorkers()` to process events and initialize the PostgreSQL schema when selected. The API
and MCP can use read-only credentials for the PostgreSQL projection. For Cassie query hosts,
set `Accounts__CassieReadOnly=true` and grant read access to the provisioned model and metadata. [Application setup](../docs/application-setup.md)

## Try another path

- **MCP.** Run `dotnet run --project example/src/Acme.Accounts.Host.Mcp -c Release --no-build`.
  Connect at `http://127.0.0.1:5089/mcp` with the demo headers. Call `accounts.get_account`
  with `tenant` and `account_id`.
- **Startup recovery.** Start the hosts with Fitz stopped. The API and MCP return `503` on
  `/healthz` and `200` on `/livez`. Start Fitz within the launch profile's two-minute startup
  budget and watch readiness return `200` on the original processes.
- **Cassie.** Run `docker compose -f example/compose.yaml up -d fitz cassie`. Set
  `Accounts__ProjectionProvider=Cassie` and
  `ConnectionStrings__Cassie='Host=127.0.0.1;Port=5543;Database=postgres;Username=root;Password=portia-demo;SSL Mode=Disable'`
  on each host. The worker builds the declared repository version from Fitz. Reads return `503`
  until activation. [Versioned rebuilds](../docs/projection-rebuild-design.md)
- **Balance directory.** With Cassie selected, GET
  `/tenants/demo/accounts/balances?limit=2&includeTotal=true` or call `accounts.list_balances`
  with `{"tenant":"demo","page":{"limit":2,"includeTotal":true}}`. In Development, add
  `X-Demo-Balance-Directory: true` alongside the existing demo headers. The same query
  requires the `accounts.balance-directory` role and tenant membership. It lists the committed
  projection and accepts an exact nonnegative `minimum_balance_cents` filter. Continue with the
  response's `nextCursor` and retain the same filter. [Paging](../docs/http.md#forward-paging)
- **Fitz KV cutover.** Accounts declares its balance model version in the projector. When
  replacing a deployment whose readers select a fixed generation, remove those readers from
  routing and deploy the publication-aware API and MCP before starting a versioned worker.
  Fixed-generation readers continue to serve their original resource. The first versioned worker
  replays the retained Fitz source and publishes the initial generation. API and MCP return `503`
  until there is a compatible published generation.
  To rebuild the same shape, start a separate worker fleet with a higher numeric
  `Accounts__ProjectionGeneration` and a distinct `Fitz__ApplicationName`. The existing API and
  MCP hosts follow publication automatically. Keep retired resources while readers might still have
  their snapshots pinned.
  [Fitz KV publication](../docs/projectors-and-reactors.md#publish-a-side-by-side-generation)
- **PostgreSQL cutover.** Select PostgreSQL with `Accounts__ProjectionProvider=Postgres`
  and `ConnectionStrings__AccountsProjection`. The first worker builds the declared model and publishes
  its generation. To rebuild the same shape, start a separate worker fleet with a higher numeric
  `Accounts__ProjectionGeneration` and a distinct `Fitz__ApplicationName`. API and MCP hosts follow
  the published generation. A reader with an incompatible model returns retryable `503` until its
  deployed shape matches the published one. Keep the old generation's rows while readers may still
  hold a snapshot.
  [Projection versioning](../docs/projection-versioning-design.md#application-owned-relational-providers)
- **Withdrawals.** POST `{"withdrawal_id":"abcdefab-89ab-4cde-8fab-0123456789ac","amount_cents":125}`
  to `$account_url/withdrawals` with the same headers and JSON content type. The preflight returns
  `503` when freshness is uncertain and `409` when the observed balance is insufficient.
  Both withdrawals can pass preflight. The account ledger still refuses the later one if the
  first uses the available funds. A recorded refusal returns `409` on the first call and exact retries.
  [Withdrawal race test](test/Acme.Accounts.Core.Tests/TransactionFeatureTests.cs)
- **Read reuse and conditional requests.** Set `Accounts__ShareBalanceReads=true` to share
  overlapping loads. Each request still verifies the snapshot against Fitz. When the balance
  cache has no capacity for a read, the API returns HTTP 503 with `Portia-Transient` set to
  `true`. The caller can retry the same GET after a delay. Set
  `Accounts__BalanceConditionalRequests=true` on the API to enable weak ETags and `304`
  responses for verified balances. [Read reuse](../docs/agent-recipes.md#reuse-a-local-read)
- **Telemetry.** Run `docker compose -f example/compose.yaml up -d otel-collector`. Start the
  hosts with `OTEL_EXPORTER_OTLP_ENDPOINT=http://127.0.0.1:4317` and
  `OTEL_EXPORTER_OTLP_PROTOCOL=grpc`. Inspect traces, logs, and metrics with
  `docker compose -f example/compose.yaml logs otel-collector`.


### What settles an Accounts posting

The transaction owns up to two facts, one pending request and one accepted posting or refusal.
The tenant and transaction ID identify the request. The account, signed amount, and authenticated
actor must match on replay. Retry the same ID and terms if the response is lost. A pending
posting stays pending until its ledger outcome is confirmed and the transaction records it.
Use `GET $account_url/postings/{transaction_id}` with the same account authorization to read
the committed posting state and signed amount. A missing posting returns 404.
The Accounts worker reconciles pending intents from the durable ledger stream using the same
transaction ID and terms. A ledger refusal becomes a terminal fact. An incomplete attempt leaves
the reactor checkpoint available for retry. The worker saves that checkpoint synchronously to
Fitz KV at `Accounts:ReconciliationCheckpointRoute` (default `kv://portia/accounts/reconciliation`).
Exact caller retries can resume pending work even when new operations are paused.

The tenant, account, and statement period identify the ledger owner. It commits one opening
balance and at most 32 distinct decisions. A full period is immutable. Its closing balance opens
the next period. A new posting can start at the period suggested by the balance projection
after the ledger confirms that period opened. Opening a successor requires every predecessor
to have sealed. The intent records the starting period so a pending posting checks the same
history for its decision before moving to a successor. A lagging hint adds one bounded ledger
read per sealed period it trails. A missing or unconfirmed hint starts at zero. Keep every
period from the earliest unresolved starting point available. Intents recorded before period
routing also start at zero.

Independent credits and debits use the same owner because the withdrawal invariant depends on
both. Balances project the ledger's committed decisions and remain advisory.
An accepted terminal transaction event is evidence of posting completion.

For existing sample data, stop every previous Accounts writer before enabling the new writer.
The old writer does not participate in ledger settlement. The first period for a previously
opened account carries its initial balance from retained committed postings. Previously committed
transaction IDs still replay from their own stream. Keep that history available during adoption.
