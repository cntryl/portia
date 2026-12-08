# Cassie projection repositories

`Cntryl.Portia.Cassie` connects Portia projectors to Cassie's native SQL transactions through
`Cntryl.Cassie`. A repository owns persistence and queries. A read model is the simple data
contract returned by those queries. A projector applies committed events through the repository.

## Composition

```csharp
services.AddSingleton<ITenantDirectory>(new FixedTenantDirectory(new TenantId("demo")));
services.AddPortia()
    .AddCassie(connectionString)
    .AddCassieSchema("accounts", InitializeAccountsAsync)
    .AddCassieProjectionStore<IAccountProjectionRepository, AccountRepository>(
        AccountRepository.ProjectorName, "accounts")
    .AddProjector<AccountProjector>(
        AccountRepository.ProjectorName,
        EventStreamPattern.ForTenant("ledger"))
    .AddFitz(configuration.GetSection("Fitz"))
    .AddWorkers();
```

`AddCassie` registers one shared native data source and `CassieProjectionDatabase`.
`AddCassieProjectionStore<TPort, TRepository>` registers the selected scoped repository behind an
application port and as the projector's `IProjectionStore`. Standard
`AddProjector<TProjector>` then registers the workload without naming its provider. For an
application-owned schema, startup rejects missing schemas, duplicate schema registrations, and
dependency cycles.
Pass a workload scope when the projector derives from `Projector` and declares its own source.
For versioned models, use the repository's schema callback and
[versioned registration](projection-rebuild-design.md#register-the-model).

Supply a scoped factory when the repository needs constructor values from application composition,
such as a bound read pattern. Register the factory before composing the store. The store
registration reuses that scoped instance for the application port and the checkpointed batch.

Keep schema registration beside projector registration and exercise the projector against
`CassieTestFixture`.
Queries can inject `AccountRepository` directly. Define and register a narrow application port
when a handler or test needs to select its implementation.

```csharp
services.AddScoped<IAccountReadRepository>(
    static services => services.GetRequiredService<AccountRepository>());
```

A query port describes what its callers read. A projector's port describes what it needs to read
or write during a batch. The real repository can implement both ports. Portia injects the selected
scoped repository into the projector and opens and commits its batches as an `IProjectionStore`. See the
[Accounts projection registration](../example/src/Acme.Accounts.Core/Features/Accounts/AccountsPortiaExtensions.cs).

### Choose a database per read model

Each repository receives a `CassieProjectionDatabase`. Its queries, projection writes, schema,
and checkpoint use that database. Two repositories can share a connection pool or each use a
pool with its own connection string. `Host` and `Port` select the server and `Database` selects
the database on that server.

For an application with multiple databases, compose the pools and repositories explicitly.
Keep one pool per destination for the life of the host.

```csharp
RegisterReadDatabase(services, "accounts", accountsConnectionString);
RegisterReadDatabase(services, "reporting", reportingConnectionString);

services.AddScoped(sp => new AccountRepository(
    sp.GetRequiredKeyedService<CassieProjectionDatabase>("accounts")));
services.AddScoped(sp => new ReportingRepository(
    sp.GetRequiredKeyedService<CassieProjectionDatabase>("reporting")));

static void RegisterReadDatabase(IServiceCollection services, string name, string connectionString)
{
    services.AddKeyedSingleton<CassieDataSource>(name, (_, _) => new CassieDataSource(connectionString));
    services.AddKeyedSingleton<CassieProjectionDatabase>(name, (sp, key) =>
        new CassieProjectionDatabase(sp.GetRequiredKeyedService<CassieDataSource>(key)));
}
```

Bind each projector to its scoped repository with `AddCassieProjectionStore`. Versioned
repositories declare their component name and version, and the store registration supplies both
to the provider-neutral `AddProjector` workload. Query
handlers inject the repository for the model they need. Portia initializes checkpoint metadata
on first use for databases composed this way. Versioned models create their owned schema during
rebuild. For other models, run the application schema initializer against that model's database
before running its projector. Each projector commits within its own Cassie database.
An application query that combines results from separate databases owns its consistency policy.

### Upgrade to 0.19.0 from earlier releases

Earlier releases let a base-class projector omit the schema name.

```csharp
portia.AddCassieProjectionStore<IAccountProjectionRepository, AccountRepository>(
    AccountRepository.ProjectorName, "accounts");
portia.AddProjector<AccountProjector>(
    AccountRepository.ProjectorName, EventStreamPattern.ForTenant("ledger"));
```

In 0.19.0, register the application's initializer and pass its stable name.

```csharp
portia.AddCassieSchema("accounts", InitializeAccountsAsync);
portia.AddCassieProjectionStore<IAccountProjectionRepository, AccountRepository>();
portia.AddProjector<AccountProjector>(
    AccountRepository.ProjectorName, EventStreamPattern.ForTenant("ledger"));
```

Reuse an existing initializer when several projectors share a schema. The name and SQL belong to
the application. For fixture changes after 0.19.0, see the
[testing guide](testing.md#set-up-the-test-projects) and [changelog](../CHANGELOG.md#0200).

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
Hosting stops when a projector is registered under a name other than the one its repository passes
to the base constructor.
Register application-owned initialization with `AddCassieSchema` and associate each Cassie
projector with its schema name. The initialization callback receives a scoped service provider
and a cancellation token. It can run the application's migration code through the registered
`CassieDataSource`; Portia cannot infer the SQL from a projector. List shared schema names as
dependencies after the callback. Startup rejects missing, duplicate, or cyclic registrations
before connecting, then initializes dependencies before their dependents, once per service
provider. If initialization fails, a later call retries the plan, so callbacks must tolerate being run again
after an earlier callback succeeded. Await initialization and stop application work before disposing
the host or its service provider. For example, the account initializer creates this native Cassie
table:

```sql
CREATE TABLE account_balances (
    account_key TEXT PRIMARY KEY,
    balance_cents BIGINT NOT NULL
);
```

One initializer for that schema is:

```csharp
static async ValueTask InitializeAccountsAsync(IServiceProvider services, CancellationToken ct)
{
    var source = services.GetRequiredService<CassieDataSource>();
    await using var connection = await source.OpenConnectionAsync(ct);
    await using var command = connection.CreateCommand();
    command.CommandText = """
        CREATE TABLE IF NOT EXISTS account_balances (
            account_key TEXT PRIMARY KEY,
            balance_cents BIGINT NOT NULL
        )
        """;
    await command.ExecuteNonQueryAsync(ct);
}
```

For Cassie AWS IAM authentication, omit `Password` and pass a
`CassiePasswordProviderOptions` instance to `AddCassie`. Set `ConnectionString`
and `PasswordProvider`. The callback receives the host service provider and the open
cancellation token. Resolve the credential provider from the host and pass the token to it. The callback can run
concurrently for new physical connections. Use certificate-verified TLS.

## Data and repository

The read model carries data and has no persistence behavior:

```csharp
public sealed record AccountReadModel(Uuid AccountId, long BalanceCents);
```

The repository owns SQL. `CreateCommand` returns a `DbCommand` enlisted in the current batch transaction.
Dispose the command after use. Portia owns the connection and transaction, including commit,
rollback, and disposal. Repository commands operate on projection data within that transaction.
`CurrentProjectionKey` identifies its component, bound stream pattern, and rebuild generation.
Native application keys and query predicates must include that scope. The library does not rewrite
application SQL or establish query authorization.

```csharp
public sealed class AccountRepository(CassieProjectionDatabase database)
    : CassieProjectionRepository(database, ProjectorName)
{
    public const string ProjectorName = "AccountProjector";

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

Import `System.Data.Common` for `DbCommand`. A repository read inside an active batch uses `CreateCommand` so
it sees its own staged writes. `OpenReadAsync` starts a committed query-side read; a batch on that
repository waits until the read is disposed, and opening a read while a batch is open is refused.
Misuse of this kind (reading through `OpenReadAsync` or writing through `CreateCommand` outside the
batch's lifetime, or overlapping batches on one repository) throws `NotSupportedException`, which stops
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
take an explicit checkpoint identity and a read session from the same repository. For a versioned
table, materialize the result inside a `ReadVersionedAsync` callback and use
`GetVersionedProjectionIdentity` to address that version.
`ReadVersionedRowAsync` and `ReadVersionedPageAsync` handle ordinary typed queries when the
repository constructor receives a bound read pattern. They use the same readiness checks
as `ReadVersionedAsync`. Use `Result<T>.Map` to transform successful rows or pages while
preserving an unavailable or validation result.
`ReadRowAsync` returns null for an absent key. `ReadRowsAsync` returns the rows found for distinct
keys without preserving input order. Large lookups may span several committed reads. Use the
same repository's native SQL commands for custom queries or operations.

Use `ReadVersionedSnapshotAsync` for an advisory check that needs both a typed model and freshness
evidence. Pass the returned `Result<ProjectionSnapshot<TRow?>>` directly to
`ProjectionFreshnessObserver.ObserveAsync` to compare its captured checkpoint to the live source.
The read can succeed with an absent row. A superseded or rebuilding version returns retryable
unavailability. The application owns the business decision that uses the observation.
[Accounts Cassie repository](../example/src/Acme.Accounts.Core.Cassie/Features/Accounts/Repositories/CassieAccountRepository.cs) ·
[Validation authority](validation-authority.md)

## Page typed rows

Use `ReadPageAsync` with a committed read session, a typed table, its projection identity, and a
`CassieProjectionPageOptions`. Specify the order using distinct, non-nullable columns and include
all of the table's logical key columns. Add further sort columns before the key for views such
as newest first. Provide any additional SQL predicate as application code and bind its values through
`parameters`. Page sizes are 1 through 200. Parameter names must be unique regardless of case.
`scope` and every name beginning with `page_` are reserved. The options constructor rejects these
names and out-of-range page sizes. Validate a caller-supplied page size before constructing options.

```csharp
var page = await ReadPageAsync(read, Balances, identity,
    new CassieProjectionPageOptions(
        [new("balance_cents", descending: true), new("account_id")],
        limit: 30,
        cursor: continuation,
        filter: "balance_cents >= @minimum",
        parameters: new Dictionary<string, object?> { ["minimum"] = minimumBalance }), ct);
```

Return the successful page's `NextCursor` to continue the same query. The cursor binds to the
projection scope, table, filter values, and ordering. A malformed cursor or a cursor for another
query returns a validation error. Portia reads continuation values from the database row used by the sort. With
`includeTotal`, the count describes all matching rows in a separate committed read.
A concurrent write can make that count differ from the state observed by the page.

## Bulk writes

Use the repository's protected `BulkCopyAsync` for batches of inserts. It accepts typed sequences,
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
public sealed class AccountProjector(AccountRepository accounts)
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
and checkpoint atomicity, rollback, stale writers, tenant/pattern/generation isolation, repository
recreation, and hosted retry and permanent-failure handling. See
[the integration test setup](../CONTRIBUTING.md) to run them.

Rebuild IDs select isolated data and checkpoints; query code can explicitly address a candidate
identity to preview it. Read-your-writes fences, crash/restart durability, and graph, time-series,
and vector index visibility remain separate delivery gates.
Ordinary queries read committed projection data and are eventually consistent with Fitz.

For an automatically rebuilt schema, use the versioned repository constructor and set
`ProjectionRunOptions.Version` on the workload. The application supplies the owned tables
and their current schema and routes queries through the versioned read callback. See [versioned rebuilds](projection-rebuild-design.md).
