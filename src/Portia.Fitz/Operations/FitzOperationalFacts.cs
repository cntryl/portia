using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Cntryl.Portia;

// The resource transaction owns the head and every fact it refers to. The reference range
// contains only fixed-size descriptors so Fitz can scan it without returning large values.
sealed class FitzOperationalFacts(IKvTransaction tx, ReadOnlyMemory<byte> root, int frameSize)
{
    internal const int MaxValueBytes = 512 * 1024;
    const int DescriptorSize = 8 + SHA256.HashSizeInBytes;
    const int ScanFrameLimit = ushort.MaxValue;
    const int ScanEnvelopeBytes = FitzLimits.MinFrameSize + 6;
    readonly string _prefix = "operations-facts-v1/" + Convert.ToHexStringLower(SHA256.HashData(root.Span));

    static ReadOnlySpan<byte> Magic => "portia-operations-facts\0"u8;

    const byte Version = 1;
    static int HeaderBytes => Magic.Length + 1 + sizeof(int);

    internal static Head ReadHead(ReadOnlyMemory<byte> value)
    {
        var bytes = value.Span;

        if (bytes.Length < HeaderBytes || !bytes.StartsWith(Magic) || bytes[Magic.Length] != Version)
            throw new InvalidDataException("The Fitz operational head has an unsupported encoding.");

        var count = BinaryPrimitives.ReadInt32BigEndian(bytes[(Magic.Length + 1)..]);
        return count >= 0
            ? new Head(count, value[HeaderBytes..])
            : throw new InvalidDataException("The Fitz operational head has an invalid fact count.");
    }

    internal Task WriteHeadAsync(ReadOnlyMemory<byte> body, int factCount, CancellationToken ct)
    {
        var value = new byte[HeaderBytes + body.Length];
        Magic.CopyTo(value);
        value[Magic.Length] = Version;
        BinaryPrimitives.WriteInt32BigEndian(value.AsSpan(Magic.Length + 1), factCount);
        body.CopyTo(value.AsMemory(HeaderBytes));
        return PutAsync(root, value, ct);
    }

    internal static string OrderedName(char kind, long orderRevision, int ordinal, long factRevision) =>
        string.Create(CultureInfo.InvariantCulture, $"{kind}/{orderRevision:D19}{ordinal:D10}/{factRevision:D19}");

    internal async ValueTask<bool> ContainsAsync(string name, CancellationToken ct) =>
        await tx.GetAsync(ReferenceKey(name), ct).ConfigureAwait(false) switch
        {
            KvFound => true,
            _ => false
        };

