using System.Collections;
using System.Collections.Generic;
using System.Data.Common;

namespace Cntryl.Portia;

/// <summary>Native SQL types available to a typed projection table.</summary>
public enum CassieProjectionColumnType
{
    /// <summary>Unicode text.</summary>
    Text,
    /// <summary>A 32-bit integer.</summary>
    Signed32,
    /// <summary>A 64-bit integer.</summary>
    BigInt,
    /// <summary>An exact numeric value.</summary>
    Numeric,
    /// <summary>A boolean.</summary>
    Boolean,
    /// <summary>A double-precision floating-point value.</summary>
    DoublePrecision,
    /// <summary>A UUID.</summary>
    Uuid,
    /// <summary>A binary value.</summary>
    Bytes,
    /// <summary>A timestamp with time zone.</summary>
    Timestamp,
    /// <summary>A JSON document.</summary>
    Json
}

/// <summary>Maps a Cassie column to a row and optionally to a key.</summary>
/// <typeparam name="TRow">The materialized application row.</typeparam>
/// <typeparam name="TKey">The logical key inside one projection scope.</typeparam>
/// <param name="name">The native column name.</param>
/// <param name="type">The column's native type.</param>
/// <param name="readValue">Reads the value to write from an application row.</param>
/// <param name="readKey">Reads the same value from a key for lookup when this is a key column.</param>
/// <param name="nullable">Whether a column outside the key accepts null.</param>
public sealed class CassieProjectionColumn<TRow, TKey>(
    string name,
    CassieProjectionColumnType type,
    Func<TRow, object?> readValue,
    Func<TKey, object?>? readKey = null,
    bool nullable = false
)
{
    internal string Name { get; } = name;
    internal CassieProjectionColumnType Type { get; } = type;
    internal Func<TRow, object?> ReadValue { get; } = readValue;
    internal Func<TKey, object?>? ReadKey { get; } = readKey;
    internal bool Nullable { get; } = nullable;
}

/// <summary>Declares a secondary index prefixed with the projection scope.</summary>
/// <param name="name">The native index name.</param>
/// <param name="columns">The declared columns in index order.</param>
public sealed class CassieProjectionIndex(string name, IReadOnlyList<string> columns)
{
    internal string Name { get; } = name;
    internal IReadOnlyList<string> Columns { get; } = columns;
}

/// <summary>Defines a typed, scoped projection table with explicit column mapping for NativeAOT.</summary>
/// <typeparam name="TRow">The materialized application row.</typeparam>
/// <typeparam name="TKey">The logical key inside one projection scope.</typeparam>
public sealed partial class CassieProjectionTable<TRow, TKey> where TRow : class where TKey : notnull
{
    const string Scope = "portia_scope";
    const int KeyBatchSize = 128;

    readonly CassieProjectionColumn<TRow, TKey>[] _columns;
    readonly CassieProjectionColumn<TRow, TKey>[] _keys;
    readonly Func<DbDataReader, TRow> _materialize;
    readonly string[] _schema;
    readonly string _table;
    readonly string _fields;
    readonly string _select;
    readonly string _upsert;
    readonly string _delete;

    /// <summary>Creates a table declaration with keys, value columns, and secondary indexes.</summary>
    /// <param name="name">The native table name.</param>
    /// <param name="columns">The declaration order used by the row reader. Key columns supply a key accessor.</param>
    /// <param name="materialize">Reads the declared columns in order. The scope column is internal.</param>
    /// <param name="indexes">Optional secondary indexes to declare with the table.</param>
    public CassieProjectionTable(
        string name,
        IReadOnlyList<CassieProjectionColumn<TRow, TKey>> columns,
        Func<DbDataReader, TRow> materialize,
        IReadOnlyList<CassieProjectionIndex>? indexes = null
    )
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(materialize);
        _table = Identifier(name);
        _materialize = materialize;
        _columns = [.. columns];
        var names = new HashSet<string>(StringComparer.Ordinal);

        foreach (var column in _columns)
        {
            ArgumentNullException.ThrowIfNull(column);
            ArgumentNullException.ThrowIfNull(column.ReadValue);
            _ = Identifier(column.Name);

            if (column.Name == Scope || !names.Add(column.Name) || (column.ReadKey is not null && column.Nullable))
                throw new ArgumentException("Column names must be unique and key columns must be required.", nameof(columns));
        }

        _keys = _columns.Where(static column => column.ReadKey is not null).ToArray();

        if (_keys.Length == 0)
            throw new ArgumentException("A projection table requires at least one key column.", nameof(columns));

        _fields = string.Join(", ", _columns.Select(static column => Identifier(column.Name)));
        var keyFields = string.Join(", ", _keys.Select(static column => Identifier(column.Name)));
        var conflict = $"{Scope}, {keyFields}";
        var values = string.Join(", ", Enumerable.Range(0, _columns.Length).Select(static i => $"@value{i}"));
        var updates = string.Join(", ", _columns.Where(static column => column.ReadKey is null)
            .Select(static column => $"{Identifier(column.Name)} = EXCLUDED.{Identifier(column.Name)}"));
        _select = $"SELECT {_fields} FROM {_table} WHERE {Scope} = @scope AND ";
        _upsert = $"INSERT INTO {_table} ({Scope}, {_fields}) VALUES (@scope, {values}) ON CONFLICT ({conflict}) "
            + (updates.Length == 0 ? "DO NOTHING" : $"DO UPDATE SET {updates}");
        _delete = $"DELETE FROM {_table} WHERE {Scope} = @scope AND {KeyPredicate(0)}";

