using System.Globalization;
using System.Text;

namespace Cntryl.Portia;

sealed class FitzOperationalFrames(int configuredFrameSize)
{
    int _frameSize = configuredFrameSize;

    internal int Size => Volatile.Read(ref _frameSize);

    // The broker bounds batch responses by its own advertised limit. A client configured to
    // accept less must read one root at a time so multiple fitting values cannot overflow it.
    internal bool CanBatchResponses => Size == FitzLimits.MaxFrameSize;

    // GET_BATCH encodes a count, then a length-prefixed UTF-8 route and binary key per lookup.
    internal const int BatchHeaderBytes = FitzLimits.MinFrameSize + 4;
    internal static int BatchItemBytes(KvGetBatchRequest request) =>
        checked(8 + Encoding.UTF8.GetByteCount(request.Route) + request.Key.Length);

    internal bool TryLower(Exception exception, int attemptedLimit, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !TryGetLowerLimit(exception, out var limit) || limit >= attemptedLimit)
            return false;

        int current;

        do
        {
            current = Size;
        } while (limit < current && Interlocked.CompareExchange(ref _frameSize, limit, current) != current);

        return true;
    }

    internal static bool IsSizeRefusal(Exception exception) => TryGetLowerLimit(exception, out _) ||
        exception is KvException { DomainCode: FitzErrorCodes.KvReadResponseTooLarge } ||
        exception is KvException { DomainCode: 8, ErrorEffect: 0, Message: var message }
        && message.Contains("frame too large:", StringComparison.Ordinal) ||
        exception is ProtocolException { Message: var protocolMessage }
        && protocolMessage.StartsWith("Encoded frame length ", StringComparison.Ordinal)
        && protocolMessage.EndsWith(" exceeds the 1 MiB Wire 3 limit.", StringComparison.Ordinal);

    static bool TryGetLowerLimit(Exception exception, out int limit)
    {
        // SDK 4.6 exposes RequestWasNotSent but only includes the effective limit in the message.
        limit = 0;
        const string prefix = "Encoded frame length ";
        const string separator = " exceeds configured or negotiated limit ";

        if (exception is not ProtocolException { RequestWasNotSent: true, Message: var message }
            || !message.StartsWith(prefix, StringComparison.Ordinal) || !message.EndsWith('.'))
        {
            return false;
        }

        var middle = message.IndexOf(separator, StringComparison.Ordinal);
        return middle >= prefix.Length
            && int.TryParse(message.AsSpan(middle + separator.Length, message.Length - middle - separator.Length - 1),
                NumberStyles.None, CultureInfo.InvariantCulture, out limit)
            && limit >= FitzLimits.MinFrameSize && limit <= FitzLimits.MaxFrameSize;
    }
}
