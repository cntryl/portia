namespace Cntryl.Portia;

/// <summary>Describes a projection table with scoped writes and committed snapshot reads.</summary>
/// <typeparam name="TKey">The logical row key.</typeparam>
/// <typeparam name="TValue">The row value.</typeparam>
public interface IProjectionTable<TKey, TValue> where TKey : notnull where TValue : class
{
    /// <summary>Creates a writer for this table in the supplied projection batch.</summary>
    /// <param name="batch">The batch that owns the write transaction.</param>
    /// <returns>A writer whose staged reads and writes belong to this batch.</returns>
    IProjectionTableWriter<TKey, TValue> Bind(ProjectionWriteBatch batch);

    /// <summary>Reads a row and committed progress from one projection snapshot.</summary>
    ValueTask<Result<ProjectionSnapshot<TValue?>>> ReadSnapshotAsync(
        CheckpointIdentity identity,
        TKey key,
        CancellationToken ct = default
    );
}
