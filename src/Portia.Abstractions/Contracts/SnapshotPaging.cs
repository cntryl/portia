using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace Cntryl.Portia;

/// <summary>Issues forward continuations for an already ordered, bounded snapshot.</summary>
public static class SnapshotPaging
{
    const byte CursorVersion = 1;
    const int FingerprintOffset = 1 + sizeof(int);

    /// <summary>Reads a page from one stable query snapshot.</summary>
    /// <param name="snapshotId">An application identity for the query, scope, ordering, and snapshot revision.</param>
    /// <param name="items">Matching items in a unique, stable order.</param>
    /// <param name="request">The limits and continuation for the current page.</param>
    /// <typeparam name="T">The item type.</typeparam>
    /// <returns>The page or a validation error for invalid paging inputs.</returns>
    public static Result<Page<T>> ReadPage<T>(string snapshotId, IReadOnlyList<T> items, PageRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotId);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(request);

        if (request.Validate() is { } error)
            return error;

        var start = 0;
        Span<byte> cursorBytes = stackalloc byte[FingerprintOffset + SHA256.HashSizeInBytes];
        Span<byte> fingerprint = stackalloc byte[SHA256.HashSizeInBytes];
        _ = SHA256.HashData(Encoding.UTF8.GetBytes(snapshotId), fingerprint);

        if (request.Cursor is { } cursor)
        {
            if (cursor.Length != Base64Url.GetEncodedLength(cursorBytes.Length) ||
                Base64Url.DecodeFromChars(cursor, cursorBytes, out _, out var length) != OperationStatus.Done ||
                length != cursorBytes.Length || cursorBytes[0] != CursorVersion ||
                !cursorBytes[FingerprintOffset..].SequenceEqual(fingerprint))
            {
                return RequestError.Validation("The cursor does not match this page query.");
            }

            start = BinaryPrimitives.ReadInt32BigEndian(cursorBytes[1..]);

            if (start <= 0 || start >= items.Count)
                return RequestError.Validation("The cursor does not match this page query.");
        }

        var count = Math.Min(request.Limit, items.Count - start);
        var result = ImmutableArray.CreateBuilder<T>(count);
        var end = start + count;

        for (var index = start; index < end; index++)
            result.Add(items[index]);

        string? next = null;

        if (end < items.Count)
        {
            cursorBytes[0] = CursorVersion;
            BinaryPrimitives.WriteInt32BigEndian(cursorBytes[1..], end);
            fingerprint.CopyTo(cursorBytes[FingerprintOffset..]);
            next = Base64Url.EncodeToString(cursorBytes);
        }

        return new Page<T>(result.MoveToImmutable(), next, request.IncludeTotal ? items.Count : null);
    }
}
