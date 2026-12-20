namespace Cntryl.Portia;

/// <summary>Stages writes and reads uncommitted rows in one projection batch.</summary>
/// <typeparam name="TKey">The logical row key.</typeparam>
/// <typeparam name="TValue">The row value.</typeparam>
public interface IProjectionTableWriter<TKey, TValue> where TKey : notnull where TValue : class
{
    /// <summary>Gets the current row, including staged writes.</summary>
    ValueTask<TValue?> GetAsync(TKey key, CancellationToken ct = default);

    /// <summary>Gets the rows found for the requested keys, including staged writes.</summary>
    ValueTask<IReadOnlyDictionary<TKey, TValue>> GetManyAsync(IReadOnlyCollection<TKey> keys, CancellationToken ct = default);

    /// <summary>Stages one insertion or replacement.</summary>
    ValueTask PutAsync(TKey key, TValue value, CancellationToken ct = default);

    /// <summary>Stages insertions or replacements. For a repeated stored key the last value wins.</summary>
    ValueTask PutManyAsync(IReadOnlyCollection<KeyValuePair<TKey, TValue>> values, CancellationToken ct = default);
}
