using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace Cntryl.Portia;

/// <summary>Maps a Cassie column to its value in an application row and optionally to its key.</summary>
/// <typeparam name="TRow">The application row.</typeparam>
/// <typeparam name="TKey">The logical key inside one projection scope.</typeparam>
public abstract class CassieProjectionColumn<TRow, TKey>
{
    internal CassieProjectionColumn(
        string name,
        CassieProjectionColumnType type,
        Func<TRow, object?> readValue,
        Func<TKey, object?>? readKey,
        bool nullable
    )
    {
        Name = name;
        Type = type;
        ReadValue = readValue;
        ReadKey = readKey;
        Nullable = nullable;
    }

    internal string Name { get; }
    internal CassieProjectionColumnType Type { get; }
    internal Func<TRow, object?> ReadValue { get; }
    internal Func<TKey, object?>? ReadKey { get; }
    internal bool Nullable { get; }

    /// <summary>Declares a column whose storage and application values have the same type.</summary>
    /// <typeparam name="TValue">The application and storage value type.</typeparam>
    /// <param name="name">The native column name.</param>
    /// <param name="type">The native column type.</param>
    /// <param name="readValue">Reads the value to write from a row.</param>
    /// <param name="readKey">Reads the value from a logical key for a key column.</param>
    /// <param name="nullable">Whether the column accepts null values.</param>
    /// <returns>The typed column declaration.</returns>
    [SuppressMessage("Design", "CA1000", Justification = "The column factory requires the row and key types.")]
    public static CassieProjectionColumn<TRow, TKey, TValue> Create<TValue>(
        string name,
        CassieProjectionColumnType type,
        Func<TRow, TValue> readValue,
        Func<TKey, TValue>? readKey = null,
        bool nullable = false
    ) => CreateMapped(name, type, readValue, static value => value, static value => value, readKey, nullable);

    /// <summary>Declares a column and both directions of its storage conversion.</summary>
    /// <typeparam name="TValue">The application value type.</typeparam>
    /// <typeparam name="TStorage">The native storage value type.</typeparam>
    /// <param name="name">The native column name.</param>
    /// <param name="type">The native column type.</param>
    /// <param name="readValue">Reads the application value from a row.</param>
    /// <param name="toStorage">Converts a non-null application value for storage.</param>
    /// <param name="fromStorage">Converts a non-null stored value for the application.</param>
    /// <param name="readKey">Reads the application value from a logical key for a key column.</param>
    /// <param name="nullable">Whether the column accepts null values.</param>
    /// <returns>The typed column declaration.</returns>
    [SuppressMessage("Design", "CA1000", Justification = "The column factory requires the row and key types.")]
    public static CassieProjectionColumn<TRow, TKey, TValue> CreateMapped<TValue, TStorage>(
        string name,
        CassieProjectionColumnType type,
        Func<TRow, TValue> readValue,
        Func<TValue, TStorage> toStorage,
        Func<TStorage, TValue> fromStorage,
        Func<TKey, TValue>? readKey = null,
        bool nullable = false
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(readValue);
        ArgumentNullException.ThrowIfNull(toStorage);
        ArgumentNullException.ThrowIfNull(fromStorage);
        var storageType = System.Nullable.GetUnderlyingType(typeof(TStorage)) ?? typeof(TStorage);
        var requiredType = type switch
        {
            CassieProjectionColumnType.Text or CassieProjectionColumnType.Json => typeof(string),
            CassieProjectionColumnType.Signed32 => typeof(int),
            CassieProjectionColumnType.BigInt => typeof(long),
            CassieProjectionColumnType.Numeric => typeof(decimal),
            CassieProjectionColumnType.Boolean => typeof(bool),
            CassieProjectionColumnType.DoublePrecision => typeof(double),
            CassieProjectionColumnType.Uuid => typeof(Guid),
            CassieProjectionColumnType.Bytes => typeof(byte[]),
            CassieProjectionColumnType.Timestamp => typeof(DateTimeOffset),
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };

        if (storageType != requiredType)
            throw new ArgumentException($"Column '{name}' stores {requiredType.Name} for type {type}.", nameof(type));

        if (nullable && default(TValue) is not null)
            throw new ArgumentException($"Column '{name}' needs a value type that can represent null.", nameof(nullable));

        return new CassieProjectionColumn<TRow, TKey, TValue>(name, type, row => Encode(readValue(row)),
            readKey is null ? null : key => Encode(readKey(key)), nullable, Decode);

        object? Encode(TValue value) => value is null ? null : toStorage(value);

        TValue Decode(DbDataReader reader, int ordinal) => nullable && reader.IsDBNull(ordinal)
            ? default!
            : fromStorage(reader.GetFieldValue<TStorage>(ordinal));
    }
}

/// <summary>A declared column with a typed value for the row factory.</summary>
/// <typeparam name="TRow">The application row.</typeparam>
/// <typeparam name="TKey">The logical key inside one projection scope.</typeparam>
/// <typeparam name="TValue">The application value type.</typeparam>
public sealed class CassieProjectionColumn<TRow, TKey, TValue> : CassieProjectionColumn<TRow, TKey>
{
    readonly Func<DbDataReader, int, TValue> _decode;

    internal CassieProjectionColumn(
        string name,
        CassieProjectionColumnType type,
        Func<TRow, object?> readValue,
        Func<TKey, object?>? readKey,
        bool nullable,
        Func<DbDataReader, int, TValue> decode
    ) : base(name, type, readValue, readKey, nullable) => _decode = decode;

    internal TValue Decode(CassieProjectionRow row, int ordinal) => _decode(row.Reader, ordinal);
}
