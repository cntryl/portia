namespace Cntryl.Portia;

public abstract partial class CassieProjectionRepository
{
    /// <summary>Reads a keyset page for the given projection scope and bound predicate.</summary>
    protected ValueTask<CassieProjectionPage<TRow>> ReadPageAsync<TRow, TKey>(
        CassieProjectionReadSession read,
        CassieProjectionTable<TRow, TKey> table,
        CheckpointIdentity identity,
        CassieProjectionPageOptions options,
        CancellationToken ct = default
    ) where TRow : class where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(options);
        return table.PageAsync(read, GetProjectionKey(identity), options, ct);
    }
}
