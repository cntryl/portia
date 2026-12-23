namespace Cntryl.Portia;

// Providers that can name the streams written last let a starting shard run their processors first.
interface IRecentStreamSource
{
    /// <summary>
    ///     Names the streams of the newest events in one realm, newest first, without deserializing them.
    ///     Callers use the result to order work, never to decide that a processor has nothing to do.
    /// </summary>
    /// <param name="realm">The concrete realm to read.</param>
    /// <param name="after">The position returned by an earlier read, or zero.</param>
    /// <param name="limit">The most events to read.</param>
    /// <param name="ct">Cancels the read.</param>
    ValueTask<RecentStreams> ReadRecentStreamsAsync(string realm, ulong after, int limit, CancellationToken ct);
}

readonly record struct RecentStream(EventStreamAddress Stream, ulong CommittedAt);

readonly record struct RecentStreams(IReadOnlyList<RecentStream> Items, ulong Position);
