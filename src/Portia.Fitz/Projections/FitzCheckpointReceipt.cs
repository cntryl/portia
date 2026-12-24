using System.Text;
using System.Text.Json;

namespace Cntryl.Portia;

// The receipt and cursor share a transaction. A cursor-only write must remove the prior
// receipt even if the same cursor is written again after a reset.
sealed record FitzCheckpointReceipt(string Cursor, DomainEventPosition Source)
{
    static ReadOnlyMemory<byte> Key(CheckpointIdentity identity) =>
        Encoding.UTF8.GetBytes(string.Join('\0', "portia-filtered-checkpoint", identity.ComponentName,
            identity.Pattern, identity.RebuildId ?? string.Empty));

    internal static Task WriteAsync(
        IKvTransaction transaction,
        CheckpointIdentity identity,
        ProjectionCheckpoint checkpoint,
        DomainEventPosition? source,
        CancellationToken ct
    )
    {
        var key = Key(identity);

        if (source is null)
            return transaction.DeleteAsync(key, ct);

        var receipt = new FitzCheckpointReceipt(checkpoint.Cursor.ToString(), source);
        return transaction.PutAsync(key, JsonSerializer.SerializeToUtf8Bytes(receipt, FitzJsonContext.Default.FitzCheckpointReceipt), ct);
    }

    internal static async ValueTask<DomainEventPosition?> ReadAsync(
        IKvClient client,
        string route,
        CheckpointIdentity identity,
        ProjectionCheckpoint checkpoint,
        CancellationToken ct
    )
    {
        var result = await FitzKvCheckpoints.GetAsync(client, route, Key(identity), ct).ConfigureAwait(false);

        if (result is not KvFound found)
            return null;

        var receipt = JsonSerializer.Deserialize(found.Value.Span, FitzJsonContext.Default.FitzCheckpointReceipt)
                      ?? throw new InvalidDataException("The checkpoint receipt is missing.");

        if (!string.Equals(receipt.Cursor, checkpoint.Cursor.ToString(), StringComparison.Ordinal))
            return null;

        if (receipt.Source is not { Stream: { } stream } ||
            !FitzEventStreamPatternOffsets.Matches(stream, identity.Pattern))
        {
            throw new InvalidDataException("The checkpoint receipt has invalid source evidence.");
        }

        return receipt.Source;
    }
}
