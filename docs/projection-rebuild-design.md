# Rebuild a Cassie read model when its shape changes

A projector can rebuild its Cassie tables from committed Fitz events when you increase
its generation. It takes the read model offline, recreates its tables with the declared
schema, and resumes reads after replay reaches a recorded source position. The event
store remains the source of truth throughout the rebuild.

## Register the model

Keep the projector name, bound Fitz pattern, database, and owned table names stable
across versions. Declare the version and in-place rebuild strategy in the projector identity.
The adapter declares the owned tables and preparation callback. The
initial version also builds the model from committed events. Retire callers that access
the tables outside the versioned read contract before adopting it for an existing model.

```csharp
public sealed class AccountBalances(CassieProjectionDatabase database, ProjectorIdentity identity)
    : CassieProjectionStore(database, identity, ["account_balances"], CreateSchemaAsync),
        IAccountBalanceRows
{
    public const long SchemaVersion = 2;

    // IAccountBalanceRows methods use the active projection batch.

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

Shared setup declares the model version and generation for the adapter and worker. A reader uses its
model version to resolve the currently compatible serving generation.

```csharp
var source = EventStreamPattern.ForPattern(tenant.Value, "ledger");
var balance = new ProjectorIdentity("AccountBalances", source)
    .ForVersion(AccountBalances.SchemaVersion, ProjectionRebuildStrategy.InPlace);

services.AddScoped<IAccountBalanceRows>(scope =>
    new AccountBalances(scope.GetRequiredService<CassieProjectionDatabase>(), balance));
portia.AddProjector<AccountBalancesProjector, IAccountBalanceRows>(balance);
```

The worker validates the adapter's bound identity before accessing progress. A read host
can use `AddCassie(connectionString, readOnly: true)` after the writer provisions the
metadata. Grant the query credentials access to the metadata and model tables.

Declare only tables this projector owns exclusively. One bound source owns the table set.
Use a globally registered projector for a shared model, with tenant isolation enforced by
application keys, predicates, and authorization. The adapter takes a projector identity with a bound source pattern. A per-tenant projector that shares a table
with other tenants cannot use this table-level rebuild. For simultaneous serving models,
register a parallel projector with its own name, tables, and checkpoint. It can use the
same database or a separate one. [Choose a Cassie database per read model](cassie-projections.md#choose-a-database-per-read-model)

Use `GetBatchProjectionKey(batch)` in model writes and `GetProjectionKey(read.VersionedIdentity!)`
in raw query predicates inside the versioned read callback. Typed row and page reads use the pinned
identity automatically. Run model queries through `ReadVersionedAsync` and return its
result to the caller. Materialize the query result
inside that callback. Portia checks readiness before the query and again before returning
its value. A read that overlaps a rebuild returns retryable `RequestError.Unavailable`,
even if Cassie resolves the query against the replacement table during the overlap.

To roll back, declare the earlier shape with a generation greater than the last requested
generation. For example, `ForVersion(1, ProjectionRebuildStrategy.InPlace, generation: 3)`
replays shape 1 after generation 2. A generation is tied to its first declared shape.
Portia verifies the replay target and previous checkpoint against the retained source before
resetting the model, and verifies the committed replay evidence before publication.

## What commits and what callers see

1. Portia records the new version and its Fitz replay target. From that point readers of
   the previous version receive unavailable, and previous workers lose the right to commit.
2. Portia verifies retained source history through the recorded target. It drops just the
   owned tables and runs the schema callback. The table changes and preparation receipt
   commit in one Cassie transaction. If the transaction does not commit, its changes roll
   back. Portia makes up to four preparation attempts when a statement or commit returns
   `40001` and Cassie confirms rollback. Each attempt rechecks the fence and runs the
   schema callback in a fresh transaction. If Portia cannot confirm the outcome, the
   pass fails and a later pass checks the durable receipt before attempting another reset.
   A committed receipt lets that pass resume without resetting the tables again.
3. The projector replays from the beginning, committing rows, source evidence, and its
   versioned checkpoint in the same transaction. A resumed build checks its retained
   target before replaying more records. Each batch commits under the fence that opened it.
   Queries remain unavailable during replay.
4. Once replay reaches the target, Portia verifies the committed evidence and publishes the
   serving generation. A later pass checks that publication if the activation acknowledgment
   is lost. Once reads are available, the projector continues applying new events.

Missing source history or a failed projection keeps the model unavailable. Queries after
activation can still lag recent writes. Use the
[projection freshness contract](projectors-and-reactors.md#observe-freshness-for-an-advisory-read)
when a caller needs a sufficiently recent result.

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
