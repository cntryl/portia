using System.Buffers.Binary;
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
    const string Prefix = "fitz:";
    const string HexFormat = "x16";
    const int HashLength = 16;
    const int OffsetStart = 5 + HashLength + 1;

    internal static Binding Bind(string route)
    {
        var byteCount = Encoding.UTF8.GetByteCount(route);
        Span<byte> shortRoute = stackalloc byte[256];
        var encoded = byteCount <= shortRoute.Length ? shortRoute[..byteCount] : new byte[byteCount];
        _ = Encoding.UTF8.GetBytes(route, encoded);
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        _ = SHA256.HashData(encoded, digest);
        return new Binding(BinaryPrimitives.ReadUInt64BigEndian(digest));
    }

    internal static EventCursor Encode(string route, ulong offset) => Bind(route).Encode(offset);

    internal static ulong Decode(EventCursor cursor, string route) => cursor == EventCursor.Start ? 0 : Bind(route).Decode(cursor);

    internal readonly struct Binding(ulong digest)
    {
        internal EventCursor Encode(ulong offset) =>
            new(string.Create(CultureInfo.InvariantCulture, $"{Prefix}{digest:x16}:{offset}"));

        internal ulong Decode(EventCursor cursor)
        {
            if (cursor == EventCursor.Start)
                return 0;

            var value = cursor.Value.AsSpan();
            Span<char> expected = stackalloc char[HashLength];
            _ = digest.TryFormat(expected, out _, HexFormat, CultureInfo.InvariantCulture);
            return value.Length > OffsetStart && value.StartsWith(Prefix, StringComparison.Ordinal) &&
                   value.Slice(Prefix.Length, HashLength).SequenceEqual(expected) && value[OffsetStart - 1] == ':' &&
                   ulong.TryParse(value[OffsetStart..], NumberStyles.None, CultureInfo.InvariantCulture, out var offset)
                ? offset
                : throw new InvalidEventCursorException();
        }
    }
}
