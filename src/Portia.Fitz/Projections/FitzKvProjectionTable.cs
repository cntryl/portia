using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Cntryl.Portia;

/// <summary>Declares typed rows within one Fitz KV projection store.</summary>
/// <typeparam name="TKey">The logical row key.</typeparam>
/// <typeparam name="TValue">The row value.</typeparam>
public sealed class FitzKvProjectionTable<TKey, TValue> : IProjectionTable<TKey, TValue>
    where TKey : notnull
    where TValue : class
{
    readonly FitzKvProjectionStore _store;
    readonly Func<TKey, ReadOnlyMemory<byte>> _key;
    readonly string _format;
    readonly byte[] _prefix;
    readonly JsonTypeInfo<TValue> _json;
    readonly Func<TKey, TValue, bool>? _valid;
    readonly int _batchLimit;
    readonly Func<IKvTransaction, CancellationToken, ValueTask<DomainEventPosition?>>? _readSource;

    /// <summary>Creates a table that uses the supplied store's transaction and checkpoint.</summary>
    /// <param name="store">The scoped store this table belongs to.</param>
    /// <param name="key">Produces stable byte keys unique within the resource.</param>
    /// <param name="format">The stored value format tag.</param>
    /// <param name="json">The JSON serializer metadata for a value.</param>
    /// <param name="valid">An optional check that a row matches its key and application contract.</param>
    /// <param name="batchLimit">The maximum number of entries in one table operation.</param>
    /// <param name="readSource">Optional source evidence read from the same committed transaction.</param>
    public FitzKvProjectionTable(
        FitzKvProjectionStore store,
        Func<TKey, ReadOnlyMemory<byte>> key,
        string format,
        JsonTypeInfo<TValue> json,
        Func<TKey, TValue, bool>? valid = null,
        int batchLimit = 512,
        Func<IKvTransaction, CancellationToken, ValueTask<DomainEventPosition?>>? readSource = null
    )
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _key = key ?? throw new ArgumentNullException(nameof(key));
        _format = IdentityText.Require(format, nameof(format));
        _prefix = Encoding.UTF8.GetBytes(_format + '\0');
        _json = json ?? throw new ArgumentNullException(nameof(json));
        _valid = valid;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchLimit);
        _batchLimit = batchLimit;
        _readSource = readSource;
    }

    /// <inheritdoc />
    public IProjectionTableWriter<TKey, TValue> Bind(ProjectionWriteBatch batch)
    {
        _ = _store.GetBatchTransaction(batch);
        return new Writer(this, batch);
    }

    /// <inheritdoc />
    public async ValueTask<Result<ProjectionSnapshot<TValue?>>> ReadSnapshotAsync(
        CheckpointIdentity identity,
        TKey key,
        CancellationToken ct = default
    )
    {
        try
        {
            await using var transaction = await _store.BeginReadAsync(identity, ct).ConfigureAwait(false);
            var checkpoint = await _store.ReadCheckpointAsync(transaction, identity, ct).ConfigureAwait(false);
            var source = _readSource is null ? null : await _readSource(transaction, ct).ConfigureAwait(false);
            var value = await ReadAsync(transaction, key, ct).ConfigureAwait(false);
            return new ProjectionSnapshot<TValue?>(value, identity, checkpoint, source);
        }
        catch (FitzKvProjectionFormatException failure)
        {
            return RequestError.Unavailable(failure.Message);
        }
    }

    /// <summary>Reads a value using the transaction supplied to a snapshot or by the owning adapter.</summary>
    /// <returns>The row, or null for a missing key.</returns>
    /// <exception cref="FitzKvProjectionFormatException">The stored value does not match this table's format.</exception>
    public async ValueTask<TValue?> ReadAsync(IKvTransaction transaction, TKey key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        var lookup = await transaction.GetAsync(_key(key), ct).ConfigureAwait(false);

        if (lookup is not KvFound found)
            return null;

        if (!found.Value.Span.StartsWith(_prefix))
            throw new FitzKvProjectionFormatException(_format);

        try
        {
            var value = JsonSerializer.Deserialize(found.Value.Span[_prefix.Length..], _json);

            if (value is null || _valid?.Invoke(key, value) == false)
                throw new FitzKvProjectionFormatException(_format);

            return value;
        }
        catch (JsonException error)
        {
            throw new FitzKvProjectionFormatException(_format, error);
        }
    }

    ReadOnlyMemory<byte> Encode(TKey key, TValue value)
    {
        ArgumentNullException.ThrowIfNull(value);

        if (_valid?.Invoke(key, value) == false)
            throw new ArgumentException("The projection value failed the table's validation.", nameof(value));

        var json = JsonSerializer.SerializeToUtf8Bytes(value, _json);
        var payload = new byte[checked(_prefix.Length + json.Length)];
        _prefix.CopyTo(payload, 0);
        json.CopyTo(payload, _prefix.Length);
        return payload;
    }

    sealed class Writer(FitzKvProjectionTable<TKey, TValue> table, ProjectionWriteBatch batch) : IProjectionTableWriter<TKey, TValue>
    {
        public ValueTask<TValue?> GetAsync(TKey key, CancellationToken ct = default) =>
            table.ReadAsync(table._store.GetBatchTransaction(batch), key, ct);

        public async ValueTask<IReadOnlyDictionary<TKey, TValue>> GetManyAsync(
            IReadOnlyCollection<TKey> keys,
            CancellationToken ct = default
        )
        {
            ArgumentNullException.ThrowIfNull(keys);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(keys.Count, table._batchLimit);
            var transaction = table._store.GetBatchTransaction(batch);
            var values = new Dictionary<TKey, TValue>(keys.Count);

            foreach (var key in keys.Distinct())
            {
                if (await table.ReadAsync(transaction, key, ct).ConfigureAwait(false) is { } value)
                    values.Add(key, value);
            }

            return values;
        }

        public ValueTask PutAsync(TKey key, TValue value, CancellationToken ct = default) =>
            new(table._store.GetBatchTransaction(batch).PutAsync(table._key(key), table.Encode(key, value), ct));

        public async ValueTask PutManyAsync(
            IReadOnlyCollection<KeyValuePair<TKey, TValue>> values,
            CancellationToken ct = default
        )
        {
            ArgumentNullException.ThrowIfNull(values);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(values.Count, table._batchLimit);
            var transaction = table._store.GetBatchTransaction(batch);
            var encoded = values.Select(pair => (Key: table._key(pair.Key).ToArray(), Value: table.Encode(pair.Key, pair.Value))).ToArray();

            foreach (var (key, value) in encoded)
                await transaction.PutAsync(key, value, ct).ConfigureAwait(false);
        }
    }
}
