using System.Collections.Generic;

namespace Cntryl.Portia;

public abstract partial class CassieProjectionStore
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
        return ReadVersionedResultAsync<TRow?>(async (read, token) =>
            Result<TRow?>.Success(await ReadRowAsync(read, table, read.VersionedIdentity!, key, token)
                .ConfigureAwait(false)), ct);
    }

    /// <summary>Captures a typed model and its checkpoint evidence while the configured version is active.</summary>
    /// <returns>The committed snapshot, or retryable unavailability if a rebuild overlaps the read.</returns>
    protected ValueTask<Result<ProjectionSnapshot<TRow?>>> ReadVersionedSnapshotAsync<TRow, TKey>(
        CassieProjectionTable<TRow, TKey> table,
        TKey key,
        CancellationToken ct = default
    ) where TRow : class where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        return ReadVersionedAsync((read, token) =>
        {
            var identity = read.VersionedIdentity!;
            return table.ReadSnapshotAsync(read, _database.CheckpointTable, identity, GetTypedReadScope(read, identity), key, token);
        }, ct);
    }

    /// <summary>Inserts or replaces a typed row inside the active batch's projection scope.</summary>
    protected ValueTask UpsertRowAsync<TRow, TKey>(
        ProjectionWriteBatch batch,
        CassieProjectionTable<TRow, TKey> table,
        TRow row,
        CancellationToken ct = default
    ) where TRow : class where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.UpsertAsync(sql => CreateCommand(batch, sql), GetBatchProjectionKey(batch), row, ct);
    }

    /// <summary>Inserts or replaces rows in the active projection transaction.</summary>
    /// <remarks>When rows share a stored key, the last row replaces the earlier rows.</remarks>
    protected ValueTask UpsertRowsAsync<TRow, TKey>(
        ProjectionWriteBatch batch,
        CassieProjectionTable<TRow, TKey> table,
        IReadOnlyCollection<TRow> rows,
        CancellationToken ct = default
    ) where TRow : class where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.UpsertManyAsync(sql => CreateCommand(batch, sql), GetBatchProjectionKey(batch), rows, ct);
    }

    /// <summary>Removes the given key inside the active batch's projection scope.</summary>
    protected ValueTask DeleteRowAsync<TRow, TKey>(
        ProjectionWriteBatch batch,
        CassieProjectionTable<TRow, TKey> table,
        TKey key,
        CancellationToken ct = default
    ) where TRow : class where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.DeleteAsync(sql => CreateCommand(batch, sql), GetBatchProjectionKey(batch), key, ct);
    }

    /// <summary>Finds a typed row inside the active batch, including its staged writes.</summary>
    protected ValueTask<TRow?> ReadStagedRowAsync<TRow, TKey>(
        ProjectionWriteBatch batch,
        CassieProjectionTable<TRow, TKey> table,
        TKey key,
        CancellationToken ct = default
    ) where TRow : class where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.ReadAsync(sql => CreateCommand(batch, sql), GetBatchProjectionKey(batch), key, ct);
    }

    /// <summary>Finds existing rows for distinct stored keys, including staged writes in the active transaction.</summary>
    /// <remarks>Results have no ordering guarantee.</remarks>
    protected ValueTask<IReadOnlyList<TRow>> ReadStagedRowsAsync<TRow, TKey>(
        ProjectionWriteBatch batch,
        CassieProjectionTable<TRow, TKey> table,
        IReadOnlyCollection<TKey> keys,
        CancellationToken ct = default
    ) where TRow : class where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.ReadManyAsync(sql => CreateCommand(batch, sql), GetBatchProjectionKey(batch), keys, ct);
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
        var scope = GetTypedReadScope(read, identity);
        return table.ReadManyAsync(read.CreateCommand, scope, keys, ct);
    }

    string GetTypedReadScope(CassieProjectionReadSession read, CheckpointIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(read);
        var scope = GetProjectionKey(identity);
        read.ValidateScope(this, identity);
        return scope;
    }
}
