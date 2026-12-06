using System.Collections.Generic;

namespace Cntryl.Portia;

public abstract partial class CassieProjectionRepository
{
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

    /// <summary>Finds a typed row in the explicitly selected projection scope.</summary>
    protected ValueTask<TRow?> ReadRowAsync<TRow, TKey>(
        CassieProjectionReadSession read,
        CassieProjectionTable<TRow, TKey> table,
        CheckpointIdentity identity,
        TKey key,
        CancellationToken ct = default
    ) where TRow : class where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(table);
        return table.ReadAsync(read, GetProjectionKey(identity), key, ct);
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
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(table);
        return table.ReadManyAsync(read, GetProjectionKey(identity), keys, ct);
    }
}
