using System.Text;
using System.Text.Json;

namespace Cntryl.Portia;

// Preserve the cursor bytes read and written by older workers. The receipt is a second key in
// the same transaction. If an older worker advances the cursor, the receipt no longer applies.
sealed record FitzFilteredCheckpointReceipt(string Cursor, DomainEventPosition Source)
{
    internal static ReadOnlyMemory<byte> Key(CheckpointIdentity identity) =>
        Encoding.UTF8.GetBytes(string.Join('\0', "portia-filtered-checkpoint", identity.ComponentName,
            identity.Pattern, identity.RebuildId ?? string.Empty));

    internal static byte[] Encode(ProjectionCheckpoint checkpoint, DomainEventPosition source) =>
        JsonSerializer.SerializeToUtf8Bytes(new FitzFilteredCheckpointReceipt(checkpoint.Cursor.ToString(), source),
            FitzJsonContext.Default.FitzFilteredCheckpointReceipt);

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

        var receipt = JsonSerializer.Deserialize(found.Value.Span, FitzJsonContext.Default.FitzFilteredCheckpointReceipt)
                      ?? throw new InvalidDataException("The filtered checkpoint receipt is missing.");

        if (!string.Equals(receipt.Cursor, checkpoint.Cursor.ToString(), StringComparison.Ordinal))
            return null;

        if (receipt.Source is not { Stream: { } stream } ||
            !FitzEventStreamPatternOffsets.Matches(stream, identity.Pattern))
        {
            throw new InvalidDataException("The filtered checkpoint receipt has invalid source evidence.");
        }

        return receipt.Source;
    }
}
