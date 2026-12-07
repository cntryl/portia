# Rebuild a Cassie read model when its shape changes

A projector can rebuild its Cassie tables from committed Fitz events when you increase
its version. It takes the read model offline, recreates its tables with the current
schema, and resumes reads after replay reaches a recorded source position. The event
store remains the source of truth throughout the rebuild.

## Register the model

Use the same projector name, bound Fitz area or realm pattern, database, and owned table
names across versions. Declare the version on the repository and use that declaration in
its base constructor. Register the workload with provider-neutral `AddProjector` and set the
declared name and version explicitly. Its preparation callback creates the schema during replay.
The initial version also builds the model from events. Stop any old code that accesses the
tables outside this contract before adopting it for an existing model.

```csharp
public sealed class AccountBalances(CassieProjectionDatabase database)
    : CassieProjectionRepository(database, ProjectionVersion, ["account_balances"], CreateSchemaAsync),
        ICassieVersionedProjectionRepository
{
    public static CassieProjectionVersion ProjectionVersion { get; } = new("AccountBalances", 2);

    static async ValueTask CreateSchemaAsync(CassieProjectionSchema schema, CancellationToken ct)
    {
        await using var command = schema.CreateCommand("""
            CREATE TABLE account_balances (
                account_key TEXT PRIMARY KEY,
                balance_cents BIGINT NOT NULL
            )
            """);
        await command.ExecuteNonQueryAsync(ct);
    }
}
```

For a typed projector, supply its source pattern. Portia injects the repository that owns writes and
progress. The repository's declaration supplies the version and name. When the repository takes
only services in its constructor, use the default scoped registration.

```csharp
portia.AddProjector<AccountBalancesProjector, AccountBalances>(
    AccountBalances.ProjectionVersion.ComponentName,
    EventStreamPattern.ForPattern(tenant.Value, "ledger"),
    configure: options => options.Processing = new ProjectionRunOptions
    {
        Version = AccountBalances.ProjectionVersion.Version
    });
```

The Accounts example also needs the same bound pattern for its query path. Register a scoped factory
to supply that application value.

```csharp
var source = EventStreamPattern.ForPattern(tenant.Value, "ledger");
portia.Services.AddScoped(services =>
    new CassieAccountRepository(services.GetRequiredService<CassieProjectionDatabase>(), source));
portia.AddProjector<AccountProjector, CassieAccountRepository>(
    CassieAccountRepository.ProjectionVersion.ComponentName,
    source,
    configure: options => options.Processing = new ProjectionRunOptions
    {
        Version = CassieAccountRepository.ProjectionVersion.Version
    });
```

Declare only tables this projector owns exclusively. One bound source owns the table set.
Use a globally registered projector for a shared model, with tenant isolation enforced by
application keys, predicates, and authorization. A per-tenant projector that shares a table
with other tenants cannot use this table-level rebuild. For simultaneous serving models,
register a parallel projector with its own name, tables, and checkpoint. It can use the
same database or a separate one. [Choose a Cassie database per read model](cassie-projections.md#choose-a-database-per-read-model)

Use `CurrentProjectionKey` in model writes and `GetVersionedProjectionKey(pattern)`
when constructing query predicates. Run model queries through `ReadVersionedAsync` with
the same bound pattern and return its result to the caller. Materialize the query result
inside that callback. Portia checks readiness before the query and again before returning
its value. A read that overlaps a rebuild returns retryable `RequestError.Unavailable`,
even if Cassie resolves the query against the replacement table during the overlap.

## What commits and what callers see

1. Portia records the new version and its Fitz replay target. From that point readers of
   the previous version receive unavailable, and previous workers lose the right to commit.
2. Portia verifies retained source history through the recorded target. It drops just the
   owned tables and runs the schema callback. The table changes and preparation receipt
   commit in one Cassie transaction. If the transaction does not commit, its changes roll
   back. A retry observes a committed receipt and resumes without resetting the tables again.
3. The projector replays from the beginning, committing rows, source evidence, and its versioned checkpoint
   in the same transaction. Queries remain unavailable during replay. Once the checkpoint
   reaches the recorded target, Portia opens the model to reads and continues applying new events.

Missing source history or a failed projection keeps the model unavailable. Queries after
activation can still lag recent writes. Use the
[projection freshness contract](projectors-and-reactors.md#observe-freshness-for-an-advisory-read)
when a caller needs a sufficiently recent result. To restore an earlier shape, declare
that shape under a higher version.

The application owns the schema and the business decisions that use it. A rebuilt model is still
advisory for cross-aggregate decisions. The owning aggregate and the workflow remain responsible
for enforcing invariants and resolving authoritative outcomes.
[Validation authority](validation-authority.md)
### Existing version metadata

The generated `portia_versions_*` table name uses a lowercase hash. If a database still has the
uppercase form, Portia reports both names and declines to initialize that projection. Stop all
readers and workers that use the database, then use Cassie's `ALTER TABLE ... RENAME TO ...` to
rename the quoted old table to the reported lowercase name. Keep its rows, checkpoints and owned
read-model tables together. Run the updated applications before resuming traffic.
