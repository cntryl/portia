using System.Buffers;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;

namespace Cntryl.Portia;

/// <summary>Selects a declared table column and its paging direction.</summary>
/// <param name="column">A non-nullable column participating in the unique order.</param>
/// <param name="descending">Whether larger values appear first.</param>
public sealed class CassieProjectionPageOrder(string column, bool descending = false)
{
    internal string Column { get; } = column;
    internal bool Descending { get; } = descending;
}

/// <summary>Describes one keyset page over a scoped typed projection table.</summary>
public sealed class CassieProjectionPageOptions
{
    /// <summary>Creates options for a page of committed rows.</summary>
    /// <param name="order">The unique sort order. Include all logical key columns.</param>
    /// <param name="limit">The requested row count from 1 to 200.</param>
    /// <param name="cursor">The continuation returned by a previous page.</param>
    /// <param name="includeTotal">Whether to count all matching rows in a separate committed read.</param>
    /// <param name="filter">Optional application-owned SQL predicate with bound parameters.</param>
    /// <param name="parameters">Values referenced by the predicate, without the @ prefix. The names scope and page_* are reserved.</param>
    public CassieProjectionPageOptions(
        IReadOnlyList<CassieProjectionPageOrder> order,
        int limit,
        string? cursor = null,
        bool includeTotal = false,
        string? filter = null,
        IReadOnlyDictionary<string, object?>? parameters = null
    )
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, PageRequest.MaximumLimit);
        Order = order.ToArray();
        Limit = limit;
        Cursor = cursor;
        IncludeTotal = includeTotal;
        Filter = filter;
        Parameters = parameters?
            .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(static pair => pair.Value is byte[] bytes ? new KeyValuePair<string, object?>(pair.Key, bytes.ToArray()) : pair)
            .ToArray() ?? [];

        if (Parameters.Length == 0)
            return;

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (name, _) in Parameters)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name, nameof(parameters));

            if (!names.Add(name) || name.Equals("scope", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("page_", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Filter parameter names must be unique and may not use scope or page_*.", nameof(parameters));
            }
        }
    }

    /// <summary>Creates a Cassie keyset query from application paging controls and a provider-owned order and filter.</summary>
    /// <param name="order">The unique sort order. Include all logical key columns.</param>
    /// <param name="request">The forward-page controls received by the application.</param>
    /// <param name="filter">Optional application-owned SQL predicate with bound parameters.</param>
    /// <param name="parameters">Values referenced by the predicate, without the @ prefix.</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0026", Justification = "A required PageRequest selects the overload.")]
    public CassieProjectionPageOptions(
        IReadOnlyList<CassieProjectionPageOrder> order,
        PageRequest request,
        string? filter = null,
        IReadOnlyDictionary<string, object?>? parameters = null
    ) : this(order, (request ?? throw new ArgumentNullException(nameof(request))).Limit,
        request.Cursor, request.IncludeTotal, filter, parameters)
    {
    }

    internal CassieProjectionPageOrder[] Order { get; }
    internal int Limit { get; }
    internal string? Cursor { get; }
    internal bool IncludeTotal { get; }
    internal string? Filter { get; }
    internal KeyValuePair<string, object?>[] Parameters { get; }
}

/// <summary>A page of rows in the declared order.</summary>
/// <typeparam name="TRow">The materialized application row.</typeparam>
public sealed class CassieProjectionPage<TRow>
{
    /// <summary>Creates a materialized page from already ordered rows.</summary>
    /// <param name="rows">The ordered rows to expose.</param>
    /// <param name="cursor">The continuation when there are more rows.</param>
    /// <param name="total">The count when it was requested.</param>
    public CassieProjectionPage(IReadOnlyList<TRow> rows, string? cursor, long? total)
    {
        ArgumentNullException.ThrowIfNull(rows);
        Rows = rows;
        NextCursor = cursor;
        Total = total;
    }

    /// <summary>Gets the rows on this page.</summary>
    public IReadOnlyList<TRow> Rows { get; }

    /// <summary>Gets the continuation when another row was observed.</summary>
    public string? NextCursor { get; }

    /// <summary>Gets the separately observed count when requested.</summary>
    public long? Total { get; }

