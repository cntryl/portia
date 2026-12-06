using System.Collections.Generic;

namespace Cntryl.Portia;

public abstract partial class CassieProjectionRepository
{
    /// <summary>Finds a row while the version configured for this repository is available.</summary>
    /// <returns>The row when found, or a retryable failure if the model is being rebuilt.</returns>
    protected ValueTask<Result<TRow?>> ReadVersionedRowAsync<TRow, TKey>(
        CassieProjectionTable<TRow, TKey> table,
        TKey key,
        CancellationToken ct = default
    ) where TRow : class where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        return ReadVersionedResultAsync<TRow?>(RequireReadPattern(), async (read, token) =>
            Result<TRow?>.Success(await ReadRowAsync(read, table, read.VersionedIdentity!, key, token)
                .ConfigureAwait(false)), ct);
    }

    /// <summary>Inserts or replaces a typed row inside the active batch's projection scope.</summary>
    protected ValueTask UpsertRowAsync<TRow, TKey>(
        CassieProjectionTable<TRow, TKey> table,
        TRow row,
        CancellationToken ct = default
    ) where TRow : class where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.UpsertAsync(CreateCommand, CurrentProjectionKey, row, ct);
    }

    /// <summary>Removes the given key inside the active batch's projection scope.</summary>
    protected ValueTask DeleteRowAsync<TRow, TKey>(
        CassieProjectionTable<TRow, TKey> table,
        TKey key,
        CancellationToken ct = default
    ) where TRow : class where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.DeleteAsync(CreateCommand, CurrentProjectionKey, key, ct);
    }

    /// <summary>Finds a typed row inside the active batch, including its staged writes.</summary>
    protected ValueTask<TRow?> ReadStagedRowAsync<TRow, TKey>(
        CassieProjectionTable<TRow, TKey> table,
        TKey key,
        CancellationToken ct = default
    ) where TRow : class where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.ReadAsync(CreateCommand, CurrentProjectionKey, key, ct);
    }

    /// <summary>Finds a typed row in the explicitly selected projection scope.</summary>
    protected ValueTask<TRow?> ReadRowAsync<TRow, TKey>(
        CassieProjectionReadSession read,
        CassieProjectionTable<TRow, TKey> table,
        CheckpointIdentity identity,
        TKey key,
        CancellationToken ct = default
    ) where TRow : class where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        var scope = GetTypedReadScope(read, identity);
        return table.ReadAsync(read.CreateCommand, scope, key, ct);
    }

    /// <summary>Finds the existing rows for distinct keys in the selected projection scope.</summary>
    /// <remarks>Results have no ordering guarantee. Large sets can use several committed reads.</remarks>
    protected ValueTask<IReadOnlyList<TRow>> ReadRowsAsync<TRow, TKey>(
        CassieProjectionReadSession read,
        CassieProjectionTable<TRow, TKey> table,
        CheckpointIdentity identity,
        IReadOnlyCollection<TKey> keys,
        CancellationToken ct = default
    ) where TRow : class where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.ReadManyAsync(read, GetTypedReadScope(read, identity), keys, ct);
    }

    string GetTypedReadScope(CassieProjectionReadSession read, CheckpointIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(read);
        var scope = GetProjectionKey(identity);
        read.ValidateScope(this, identity);
        return scope;
    }
}