        var schema = _columns.Select(static column =>
            $"{Identifier(column.Name)} {SqlType(column.Type)}{(column.Nullable ? "" : " NOT NULL")}");
        var statements = new List<string>
        {
            $"CREATE TABLE IF NOT EXISTS {_table} ({Scope} TEXT NOT NULL, {string.Join(", ", schema)}, PRIMARY KEY ({conflict}))"
        };
        var indexNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var index in indexes ?? [])
        {
            ArgumentNullException.ThrowIfNull(index);
            ArgumentNullException.ThrowIfNull(index.Columns);

            if (index.Columns.Count == 0 || !indexNames.Add(index.Name) ||
                index.Columns.Distinct(StringComparer.Ordinal).Count() != index.Columns.Count ||
                index.Columns.Any(column => !names.Contains(column)))
            {
                throw new ArgumentException("An index must have a unique name and distinct declared columns.", nameof(indexes));
            }

            var indexFields = string.Join(", ", index.Columns.Select(Identifier));
            statements.Add($"CREATE INDEX IF NOT EXISTS {Identifier(index.Name)} ON {_table} ({Scope}, {indexFields})");
        }

        _schema = [.. statements];
    }

    /// <summary>Creates the table and indexes idempotently on an open connection.</summary>
    /// <param name="connection">The open connection.</param>
    /// <param name="ct">Cancels the schema work.</param>
    public async ValueTask CreateSchemaAsync(DbConnection connection, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = connection.CreateCommand();

        foreach (var sql in _schema)
        {
            command.CommandText = sql;
            _ = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    internal async ValueTask CreateSchemaAsync(CassieProjectionSchema schema, CancellationToken ct)
    {
        foreach (var sql in _schema)
        {
            await using var command = schema.CreateCommand(sql);
            _ = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    internal async ValueTask UpsertAsync(Func<string, DbCommand> command, string scope, TRow row, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        await using var upsert = command(_upsert);
        Bind(upsert, "scope", scope);

        for (var index = 0; index < _columns.Length; index++)
            Bind(upsert, $"value{index}", _columns[index].ReadValue(row));

        _ = await upsert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal async ValueTask DeleteAsync(Func<string, DbCommand> command, string scope, TKey key, CancellationToken ct)
    {
        await using var delete = command(_delete);
        Bind(delete, "scope", scope);
        BindKey(delete, ReadKey(key), 0);
        _ = await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal async ValueTask<TRow?> ReadAsync(Func<string, DbCommand> createCommand, string scope, TKey key, CancellationToken ct)
    {
        await using var command = createCommand(_select + KeyPredicate(0));
        Bind(command, "scope", scope);
        BindKey(command, ReadKey(key), 0);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? _materialize(reader) : null;
    }

    internal async ValueTask<IReadOnlyList<TRow>> ReadManyAsync(
        CassieProjectionReadSession read,
        string scope,
        IReadOnlyCollection<TKey> keys,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(keys);
        ct.ThrowIfCancellationRequested();
        var rows = new List<TRow>();

        foreach (var batch in keys.Select(ReadKey).Distinct().Chunk(KeyBatchSize))
        {
            var filter = string.Join(" OR ", Enumerable.Range(0, batch.Length).Select(KeyPredicate));
            await using var command = read.CreateCommand(_select + '(' + filter + ')');
            Bind(command, "scope", scope);

            for (var index = 0; index < batch.Length; index++)
                BindKey(command, batch[index], index);

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                rows.Add(_materialize(reader));
        }

        return rows;
    }

    string KeyPredicate(int row) =>
        "(" + string.Join(" AND ", _keys.Select((column, index) => $"{Identifier(column.Name)} = @key{row}_{index}")) + ")";

    NativeKey ReadKey(TKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var values = new object[_keys.Length];

        for (var index = 0; index < values.Length; index++)
            values[index] = _keys[index].ReadKey!(key) ?? throw new ArgumentException("A key value must not be null.", nameof(key));

        return new NativeKey(values);
    }

    static void BindKey(DbCommand command, NativeKey key, int row)
    {
        for (var index = 0; index < key.Values.Length; index++)
            Bind(command, $"key{row}_{index}", key.Values[index]);
    }

    readonly record struct NativeKey(object[] Values)
    {
        public bool Equals(NativeKey other) => StructuralComparisons.StructuralEqualityComparer.Equals(Values, other.Values);

        public override int GetHashCode() => StructuralComparisons.StructuralEqualityComparer.GetHashCode(Values);
    }

    static void Bind(DbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        _ = command.Parameters.Add(parameter);
    }

    static string Identifier(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        if ((!char.IsAsciiLetter(name[0]) && name[0] != '_') ||
            name.Any(static character => !char.IsAsciiLetterOrDigit(character) && character != '_'))
        {
            throw new ArgumentException("A table, column, or index name must be an ASCII SQL identifier.", nameof(name));
        }

        return $"\"{name}\"";
    }

    static string SqlType(CassieProjectionColumnType type) => type switch
    {
        CassieProjectionColumnType.Text => "TEXT",
        CassieProjectionColumnType.Signed32 => "INTEGER",
        CassieProjectionColumnType.BigInt => "BIGINT",
        CassieProjectionColumnType.Numeric => "NUMERIC",
        CassieProjectionColumnType.Boolean => "BOOLEAN",
        CassieProjectionColumnType.DoublePrecision => "DOUBLE PRECISION",
        CassieProjectionColumnType.Uuid => "UUID",
        CassieProjectionColumnType.Bytes => "BYTEA",
        CassieProjectionColumnType.Timestamp => "TIMESTAMPTZ",
        CassieProjectionColumnType.Json => "JSONB",
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };
}
