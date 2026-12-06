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
    internal static Binding Bind(string route) => new($"fitz:{Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(route)).AsSpan(0, 8))}:");

    internal static EventCursor Encode(string route, ulong offset) => Bind(route).Encode(offset);

    internal static ulong Decode(EventCursor cursor, string route) => cursor == EventCursor.Start ? 0 : Bind(route).Decode(cursor);

    internal readonly struct Binding(string prefix)
    {
        internal EventCursor Encode(ulong offset) => new(string.Create(CultureInfo.InvariantCulture, $"{prefix}{offset}"));

        internal ulong Decode(EventCursor cursor)
        {
            if (cursor == EventCursor.Start)
                return 0;

            var value = cursor.Value!;
            return value.StartsWith(prefix, StringComparison.Ordinal) &&
                   ulong.TryParse(value.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var offset)
                ? offset
                : throw new InvalidEventCursorException();
        }
    }
}