    /// <summary>Maps the rows to the public page shape and carries the continuation and count unchanged.</summary>
    /// <typeparam name="T">The application's output item type.</typeparam>
    /// <param name="map">Maps one materialized row to an output item.</param>
    /// <returns>Ordered mapped items with the original continuation and optional count.</returns>
    public Page<T> ToPage<T>(Func<TRow, T> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        return new Page<T>(Rows.Select(map).ToImmutableArray(), NextCursor, Total);
    }
}

public sealed partial class CassieProjectionTable<TRow, TKey>
{
    internal async ValueTask<Result<CassieProjectionPage<TRow>>> PageAsync(
        CassieProjectionReadSession read,
        string scope,
        CassieProjectionPageOptions options,
        CancellationToken ct
    )
    {
        var limit = options.Limit;
        var order = ResolveOrder(options.Order);
        var query = $"FROM {_table} WHERE {Scope} = @scope";

        if (!string.IsNullOrWhiteSpace(options.Filter))
            query += $" AND ({options.Filter})";

        var ordering = string.Join(", ", order.Select(static field =>
            field.Name + (field.Descending ? " DESC" : " ASC")));
        var fingerprint = Fingerprint(options, scope, ordering, query);
        var cursor = options.Cursor;
        var boundary = cursor is null ? null : DecodeCursor(cursor, order, fingerprint);

        if (cursor is not null && boundary is null)
            return RequestError.Validation("The cursor does not match this page query.");

        var after = boundary is null ? "" : " AND " + SeekPredicate(order);
        var rows = new List<TRow>(limit);
        string? next = null;

        await using (var select = read.CreateCommand($"SELECT {_fields} {query}{after} ORDER BY {ordering} LIMIT @page_limit"))
        {
            BindFilter(select, scope, options);
            Bind(select, "page_limit", limit + 1);

            if (boundary is not null)
            {
                for (var index = 0; index < boundary.Length; index++)
                    Bind(select, $"page_after_{index}", boundary[index]);
            }

            await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);

            while (rows.Count < limit && await reader.ReadAsync(ct).ConfigureAwait(false))
                rows.Add(_materialize(reader));

            if (rows.Count == limit)
            {
                // The driver exposes NUMERIC as CassieNumeric through GetValue. Typed columns and cursors use decimal.
                var key = order.Select(field => field.Type == CassieProjectionColumnType.Numeric
                    ? reader.GetDecimal(field.Ordinal)
                    : reader.GetValue(field.Ordinal)).ToArray();

                if (await reader.ReadAsync(ct).ConfigureAwait(false))
                    next = EncodeCursor(key, fingerprint);
            }
        }

        long? total = null;

        if (options.IncludeTotal)
        {
            await using var count = read.CreateCommand($"SELECT COUNT(*) {query}");
            BindFilter(count, scope, options);
            total = (long)(await count.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        }

        return new CassieProjectionPage<TRow>(rows.AsReadOnly(), next, total);
    }

    SortField[] ResolveOrder(CassieProjectionPageOrder[] order)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var fields = new SortField[order.Length];

        for (var index = 0; index < order.Length; index++)
        {
            var sort = order[index];
            ArgumentNullException.ThrowIfNull(sort);
            var ordinal = Array.FindIndex(_columns, column => column.Name == sort.Column);
            var column = ordinal < 0 ? null : _columns[ordinal];

            if (column is null || column.Nullable || column.Type is CassieProjectionColumnType.Json or CassieProjectionColumnType.DoublePrecision ||
                !names.Add(sort.Column))
            {
                throw new ArgumentException("Paging requires distinct, declared non-null columns with a stable ordering.", nameof(order));
            }

            fields[index] = new SortField(Identifier(column.Name), column.Type, ordinal, sort.Descending);
        }

        if (_keys.Any(key => !names.Contains(key.Name)))
            throw new ArgumentException("The sort order must include all key columns.", nameof(order));

