namespace Cntryl.Portia;

public abstract partial class CassieProjectionRepository
{
    /// <summary>Reads a keyset page while the version configured for this repository is available.</summary>
    /// <returns>The page, a cursor validation error, or a retryable failure if the model is being rebuilt.</returns>
    protected ValueTask<Result<CassieProjectionPage<TRow>>> ReadVersionedPageAsync<TRow, TKey>(
        CassieProjectionTable<TRow, TKey> table,
        CassieProjectionPageOptions options,
        CancellationToken ct = default
    ) where TRow : class where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(options);
        return ReadVersionedResultAsync(RequireReadPattern(), (read, token) =>
            ReadPageAsync(read, table, read.VersionedIdentity!, options, token), ct);
    }

    /// <summary>Reads a keyset page for the given projection scope and bound predicate.</summary>
    /// <returns>The page or a validation error when its cursor does not match the query.</returns>
    protected ValueTask<Result<CassieProjectionPage<TRow>>> ReadPageAsync<TRow, TKey>(
        CassieProjectionReadSession read,
        CassieProjectionTable<TRow, TKey> table,
        CheckpointIdentity identity,
        CassieProjectionPageOptions options,
        CancellationToken ct = default
    ) where TRow : class where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(options);
        return table.PageAsync(read, GetTypedReadScope(read, identity), options, ct);
    }
}
