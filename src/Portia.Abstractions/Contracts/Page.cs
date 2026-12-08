using System.Collections.Immutable;
using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Cntryl.Portia;

/// <summary>One page of results from an ordered query.</summary>
/// <typeparam name="T">The item type.</typeparam>
/// <param name="Items">The items in query order.</param>
/// <param name="NextCursor">The continuation when more items are available.</param>
/// <param name="Total">The total count when available and requested.</param>
[Description("A page of results from an ordered query.")]
public sealed record Page<T>(
    [property: JsonPropertyName("items"), Description("Items in query order.")]
    ImmutableArray<T> Items,
    [property: JsonPropertyName("nextCursor"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [property: Description("Continuation for the next page, when available.")]
    string? NextCursor = null,
    [property: JsonPropertyName("total"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [property: Description("Total number of matching items, when requested and available.")]
    long? Total = null
);
