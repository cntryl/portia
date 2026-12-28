using Cntryl.Cassie;
using Cntryl.Cassie.Connection;
using static Cntryl.Portia.CassieProjectionStore;

namespace Cntryl.Portia;

// The lease coordinates contenders. Only the row written in the DDL transaction grants readiness.
static class CassieManagedSchemaPreparation
{
    static readonly TimeSpan ClaimDuration = TimeSpan.FromSeconds(30);
    static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    internal static async ValueTask PrepareAsync(
        CassieProjectionDatabase database,
        string name,
        CassieManagedSchema schema,
        TimeProvider clock,
        CancellationToken ct
    )
    {
        _ = database.GetOwnedTableIdentifier(name);
        await PrepareCoreAsync(database, name, schema, clock, verifyMetadataTable: false, ct).ConfigureAwait(false);
    }

    internal static ValueTask PrepareMetadataAsync(
        CassieProjectionDatabase database,
        string table,
        string sql,
        CancellationToken ct
    ) => PrepareCoreAsync(database, table, new CassieManagedSchema(1, async (schema, token) =>
    {
        await using var command = schema.CreateCommand(sql);
        _ = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }), TimeProvider.System, verifyMetadataTable: true, ct);

    static async ValueTask PrepareCoreAsync(
        CassieProjectionDatabase database,
        string name,
        CassieManagedSchema schema,
        TimeProvider clock,
        bool verifyMetadataTable,
        CancellationToken ct
    )
    {
        var owner = Uuid.CreateVersion4().ToString();

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                if (await CheckOrPrepareAsync(database, name, schema, owner, clock, verifyMetadataTable, ct)
                    .ConfigureAwait(false))
                {
                    return;
                }
            }
            catch (CassieException error) when (error.SqlState == "40001" ||
                database.ReadOnly && error.SqlState == "42P01")
            {
                // Reload the receipt before running DDL again after contention or a failed commit.
            }

            await Task.Delay(PollInterval, clock, ct).ConfigureAwait(false);
        }
    }

    static async ValueTask<bool> CheckOrPrepareAsync(
        CassieProjectionDatabase database,
        string name,
        CassieManagedSchema schema,
        string owner,
        TimeProvider clock,
        bool verifyMetadataTable,
        CancellationToken ct
    )
    {
        await using var connection = await database.DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);

        Receipt state;

        try
        {
            state = await ObserveAsync(connection, name, ct).ConfigureAwait(false);
        }
        catch (CassieException error) when (!database.ReadOnly && error.SqlState == "42P01")
        {
            await using var catalog = Command(connection, null,
                $"""
                CREATE TABLE IF NOT EXISTS {CassieProjectionDatabase.SchemaPreparations}
                (name TEXT PRIMARY KEY, fence BIGINT NOT NULL, requested BIGINT NOT NULL,
                 prepared BIGINT NOT NULL, owner TEXT NOT NULL, expires BIGINT NOT NULL)
                """);
            _ = await catalog.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            // Another writer may have created the table and claimed this schema in the meantime.
            state = await ObserveAsync(connection, name, ct).ConfigureAwait(false);
        }

        if (state.Requested > schema.Version)
            throw new InvalidOperationException($"Cassie schema '{name}' requires a newer application schema version.");

        // Framework metadata can be removed without removing the receipt table.
        if (state.Prepared == schema.Version &&
            (!verifyMetadataTable || await MetadataTableExistsAsync(connection, name, ct).ConfigureAwait(false)))
        {
            return true;
        }

        if (database.ReadOnly)
            return false;

        var now = clock.GetUtcNow();

        if (state.Owner.Length != 0 && state.Expires > now.UtcTicks)
        {
            if (state.Owner == owner)
                return await CommitAsync(connection, name, schema, state, ct).ConfigureAwait(false);

            return false;
        }

        if (state.Fence == 0)
        {
            await using var seed = Command(connection, null,
                $"""
                    INSERT INTO {CassieProjectionDatabase.SchemaPreparations}
                    (name, fence, requested, prepared, owner, expires) VALUES (@name, 0, 0, 0, '', 0)
                    ON CONFLICT (name) DO NOTHING
                    """, ("name", name));
            _ = await seed.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var claim = new Receipt(checked(state.Fence + 1), schema.Version, state.Prepared,
            owner, (now + ClaimDuration).UtcTicks);
        await using var acquire = Command(connection, null,
            $"""
                UPDATE {CassieProjectionDatabase.SchemaPreparations}
                SET fence = @next, requested = @version, owner = @owner, expires = @expires
                WHERE name = @name AND fence = @expected AND owner = @previous
                  AND prepared = @prepared
                """, ("name", name), ("next", claim.Fence), ("version", claim.Requested), ("owner", owner),
            ("expires", claim.Expires), ("expected", state.Fence), ("previous", state.Owner),
            ("prepared", state.Prepared));

        if (await acquire.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            return false;

        return await CommitAsync(connection, name, schema, claim, ct).ConfigureAwait(false);
    }

    static async ValueTask<bool> MetadataTableExistsAsync(CassieConnection connection, string table, CancellationToken ct)
    {
        await using var probe = Command(connection, null, $"SELECT 1 FROM {table} WHERE 1 = 0");

        try
        {
            _ = await probe.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (CassieException error) when (error.SqlState == "42P01")
        {
            return false;
        }
    }

    static async ValueTask<Receipt> ObserveAsync(CassieConnection connection, string name, CancellationToken ct)
    {
        await using var command = Command(connection, null,
            $"SELECT fence, requested, prepared, owner, expires FROM {CassieProjectionDatabase.SchemaPreparations} WHERE name = @name",
            ("name", name));
        await using var row = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await row.ReadAsync(ct).ConfigureAwait(false)
            ? new Receipt(row.GetInt64(0), row.GetInt64(1), row.GetInt64(2), row.GetString(3), row.GetInt64(4))
            : new Receipt(0, 0, 0, "", 0);
    }

    static async ValueTask<bool> CommitAsync(
        CassieConnection connection,
        string name,
        CassieManagedSchema definition,
        Receipt claim,
        CancellationToken ct
    )
    {
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        var schema = new CassieProjectionSchema(connection, transaction);

        try
        {
            await definition.Prepare(schema, ct).ConfigureAwait(false);
        }
        finally
        {
            schema.Close();
        }

        ct.ThrowIfCancellationRequested();

        // Expiry allows takeover. Only a competing fence can revoke the current transaction.
        await using var confirm = Command(connection, transaction,
            $"""
                UPDATE {CassieProjectionDatabase.SchemaPreparations}
                SET prepared = @version, owner = '', expires = 0
                WHERE name = @name AND fence = @fence AND owner = @owner AND requested = @version
                """, ("name", name), ("version", definition.Version), ("fence", claim.Fence), ("owner", claim.Owner));

        if (await confirm.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            return false;

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    readonly record struct Receipt(long Fence, long Requested, long Prepared, string Owner, long Expires);
}
