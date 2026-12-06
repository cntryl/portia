using System.Collections.Generic;
using System.Data.Common;

namespace Cntryl.Portia;

/// <summary>A result row consumed by the table's bound column readers.</summary>
public readonly struct CassieProjectionRow
{
    internal CassieProjectionRow(DbDataReader reader) => Reader = reader;

    internal DbDataReader Reader { get; }
}

/// <summary>Binds typed column readers when a projection table is declared.</summary>
/// <typeparam name="TRow">The application row.</typeparam>
/// <typeparam name="TKey">The logical key inside one projection scope.</typeparam>
public sealed class CassieProjectionColumnBindings<TRow, TKey>
{
    readonly Dictionary<CassieProjectionColumn<TRow, TKey>, int> _unbound = [];

    internal CassieProjectionColumnBindings(CassieProjectionColumn<TRow, TKey>[] columns)
    {
        for (var ordinal = 0; ordinal < columns.Length; ordinal++)
            _unbound.Add(columns[ordinal], ordinal);
    }

    /// <summary>Binds one column to its read conversion.</summary>
    /// <typeparam name="TValue">The column's application value type.</typeparam>
    /// <param name="column">The same column instance present in the table declaration.</param>
    /// <returns>A reader for the selected column.</returns>
    public Func<CassieProjectionRow, TValue> Read<TValue>(CassieProjectionColumn<TRow, TKey, TValue> column)
    {
        ArgumentNullException.ThrowIfNull(column);

        if (!_unbound.Remove(column, out var ordinal))
            throw new ArgumentException($"Column '{column.Name}' is undeclared or has already been bound.", nameof(column));

        return row => column.Decode(row, ordinal);
    }

    internal void EnsureComplete()
    {
        if (_unbound.Count > 0)
            throw new ArgumentException($"The row factory must bind column '{_unbound.Keys.First().Name}'.");
    }
}