        return fields;
    }

    static string SeekPredicate(SortField[] order)
    {
        var prefix = new List<string>();
        var comparisons = new List<string>();

        for (var index = 0; index < order.Length; index++)
        {
            var field = order[index];
            var parameter = $"@page_after_{index}";
            var operatorText = field.Descending ? "<" : ">";
            comparisons.Add("(" + string.Join(" AND ", prefix.Append($"{field.Name} {operatorText} {parameter}")) + ")");
            prefix.Add($"{field.Name} = {parameter}");
        }

        return "(" + string.Join(" OR ", comparisons) + ")";
    }

    static void BindFilter(DbCommand command, string scope, CassieProjectionPageOptions options)
    {
        Bind(command, "scope", scope);

        foreach (var (name, value) in options.Parameters)
            Bind(command, name, value);
    }

    static string Fingerprint(CassieProjectionPageOptions options, string scope, string ordering, string query)
    {
        var data = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(data);
        writer.WriteStartArray();
        writer.WriteStringValue(scope);
        writer.WriteStringValue(query);
        writer.WriteStringValue(ordering);

        foreach (var (name, value) in options.Parameters)
        {
            _ = Identifier(name);
            writer.WriteStringValue(name);
            writer.WriteStringValue(value?.GetType().FullName);
            WriteScalar(writer, value);
        }

        writer.WriteEndArray();
        writer.Flush();
        return Convert.ToHexString(SHA256.HashData(data.WrittenSpan));
    }

    static string EncodeCursor(object[] key, string fingerprint)
    {
        var data = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(data);
        writer.WriteStartArray();
        writer.WriteNumberValue(1);
        writer.WriteStringValue(fingerprint);

        foreach (var value in key)
            WriteScalar(writer, value);

        writer.WriteEndArray();
        writer.Flush();
        var cursor = Base64Url.EncodeToString(data.WrittenSpan);

        if (cursor.Length > PageRequest.MaximumCursorLength)
            throw new InvalidOperationException("The page key is too large to encode as a continuation.");

        return cursor;
    }

    static object[]? DecodeCursor(string cursor, SortField[] order, string fingerprint)
    {
        try
        {
            if (cursor.Length > PageRequest.MaximumCursorLength)
                return null;

            using var document = JsonDocument.Parse(Base64Url.DecodeFromChars(cursor));
            var data = document.RootElement;

            if (data.GetArrayLength() != order.Length + 2 || data[0].GetInt32() != 1 || data[1].GetString() != fingerprint)
                return null;

            var boundary = new object[order.Length];

            for (var index = 0; index < order.Length; index++)
                boundary[index] = ReadScalar(data[index + 2], order[index].Type);

            return boundary;
        }
        catch (Exception error) when (error is FormatException or JsonException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    static object ReadScalar(JsonElement value, CassieProjectionColumnType type) => type switch
    {
        CassieProjectionColumnType.Text => value.GetString() ?? throw new FormatException(),
        CassieProjectionColumnType.Signed32 => value.GetInt32(),
        CassieProjectionColumnType.BigInt => value.GetInt64(),
        CassieProjectionColumnType.Numeric => value.GetDecimal(),
        CassieProjectionColumnType.Boolean => value.GetBoolean(),
        CassieProjectionColumnType.Uuid => value.GetGuid(),
        CassieProjectionColumnType.Bytes => value.GetBytesFromBase64(),
        CassieProjectionColumnType.Timestamp => value.GetDateTimeOffset(),
        _ => throw new FormatException()
    };

    static void WriteScalar(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null or DBNull:
                writer.WriteNullValue();
                break;
            case string text:
                writer.WriteStringValue(text);
                break;
            case int number:
                writer.WriteNumberValue(number);
                break;
            case long number:
                writer.WriteNumberValue(number);
                break;
            case decimal number:
                writer.WriteNumberValue(number);
                break;
            case double number:
                writer.WriteNumberValue(number);
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            case Guid id:
                writer.WriteStringValue(id);
                break;
            case byte[] bytes:
                writer.WriteBase64StringValue(bytes);
                break;
            case DateTime time:
                writer.WriteStringValue(time);
                break;
            case DateTimeOffset time:
                writer.WriteStringValue(time);
                break;
            default:
                throw new ArgumentException("This paging value type is unsupported.", nameof(value));
        }
    }

    readonly record struct SortField(string Name, CassieProjectionColumnType Type, int Ordinal, bool Descending);
}
