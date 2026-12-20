using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Cntryl.Portia.Testing;

/// <summary>Emulates staged typed rows and committed snapshots in the in-memory projection store.</summary>
/// <typeparam name="TKey">The logical row key.</typeparam>
/// <typeparam name="TValue">The row value.</typeparam>
public sealed class InMemoryProjectionTable<TKey, TValue> : IProjectionTable<TKey, TValue>
    where TKey : notnull
    where TValue : class
{
    readonly InMemoryProjectionStore _store;
    readonly JsonTypeInfo<TValue> _json;
    readonly Func<TKey, TValue, bool>? _valid;
    readonly int _batchLimit;
    readonly Dictionary<(CheckpointIdentity Identity, TKey Key), byte[]> _rows = [];

    /// <summary>Creates a table that commits with the supplied in-memory store.</summary>
    /// <param name="store">The store whose batches own the table.</param>
    /// <param name="json">Serializer metadata used to isolate staged and committed values from callers.</param>
    /// <param name="valid">An optional relationship and value check.</param>
    /// <param name="batchLimit">The maximum keys or row values in one table operation.</param>
    public InMemoryProjectionTable(
        InMemoryProjectionStore store,
        JsonTypeInfo<TValue> json,
        Func<TKey, TValue, bool>? valid = null,
        int batchLimit = 512
    )
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _json = json ?? throw new ArgumentNullException(nameof(json));
        _valid = valid;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchLimit);
        _batchLimit = batchLimit;
    }

    /// <inheritdoc />
    public IProjectionTableWriter<TKey, TValue> Bind(ProjectionWriteBatch batch)
    {
        _ = _store.GetBatchState(batch, static () => new StagedRows());
        return new Writer(this, batch);
    }

    /// <inheritdoc />
    public ValueTask<Result<ProjectionSnapshot<TValue?>>> ReadSnapshotAsync(
        CheckpointIdentity identity,
        TKey key,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(identity);
        ct.ThrowIfCancellationRequested();
        var snapshot = _store.ReadSnapshot(identity, () => _rows.GetValueOrDefault((identity, key)));
        return ValueTask.FromResult(Result<ProjectionSnapshot<TValue?>>.Success(
            new ProjectionSnapshot<TValue?>(Decode(snapshot.Model), snapshot.Identity, snapshot.Checkpoint, null)));
    }

    byte[] Encode(TKey key, TValue value)
    {
        ArgumentNullException.ThrowIfNull(value);

        if (_valid?.Invoke(key, value) == false)
            throw new ArgumentException("The projection value failed the table's validation.", nameof(value));

        return JsonSerializer.SerializeToUtf8Bytes(value, _json);
    }

    TValue? Decode(byte[]? data) => data is null ? null : JsonSerializer.Deserialize(data, _json);

    Dictionary<TKey, byte[]> Pending(ProjectionWriteBatch batch) =>
        _store.GetBatchState(batch, static () => new StagedRows()).For(this);

    byte[]? Read(ProjectionWriteBatch batch, Dictionary<TKey, byte[]> pending, TKey key) =>
        pending.TryGetValue(key, out var data) ? data : _rows.GetValueOrDefault((batch.Identity, key));

    void Stage(ProjectionWriteBatch batch, Dictionary<TKey, byte[]> pending, TKey key, byte[] data)
    {
        var location = (batch.Identity, key);
        byte[]? prior = null;
        _store.StageWrite(batch, () =>
        {
            _ = _rows.TryGetValue(location, out prior);
            _rows[location] = data;
        }, () =>
        {
            if (prior is null)
                _ = _rows.Remove(location);
            else
                _rows[location] = prior;
        });
        pending[key] = data;
    }

    sealed class StagedRows
    {
        readonly Dictionary<InMemoryProjectionTable<TKey, TValue>, Dictionary<TKey, byte[]>> _tables = [];

        public Dictionary<TKey, byte[]> For(InMemoryProjectionTable<TKey, TValue> table)
        {
            if (_tables.TryGetValue(table, out var existing))
                return existing;

            var rows = new Dictionary<TKey, byte[]>();
            _tables.Add(table, rows);
            return rows;
        }
    }

    sealed class Writer(InMemoryProjectionTable<TKey, TValue> table, ProjectionWriteBatch batch) : IProjectionTableWriter<TKey, TValue>
    {
        public ValueTask<TValue?> GetAsync(TKey key, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            byte[]? data;

            lock (table._store.BatchGate)
            {
                data = table.Read(batch, table.Pending(batch), key);
            }

            return ValueTask.FromResult(table.Decode(data));
        }

        public ValueTask<IReadOnlyDictionary<TKey, TValue>> GetManyAsync(
            IReadOnlyCollection<TKey> keys,
            CancellationToken ct = default
        )
        {
            ArgumentNullException.ThrowIfNull(keys);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(keys.Count, table._batchLimit);
            ct.ThrowIfCancellationRequested();
            var encoded = new Dictionary<TKey, byte[]>(keys.Count);

            lock (table._store.BatchGate)
            {
                var pending = table.Pending(batch);

                foreach (var key in keys.Distinct())
                {
                    if (table.Read(batch, pending, key) is { } data)
                        encoded.Add(key, data);
                }
            }

            var values = new Dictionary<TKey, TValue>(encoded.Count);

            foreach (var (key, data) in encoded)
            {
                if (table.Decode(data) is { } value)
                    values.Add(key, value);
            }

            return ValueTask.FromResult<IReadOnlyDictionary<TKey, TValue>>(values);
        }

        public ValueTask PutAsync(TKey key, TValue value, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var data = table.Encode(key, value);

            lock (table._store.BatchGate)
            {
                table.Stage(batch, table.Pending(batch), key, data);
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask PutManyAsync(
            IReadOnlyCollection<KeyValuePair<TKey, TValue>> values,
            CancellationToken ct = default
        )
        {
            ArgumentNullException.ThrowIfNull(values);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(values.Count, table._batchLimit);
            ct.ThrowIfCancellationRequested();
            var encoded = values.Select(pair => (pair.Key, Data: table.Encode(pair.Key, pair.Value))).ToArray();

            lock (table._store.BatchGate)
            {
                var pending = table.Pending(batch);

                foreach (var (key, data) in encoded)
                    table.Stage(batch, pending, key, data);
            }

            return ValueTask.CompletedTask;
        }
    }
}