    internal async IAsyncEnumerable<Fact> ReadAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
        string? afterName = null,
        int maxScanItems = 256
    )
    {
        var prefix = _prefix + "/r/";
        var prefixBytes = Encoding.UTF8.GetBytes(prefix);
        var start = afterName is null ? prefixBytes : Encoding.UTF8.GetBytes(prefix + afterName);
        var end = Encoding.UTF8.GetBytes(EndOf(prefix));
        // The longest reference is the index's 64-character digest. A page also has a broker
        // limit independent of the configured connection's maximum frame.
        var items = (Math.Min(frameSize, ScanFrameLimit) - ScanEnvelopeBytes) /
            (8 + prefixBytes.Length + 64 + DescriptorSize);
        var query = new KvScanQuery(start, end, (uint)Math.Clamp(items, 1, maxScanItems), false, afterName is not null);

        await foreach (var pair in tx.ScanAllAsync(query, ct).ConfigureAwait(false))
        {
            var name = Encoding.UTF8.GetString(pair.Key.Span[prefixBytes.Length..]);
            var descriptor = pair.Value;

            if (descriptor.Length != DescriptorSize)
                throw new InvalidDataException("A Fitz operational fact has an invalid descriptor.");

            var length = BinaryPrimitives.ReadInt32BigEndian(descriptor.Span);
            var partSize = BinaryPrimitives.ReadInt32BigEndian(descriptor.Span[4..]);

            if (length <= 0 || partSize <= 0 || partSize > MaxValueBytes || partSize > length)
                throw new InvalidDataException("A Fitz operational fact has invalid part sizes.");

            var data = new ArrayBufferWriter<byte>(partSize);

            for (var offset = 0; offset < length;)
            {
                var expected = Math.Min(partSize, length - offset);
                var stored = await tx.GetAsync(PartKey(name, offset / partSize), ct).ConfigureAwait(false);

                if (stored is not KvFound found || found.Value.Length != expected)
                    throw new InvalidDataException("A Fitz operational fact has a missing or inconsistent part.");

                data.Write(found.Value.Span);
                offset += expected;
            }

            if (!SHA256.HashData(data.WrittenSpan).AsSpan().SequenceEqual(descriptor.Span[8..]))
                throw new InvalidDataException("A Fitz operational fact does not match its descriptor.");

            yield return new Fact(name, data.WrittenMemory, partSize, descriptor[8..]);
        }
    }

    internal async ValueTask InsertAsync(string name, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        var partSize = Math.Min(bytes.Length, ValueBudget(PartKey(name, 0)));

        if (partSize <= 0)
            throw OperationalJournalSizeException.Refused();

        var descriptor = new byte[DescriptorSize];
        BinaryPrimitives.WriteInt32BigEndian(descriptor, bytes.Length);
        BinaryPrimitives.WriteInt32BigEndian(descriptor.AsSpan(4), partSize);
        _ = SHA256.HashData(bytes.Span, descriptor.AsSpan(8));
        var reference = ReferenceKey(name);
        RequireSize(reference, descriptor);

        for (var offset = 0; offset < bytes.Length;)
        {
            var length = Math.Min(partSize, bytes.Length - offset);
            await tx.InsertAsync(PartKey(name, offset / partSize), bytes.Slice(offset, length), ct)
                .ConfigureAwait(false);
            offset += length;
        }

        await tx.InsertAsync(reference, descriptor, ct).ConfigureAwait(false);
    }

    internal async ValueTask DeleteAsync(string name, CancellationToken ct)
    {
        var prefix = DataPrefix(name);
        await tx.DeleteRangeAsync(Encoding.UTF8.GetBytes(prefix), Encoding.UTF8.GetBytes(EndOf(prefix)), ct)
            .ConfigureAwait(false);
        await tx.DeleteAsync(ReferenceKey(name), ct).ConfigureAwait(false);
    }

    internal Task PutAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value, CancellationToken ct)
    {
        RequireSize(key, value);
        return tx.PutAsync(key, value, ct);
    }

    void RequireSize(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value)
    {
        if (value.Length > ValueBudget(key))
            throw OperationalJournalSizeException.Refused();
    }

    int ValueBudget(ReadOnlyMemory<byte> key)
    {
        // Wire 3 header, transaction ID, and the three length prefixes for route, key and value.
        const int putOverhead = FitzLimits.MinFrameSize + 8 + 3 * 4;
        return Math.Min(MaxValueBytes, frameSize - putOverhead - Encoding.UTF8.GetByteCount(tx.Route) - key.Length);
    }

    ReadOnlyMemory<byte> ReferenceKey(string name) => Encoding.UTF8.GetBytes(_prefix + "/r/" + name);
    string DataPrefix(string name) => _prefix + "/d/" + name + "/";
    ReadOnlyMemory<byte> PartKey(string name, int index) =>
        Encoding.UTF8.GetBytes(DataPrefix(name) + index.ToString("D10", CultureInfo.InvariantCulture));

    static string EndOf(string prefix) => prefix[..^1] + "0";

    internal readonly record struct Head(int FactCount, ReadOnlyMemory<byte> Body)
    {
        internal void RequireFactCount(int count)
        {
            if (count != FactCount)
                throw new InvalidDataException("The Fitz operational head has a missing or inconsistent fact range.");
        }
    }

    internal sealed record Fact(string Name, ReadOnlyMemory<byte> Bytes, int PartSize, ReadOnlyMemory<byte> Digest);
}
