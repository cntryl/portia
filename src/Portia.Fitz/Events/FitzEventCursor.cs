using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Cntryl.Portia;

/// <summary>Encodes Fitz pattern offsets as cursors bound to the route that issued them.</summary>
/// <remarks>
///     Readers over the same Fitz data share cursors. A cursor for another route, from another reader
///     kind, or in another format is rejected rather than resumed at an unrelated offset.
/// </remarks>
static class FitzEventCursor
{
    const string Prefix = "fitz";

    internal static EventCursor Encode(string route, ulong offset) =>
        new($"{Prefix}:{Binding(route)}:{offset.ToString(CultureInfo.InvariantCulture)}");

    internal static ulong Decode(EventCursor cursor, string route)
    {
        if (cursor == EventCursor.Start)
            return 0;

        var parts = cursor.Value!.Split(':');

        return parts.Length == 3 && parts[0] == Prefix &&
               string.Equals(parts[1], Binding(route), StringComparison.Ordinal) &&
               ulong.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var offset)
            ? offset
            : throw new InvalidEventCursorException();
    }

    static string Binding(string route) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(route)).AsSpan(0, 8));
}
