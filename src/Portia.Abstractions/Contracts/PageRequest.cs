using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Cntryl.Portia;

/// <summary>Requests the next page of an ordered query.</summary>
/// <param name="Cursor">The continuation returned by that query. Omit it to start from the beginning.</param>
/// <param name="Limit">The maximum number of items to return.</param>
/// <param name="IncludeTotal">Whether to request the total across all matching items.</param>
[Description("Selects a page of an ordered query.")]
public sealed record PageRequest(
    [property: JsonPropertyName(PageRequest.CursorName), StringLength(PageRequest.MaximumCursorLength, MinimumLength = 1)]
    [property: Description("Continuation from the previous page of this query.")]
    string? Cursor = null,
    [property: JsonPropertyName(PageRequest.LimitName), Range(1, PageRequest.MaximumLimit)]
    [property: Description("Maximum number of items to return.")]
    int Limit = PageRequest.DefaultLimit,
    [property: JsonPropertyName(PageRequest.IncludeTotalName)]
    [property: Description("Request the total count of matching items.")]
    bool IncludeTotal = false
)
{
    internal const string CursorName = "cursor";
    internal const string LimitName = "limit";
    internal const string IncludeTotalName = "includeTotal";

    /// <summary>The number of items requested when the client does not select a limit.</summary>
    public const int DefaultLimit = 50;

    /// <summary>The largest portable page size.</summary>
    public const int MaximumLimit = 200;

    /// <summary>The largest portable continuation length in characters.</summary>
    public const int MaximumCursorLength = 65_536;

    internal RequestError? Validate() => Limit is < 1 or > MaximumLimit
        ? RequestError.Validation($"The page limit must be between 1 and {MaximumLimit}.")
        : Cursor is { Length: 0 or > MaximumCursorLength }
            ? RequestError.Validation("The page cursor has an invalid length.")
            : null;
}
