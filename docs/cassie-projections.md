# Cassie projection repositories

`Cntryl.Portia.Cassie` connects Portia projectors to Cassie's native SQL transactions through
`Cntryl.Cassie`. A repository owns persistence and queries. A read model is the simple data
contract returned by those queries. A projector applies committed events through the repository.

## Composition

```csharp
services.AddSingleton<ITenantDirectory>(new FixedTenantDirectory(new TenantId("demo")));
services.AddPortia()
    .AddCassie(connectionString)
    .AddCassieSchema("accounts", "v1", InitializeAccountsAsync)
    .AddCassieProjection<AccountProjector, AccountRepository>(
        AccountRepository.ProjectorName, WorkloadScope.PerTenant, "accounts")
    .AddFitz(configuration.GetSection("Fitz"))
    .AddWorkers();
```

`AddCassie` registers one shared native data source and `CassieProjectionDatabase`.
`AddCassieProjection` resolves the scoped projector and opens its declared store.
Queries can inject `AccountRepository` directly. Forward a query interface to that scoped instance
when the application needs one; query interfaces need no checkpoint or transaction methods.

Projection transactions use `CassieProjectionWritePolicy.CassieDefault` unless configured
otherwise. This preserves the Cassie server's configured behavior, which can acknowledge
cloud writes before background durability completes. Select `Strict` for synchronous local
or strict cloud acknowledgement, or select `Replayable` only when the source events are
retained and the application can recover from the Cassie checkpoint. For example:

```csharp
services.AddPortia().AddCassie(connectionString,
    writePolicy: CassieProjectionWritePolicy.Replayable);
```

The same policy is available on `CassieProjectionDatabase` and
`CassiePasswordProviderOptions.WritePolicy`. Explicit policies are transaction-local and
declared before projection writes. Cassie can promote mixed effects to strict durability.
After a loss, reload the recovered Cassie checkpoint and replay from the retained source;
an external offset that can outlive Cassie is not sufficient recovery authority. Keep the
projection unavailable if the source cannot be rewound far enough. The test kit does not
select replayable durability for applications.

The library creates its checkpoint table if it is missing, and a hosted application verifies the table
while the host starts. An existing table with a different schema stops the host with a
`NotSupportedException` naming the table, and an unreachable Cassie server also fails startup. Hosting stops when a
projector is registered under a name other than the one its repository passes to the base constructor.
Register application-owned initialization with `AddCassieSchema` and associate each Cassie
projector with its schema name. The initialization callback receives a scoped service provider
and a cancellation token. It can run the application's migration code through the registered
`CassieDataSource`; Portia cannot infer the SQL from a projector. List shared schema names as
dependencies after the callback. The explicit contract identity must change when the schema or
any configuration used by the callback changes; the framework cannot infer configuration read
from the service provider. Startup rejects missing, duplicate, or cyclic registrations
before connecting, then initializes dependencies before their dependents. Test provisioning can
call `InitializeCassieSchemasAsync` on the same application service provider. Concurrent calls
share initialization through `CassieSchemaInitializationCoordinator`. A successful plan runs
only once for that coordinator, including across providers that explicitly register the same
coordinator instance. Each provider must use the same connection string, checkpoint table,
schema contract identities, callback delegates, and dependencies; a mismatch fails instead of
reusing the result. Only a successful plan binds the coordinator; after a failed attempt a
corrected plan can initialize through it.
The coordinator is valid only while the initialized schema remains intact. After recreating
the database, restoring different state, or otherwise losing that guarantee, stop its users,
create a new coordinator, and initialize the schema again before starting workers.
If initialization fails, a later call retries the plan, so callbacks must tolerate being run again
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

The repository owns SQL. `CreateCommand` enlists updates in the current batch transaction;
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
        command.Parameters.Add(new CassieParameter { ParameterName = "key", Value = CurrentProjectionKey + accountId });
        command.Parameters.Add(new CassieParameter { ParameterName = "balance", Value = balanceCents });
        await command.ExecuteNonQueryAsync(ct);
        return Result.Success;
    }

    public async ValueTask<Result> ApplyDepositAsync(Uuid accountId, long amountCents, CancellationToken ct)
    {
        await using var command = CreateCommand(
            "UPDATE account_balances SET balance_cents = balance_cents + @amount WHERE account_key = @key");
        command.Parameters.Add(new CassieParameter { ParameterName = "key", Value = CurrentProjectionKey + accountId });
        command.Parameters.Add(new CassieParameter { ParameterName = "amount", Value = amountCents });
        return await command.ExecuteNonQueryAsync(ct) == 1
            ? Result.Success
            : RequestError.Validation("A deposit was projected before its account was opened.");
    }

    public async ValueTask<AccountReadModel?> GetAsync(TenantId tenant, Uuid accountId, CancellationToken ct)
    {
        var identity = new CheckpointIdentity(ProjectorName, EventStreamPattern.ForPattern(tenant.Value, "accounts"));
        await using var read = await OpenReadAsync(ct);
        await using var command = read.CreateCommand("SELECT balance_cents FROM account_balances WHERE account_key = @key");
        command.Parameters.Add(new CassieParameter { ParameterName = "key", Value = GetProjectionKey(identity) + accountId });
        var balance = await command.ExecuteScalarAsync(ct);
        return balance is null or DBNull ? null : new AccountReadModel(accountId, Convert.ToInt64(balance));
    }
}
```

Import `Cntryl.Cassie.Commands` for `CassieParameter`, alongside the ordinary Portia, System,
threading, and task namespaces. A repository read inside an active batch uses `CreateCommand` so
it sees its own staged writes. `OpenReadAsync` starts a committed query-side read; a batch on that
repository waits until the read is disposed, and opening a read while a batch is open is refused.
Misuse of this kind (reading through `OpenReadAsync` or writing through `CreateCommand` outside the
batch's lifetime, or overlapping batches on one repository) throws `NotSupportedException`, which stops
the hosted worker without retries.

## Typed projector

These handlers use the Account feature's `AccountOpened` and `FundsDeposited` events. Register
their stable discriminators and source-generated JSON roots as for any other Portia events.

```csharp
public sealed class AccountProjector(AccountRepository accounts)
    : IProjectorHandler<AccountOpened>, IProjectorHandler<FundsDeposited>
{
    public IProjectionStore Store => accounts;

    public ValueTask<Result> HandleAsync(IProjectorContext<AccountOpened> context, CancellationToken ct) =>
        accounts.OpenAsync(context.Trigger.Metadata.AggregateId, context.Trigger.InitialBalanceCents, ct);

    public ValueTask<Result> HandleAsync(IProjectorContext<FundsDeposited> context, CancellationToken ct) =>
        accounts.ApplyDepositAsync(context.Trigger.Metadata.AggregateId, context.Trigger.AmountCents, ct);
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
identity to preview it. Automatic generation promotion, read-your-writes fences, crash/restart
durability, and graph, time-series, and vector index visibility remain separate delivery gates.
Ordinary queries read committed projection data and are eventually consistent with Fitz.
