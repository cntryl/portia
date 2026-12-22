# Cassie projection stores

`Cntryl.Portia.Cassie` connects Portia projectors to Cassie's native SQL transactions through
`Cntryl.Cassie`. A store adapter owns persistence and queries. A read model is the simple data
contract returned by those queries. A projector applies committed events through an application
port that the adapter implements.

## Composition

Three roles keep Core free of the provider:

- **Ports (Core).** `IAccountProjectionRepository` declares what the projector writes.
  `IAccountProjectionView` lets the reader load the balance and checkpoint evidence.
- **Adapter (`Acme.Accounts.Adapters.Cassie`).** `Features/Accounts/Repositories/CassieAccountRepository.cs`
  derives from `CassieProjectionStore` and implements both ports. See
  [Data and store](#data-and-store).
- **Registration.** Core's feature file registers the projector. The adapter's hosting
  extension registers its concrete repository. Host composition supplies the identity,
  connects Cassie, and selects the read and write port bindings.

```csharp
var balance = CheckpointIdentity.ForVersion("AccountProjector",
    EventStreamPattern.ForPattern(tenant.Value, "ledger"), CassieAccountRepository.SchemaVersion);
services.AddCassieAccountRepositories(balance);
services.AddScoped<IAccountProjectionRepository>(scope => scope.GetRequiredService<CassieAccountRepository>());
services.AddScoped<IAccountProjectionView>(scope => scope.GetRequiredService<CassieAccountRepository>());

services.AddPortia()
    .AddAccountsFeature(tenant, configuration)
    .AddAccountProjection(balance) // The Core feature registers its typed projector.
    .AddCassie(connectionString)
    .AddFitz(configuration.GetSection("Fitz"));
```

`AddCassie` registers one native data source and `CassieProjectionDatabase`. The adapter
implements the application write port and `IProjectionStore`. Register the port as a scoped
service. Use `RequireCassieSchema` once for each unversioned application schema the host
requires. Startup rejects missing declarations, duplicate declarations, and dependency cycles.
Call `AddWorkers()` in the worker host.

For [versioned projections](projection-rebuild-design.md#register-the-model), create the identity
with `CheckpointIdentity.ForVersion` and pass it to the adapter and readers. The adapter
declares its schema version, owned tables, and preparation callback. For a query host using
read-only credentials, set `readOnly: true` on `AddCassie` and grant `SELECT` on the
pre-provisioned model and metadata. A worker that uses this database for projections
requires a writable configuration and rejects a read-only binding at startup.

Queries take a separate read port and use the same identity. A single adapter can implement
both ports and a host can substitute a different adapter for either capability. Exercise
the scoped writer against real Cassie with `CassieTestFixture`.
[Accounts composition](../example/src/Acme.Accounts.Host/Persistence/AccountsStorage.cs)

### Choose a database per read model

Each adapter receives a `CassieProjectionDatabase`. Its queries, projection writes, schema,
and checkpoint use that database. Two adapters can share a connection pool or each use a
pool with its own connection string. `Host` and `Port` select the server and `Database` selects
the database on that server.

For an application with multiple databases, compose the pools and adapters explicitly.
Keep one pool per destination for the life of the host. Register each adapter factory before its
store registration.

```csharp
RegisterReadDatabase(services, "accounts", accountsConnectionString);
RegisterReadDatabase(services, "reporting", reportingConnectionString);

services.AddScoped<IAccountProjectionRepository>(sp => new CassieAccountRepository(
    sp.GetRequiredKeyedService<CassieProjectionDatabase>("accounts")));
services.AddScoped<IReportingProjectionRepository>(sp => new CassieReportingRepository(
    sp.GetRequiredKeyedService<CassieProjectionDatabase>("reporting")));

services.AddPortia()
    .AddProjector<AccountProjector, IAccountProjectionRepository>(accountIdentity)
    .AddProjector<ReportingProjector, IReportingProjectionRepository>(reportingIdentity);

static void RegisterReadDatabase(IServiceCollection services, string name, string connectionString)
{
    services.AddKeyedSingleton<CassieDataSource>(name, (_, _) => new CassieDataSource(connectionString));
    services.AddKeyedSingleton<CassieProjectionDatabase>(name, (sp, key) =>
        new CassieProjectionDatabase(sp.GetRequiredKeyedService<CassieDataSource>(key)));
}
```

Each projector uses the adapter registered for its scoped write port. Versioned adapters
take the worker's bound identity. Query handlers take the read port for the model they need. Portia initializes checkpoint metadata
on first use for databases composed this way. Versioned models create their owned schema during
rebuild. For other models, run the application schema initializer against that model's database
before running its projector. Each projector commits within its own Cassie database.
An application query that combines results from separate databases owns its consistency policy.

Projection transactions use `CassieProjectionWritePolicy.CassieDefault` unless configured
otherwise. Cassie's write-ahead log is buffered, so a commit can be acknowledged before it is
durable; Cassie has no strict per-transaction durability. Select `Replayable` only when the source
events are retained and the application can recover from the Cassie checkpoint. For example:

```csharp
services.AddPortia().AddCassie(connectionString,
    writePolicy: CassieProjectionWritePolicy.Replayable);
```

The same policy is available on `CassieProjectionDatabase` and
`CassiePasswordProviderOptions.WritePolicy`. An explicit policy is transaction-local and
declared before projection writes.
After a loss, reload the recovered Cassie checkpoint and replay from the retained source;
an external offset that can outlive Cassie is not sufficient recovery authority. Keep the
projection unavailable if the source cannot be rewound far enough. The test kit does not
select replayable durability for applications.

Cassie's transaction outcome tells Portia whether a failed commit was rejected, acknowledged, or
unconfirmed. A retry reloads the native checkpoint before it runs any handlers. An acknowledged
commit establishes the progress Cassie reported under its configured durability policy.

The library creates its checkpoint table if it is missing. The table holds the cursor, revision,
and applied source event. Portia commits these with the projection writes and verifies the recorded
event before resuming. A missing or replaced event prevents progress. An incompatible table stops
startup with a `NotSupportedException` naming the table. To adopt the source-evidence format from
an older checkpoint schema, build into a fresh projection database and replay retained events.
Hosting stops when a projector is registered under a name other than the one its store adapter passes
to the base constructor.
### Shared startup schemas

Use the versioned `AddCassieSchema` overload for application DDL that several hosts can
run against the same database. Give the schema a stable SQL identifier and a positive
version. All hosts that manage the same objects use the same identifier and version.
Group objects that must change atomically under one identifier. Use different identifiers
for disjoint object groups, and declare dependencies in the registration when one group
requires another. Startup rejects missing, duplicate, or cyclic dependencies before
attempting schema preparation.

```csharp
services.AddPortia()
    .AddCassie(connectionString)
    .AddCassieSchema("account_balances", 1, InitializeAccountsAsync)
    .RequireCassieSchema("account_balances");

static async ValueTask InitializeAccountsAsync(CassieProjectionSchema schema, CancellationToken ct)
{
    await using var command = schema.CreateCommand("""
        CREATE TABLE IF NOT EXISTS account_balances (
            account_key TEXT PRIMARY KEY,
            balance_cents BIGINT NOT NULL
        )
        """);
    await command.ExecuteNonQueryAsync(ct);
}
```

Portia owns the transaction. Execute the schema SQL through the supplied context and
keep external effects outside the callback. One writer holds the preparation claim for
each schema. If the claim expires, a replacement can take over. The DDL and the fenced
readiness receipt commit together, so an old writer cannot publish its changes after
takeover. After an unconfirmed result, a new initialization reads the receipt before
attempting the callback again. Cassie may still report serialization conflicts while
creating the shared receipt table for the first time or applying independent catalog
changes. Portia rereads the claim and receipt after those conflicts.

Read-only hosts register the version they need and require read access to
`portia-schema-preparations` in addition to their projection tables and metadata.
They wait for the committed receipt within the startup deadline. A startup that requests
an older version than one already claimed or prepared fails, so roll out incompatible
schema changes with the affected readers and writers stopped.

The overload that receives an `IServiceProvider` runs deployment-managed initialization
in each writable host. Use it when the application owns coordination or can safely repeat
the callback. This overload can run application migration code through its scoped
services. Versioned projection rebuilds still use their own generation-specific
preparation receipt.

For Cassie AWS IAM authentication, omit `Password` and pass a
`CassiePasswordProviderOptions` instance to `AddCassie`. Set `ConnectionString`
and `PasswordProvider`. The callback receives the host service provider and the open
cancellation token. Resolve the credential provider from the host and pass the token to it. The callback can run
concurrently for new physical connections. Use certificate-verified TLS.

## Data and store

The read model carries data and has no persistence behavior:

```csharp
public sealed record AccountReadModel(Uuid AccountId, long BalanceCents);
```

The adapter owns SQL and implements the projector and read ports. It lives in
`Acme.Accounts.Adapters.Cassie` at `Features/Accounts/Repositories/CassieAccountRepository.cs`.
`CreateCommand` returns a `DbCommand` enlisted in the current batch transaction.
Dispose the command after use. Portia owns the connection and transaction, including commit,
rollback, and disposal. Adapter commands operate on projection data within that transaction.
`CurrentProjectionKey` identifies its component, bound stream pattern, and rebuild generation.
Native application keys and query predicates must include that scope. The library does not rewrite
application SQL or establish query authorization.

```csharp
// Core: Features/Accounts/Repositories
public interface IAccountProjectionRepository
{
    ValueTask<Result> OpenAsync(Uuid accountId, long balanceCents, CancellationToken ct);
    ValueTask<Result> ApplyPostingAsync(Uuid accountId, long amountCents, CancellationToken ct);
}

public interface IAccountReadRepository
{
    ValueTask<AccountReadModel?> GetAsync(TenantId tenant, Uuid accountId, CancellationToken ct);
}

// Acme.Accounts.Adapters.Cassie: Features/Accounts/Repositories/CassieAccountRepository.cs
public sealed class CassieAccountRepository(CassieProjectionDatabase database)
    : CassieProjectionStore(database, ProjectorName),
      IAccountProjectionRepository, IAccountReadRepository
{
    const string ProjectorName = AccountsPortiaExtensions.ProjectorName;

    public async ValueTask<Result> OpenAsync(Uuid accountId, long balanceCents, CancellationToken ct)
    {
        await using var command = CreateCommand(
            "INSERT INTO account_balances (account_key, balance_cents) VALUES (@key, @balance)");
        AddParameter(command, "key", CurrentProjectionKey + accountId);
        AddParameter(command, "balance", balanceCents);
        await command.ExecuteNonQueryAsync(ct);
        return Result.Success;
    }

    public async ValueTask<Result> ApplyPostingAsync(Uuid accountId, long amountCents, CancellationToken ct)
    {
        await using var command = CreateCommand(
            "UPDATE account_balances SET balance_cents = balance_cents + @amount WHERE account_key = @key");
        AddParameter(command, "key", CurrentProjectionKey + accountId);
        AddParameter(command, "amount", amountCents);
        return await command.ExecuteNonQueryAsync(ct) == 1
            ? Result.Success
            : RequestError.Validation("A posting was projected before its account was opened.");
    }

    public async ValueTask<AccountReadModel?> GetAsync(TenantId tenant, Uuid accountId, CancellationToken ct)
    {
        var identity = new CheckpointIdentity(ProjectorName, EventStreamPattern.ForPattern(tenant.Value, "ledger"));
        await using var read = await OpenReadAsync(ct);
        await using var command = read.CreateCommand("SELECT balance_cents FROM account_balances WHERE account_key = @key");
        AddParameter(command, "key", GetProjectionKey(identity) + accountId);
        var balance = await command.ExecuteScalarAsync(ct);
        return balance is null or DBNull ? null : new AccountReadModel(accountId, Convert.ToInt64(balance));
    }

    static void AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        _ = command.Parameters.Add(parameter);
    }
}
```

Import `System.Data.Common` for `DbCommand`. An adapter read inside an active batch uses `CreateCommand` so
it sees its own staged writes. `OpenReadAsync` starts a committed query-side read; a batch on that
adapter waits until the read is disposed, and opening a read while a batch is open is refused.
Misuse of this kind (reading through `OpenReadAsync` or writing through `CreateCommand` outside the
batch's lifetime, or overlapping batches on one adapter) throws `NotSupportedException`, which stops
the hosted worker without retries.

## Typed keyed rows

Declare each column with an application value accessor and, for a key column, a key accessor.
Bind the same column declarations in the typed row factory. The table validates its column bindings
when constructed. A composite key supplies an accessor for each key column. The table includes
the projection scope in its primary key and secondary indexes.

```csharp
static CassieProjectionTable<AccountReadModel, Uuid> CreateBalances()
{
    var account = CassieProjectionColumn<AccountReadModel, Uuid>.CreateMapped(
        "account_id", CassieProjectionColumnType.Uuid, static row => row.AccountId,
        static value => value.ToGuid(), static stored => Uuid.FromGuid(stored), static key => key);
    var balance = CassieProjectionColumn<AccountReadModel, Uuid>.Create(
        "balance_cents", CassieProjectionColumnType.BigInt, static row => row.BalanceCents);
    return new("account_balances", [account, balance], bindings =>
    {
        var readAccount = bindings.Read(account);
        var readBalance = bindings.Read(balance);
        return row => new AccountReadModel(readAccount(row), readBalance(row));
    });
}
```

Use `CreateMapped` to supply both conversion directions where storage differs from the
application type. For nullable columns, use a value type that can represent null. Both
conversions run only for non-null values.

Call `schema.CreateTableAsync(Balances, ct)` from the versioned constructor's preparation callback. Within a batch,
`UpsertRowAsync` replaces the row and `DeleteRowAsync` removes its key, in the same transaction
as the checkpoint. Use `ReadStagedRowAsync` or `ReadStagedRowsAsync` to see staged writes. Bulk
`UpsertRowsAsync` uses the same stored column mappings and lets the last row for a stored key win.
Cassie groups these operations into bounded commands within the active transaction. Committed reads
take an explicit checkpoint identity and a read session from the same adapter. For a versioned
table, materialize the result inside a `ReadVersionedAsync` callback and use
`GetVersionedProjectionIdentity` to address that version.
`ReadVersionedRowAsync` and `ReadVersionedPageAsync` handle ordinary typed queries when the
adapter constructor receives a bound read pattern. They use the same readiness checks
as `ReadVersionedAsync`. Use `Result<T>.Map` to transform successful rows or pages while
preserving an unavailable or validation result.
`ReadRowAsync` returns null for an absent key. `ReadRowsAsync` returns the rows found for distinct
keys without preserving input order. Large lookups may span several committed reads. Use the
same adapter's native SQL commands for custom queries or operations.

For a SQL join across versioned projections, pass the other stores as `dependsOn` to
`ReadVersionedAsync(query, dependsOn, ct)`. Inject stores that share the same `CassieProjectionDatabase`
and bind each to the version the query expects. Cassie checks all selected stores together before
running the query and again before accepting the materialized result. A missing, rebuilding, or
superseded dependency returns retryable `Unavailable`, even if the new version is already active.
The application query adapter owns the join. Workflows that depend on the result for a business
decision still obtain authoritative outcomes from the participating aggregates.

Use `ReadVersionedSnapshotAsync` for an advisory check that needs both a typed model and freshness
evidence. Pass the returned `Result<ProjectionSnapshot<TRow?>>` directly to
`ProjectionFreshnessObserver.ObserveAsync` to compare its captured checkpoint to the live source.
The read can succeed with an absent row. A superseded or rebuilding version returns retryable
unavailability. The application owns the business decision that uses the observation.
[Accounts Cassie store adapter](../example/src/Acme.Accounts.Adapters.Cassie/Features/Accounts/Repositories/CassieAccountRepository.cs) ·
[Validation authority](validation-authority.md)

### Confirm a committed Accounts posting

Accounts accepts a deposit with a caller-supplied posting ID. Its authoritative balance-period
stream records the accepted `BalanceSettled` decision with that ID, account, period, and amount.
The transaction stream separately records the terminal `TransactionPosted` outcome. A successful
submission or a posting status of `Accepted` can precede the balance projection applying the
settlement.

To confirm a specific deposit in the Cassie balance model, capture the accepted settlement's
`DomainEventPosition` from the committed record. Read the account through
`IAccountProjectionView.ReadAsync` with the intended tenant and generation. Confirm that the
row belongs to that account and that its `History.Latest` equals the settlement's stream, offset,
and event ID. The typed row and projection checkpoint are captured in the same read. The
checkpoint and its source can also advance because another account changed. Even a caught-up
pattern or an unrelated row with the expected balance cannot supply this row-level evidence.
[Hosted Accounts qualification](../example/test/Acme.Accounts.Functional.Tests/AccountHostTests.CassieWriteVisibility.cs)

Treat a row that is behind, or a generation that is rebuilding or superseded, as retryable
`Unavailable`. A later posting to the same account replaces `History.Latest`, so proof that must
survive later writes needs a separately retained applied marker. Ordinary balance reads keep their
eventually consistent contract, and the ledger remains the authority for posting decisions.

## Page typed rows

Use `ReadPageAsync` with a committed read session, a typed table, its projection identity, and a
`CassieProjectionPageOptions`. Specify the order using distinct, non-nullable columns and include
all of the table's logical key columns. Add further sort columns before the key for views such
as newest first. Provide any additional SQL predicate as application code and bind its values through
`parameters`. Page sizes are 1 through 200. Parameter names must be unique regardless of case.
`scope` and every name beginning with `page_` are reserved. Use `PageRequest` on a transported
query to validate its paging controls before the handler runs.

```csharp
var page = await ReadPageAsync(read, Balances, identity,
    new CassieProjectionPageOptions(
        [new("balance_cents", descending: true), new("account_id")],
        request.Page,
        filter: "balance_cents >= @minimum",
        parameters: new Dictionary<string, object?> { ["minimum"] = minimumBalance }), ct);
return page.Map(result => result.ToPage(row => row.Balance));
```

Return the successful page's `NextCursor` to continue the same query. The cursor binds to the
projection scope, table, filter values, and ordering. A malformed cursor or a cursor for another
query returns a validation error. Portia reads continuation values from the database row used by the sort. With
`includeTotal`, the count describes all matching rows in a separate committed read.
A concurrent write can make that count differ from the state observed by the page.
[Accounts balance directory](../example/src/Acme.Accounts.Adapters.Cassie/Features/Accounts/Repositories/CassieAccountRepository.cs)

## Bulk writes

Use the adapter's protected `BulkCopyAsync` for batches of inserts. It accepts typed sequences,
asynchronous sequences, and `DataTable` rows. COPY uses the active projection transaction, so Cassie
commits or rolls back the rows and the checkpoint together. Include `CurrentProjectionKey` in each
scoped row, as for individual writes.

```csharp
public Task<int> InsertBalancesAsync(IEnumerable<AccountReadModel> rows, CancellationToken ct)
{
    var key = CurrentProjectionKey;
    return BulkCopyAsync("account_balances", rows,
        [("account_key", row => key + row.AccountId), ("balance_cents", row => row.BalanceCents)], ct);
}
```

## Diagnostics and connection options

For database spans and metrics, reference `Cntryl.Cassie.DependencyInjection` and import its
namespace. Register Cassie's instrumentation alongside Portia's and configure exporters in the
application host.

```csharp
services.AddOpenTelemetry()
    .WithPortia()
    .WithTracing(tracing => tracing.AddCassieInstrumentation())
    .WithMetrics(metrics => metrics.AddCassieInstrumentation());
```

The connection string passed to `AddCassie` accepts `Trace Context=true` for W3C propagation and
`Include Query Text=true` for sanitized SQL on sampled spans. Use `Protocol Version=3.2` when the
server supports pgwire 3.2. Cassie defaults to pgwire 3.0 and leaves propagation and query text off
unless enabled.

## Typed projector

These handlers use the ledger's `AccountOpened` and `TransactionPosted` events. Register
their stable discriminators and source-generated JSON roots as for any other Portia events.

```csharp
public sealed class AccountProjector(IAccountProjectionRepository accounts)
    : IProjectorHandler<AccountOpened>, IProjectorHandler<TransactionPosted>
{
    public ValueTask<Result> HandleAsync(IProjectorContext<AccountOpened> context, CancellationToken ct) =>
        accounts.OpenAsync(context.Trigger.Metadata.AggregateId, 0, ct);

    public ValueTask<Result> HandleAsync(IProjectorContext<TransactionPosted> context, CancellationToken ct) =>
        accounts.ApplyPostingAsync(context.Trigger.AccountId, context.Trigger.AmountCents, ct);
}
```

Portia begins the transaction, dispatches events in source order, commits model changes and the
opaque source cursor together, then disposes the batch. Failed results prevent commit. Permanent
results stop the hosted worker; transient results receive bounded retries in fresh scopes after
loading authoritative progress. Thrown database exceptions use the provider's transient
classification. Other failures retain the diagnostics described in
[projectors and reactors](projectors-and-reactors.md#results-and-failure-recovery).

## Validation authority

Cassie read models support advisory cross-aggregate checks. They can reject predictable failures
early, but even a successful fresh read cannot establish a cross-aggregate invariant. The owning
aggregate must enforce its local invariant, and choreography must obtain authoritative participant
outcomes for the cross-aggregate business requirement. Resolve negative outcomes through explicit
rejection, compensation, or intervention. A successful advisory check never removes this obligation;
see [validation authority](validation-authority.md).

## Supported boundary

The integration tests exercise the published client and `cassie:latest` image from `compose.yaml`, including SQL model
and checkpoint atomicity, rollback, stale writers, tenant/pattern/generation isolation, adapter
recreation, and hosted retry and permanent-failure handling. See
[the integration test setup](../CONTRIBUTING.md) to run them.

Rebuild IDs select isolated data and checkpoints. Query code can explicitly address a ready
side-by-side candidate before routing application reads to it.
Ordinary queries read committed projection data and are eventually consistent with Fitz.

For an automatically rebuilt schema, pass the same `CheckpointIdentity.ForVersion` value to
the worker and the versioned adapter. The application declares the schema version, supplies
the owned tables and preparation callback, and routes queries through the versioned read callback. See [versioned rebuilds](projection-rebuild-design.md).

### Native index visibility

The [index visibility integration test](../test/Portia.Cassie.Tests/Cassie/CassieProjectionIntegrationTests.IndexVisibility.cs)
projects two committed Fitz events through the normal Cassie repository batch. A separate
connection first reads the versioned SQL receipt with its checkpoint and exact source event, then
runs the query below while projector progress is paused. Each returned row carries the originating
event ID and generation as a witness. A rejected batch keeps the preceding receipt and query
result. During side-by-side replay, the candidate returns retryable unavailability until it reaches
the captured target. The serving identity remains readable from its own data.

| Family | Query and prerequisites |
| --- | --- |
| SQL control | Scoped primary-key lookup in the typed receipt table. |
| Graph | Anchored `GRAPH_TABLE` traversal over a declared property graph, with a secondary index on the edge source key. |
| Time-series | Scoped range on a table indexed `USING time_series`, with a one-hour bucket and a scope partition. |
| Vector | L2 nearest neighbor on explicit `vector(3)` values. Enable the `vector` extension. |

The test requires each native query to return the committed event and generation within five seconds
of its SQL receipt. That bound is a test deadline, not a freshness guarantee, and the test does not
check which access path Cassie chose.
Applications should treat native index freshness as advisory and use the versioned SQL snapshot
when they need the transaction's exact source evidence.
