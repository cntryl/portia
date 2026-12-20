using System.Text.Json;

namespace Cntryl.Portia;

public abstract partial class FitzKvProjectionStore
{
    const string SourceFormat = "portia-projection-progress-v1";
    static ReadOnlySpan<byte> ProgressPrefix => "portia-projection-progress-v1\0"u8;

    async ValueTask<DomainEventPosition?> IProjectionSourceStore.ReadCheckpointSourceAsync(
        ProjectionBatchContext context,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(context);
        await using var transaction = await BeginReadAsync(context.Identity, ct).ConfigureAwait(false);
        var (checkpoint, source) = await ReadProgressAsync(transaction, context.Identity, ct).ConfigureAwait(false);

        if (checkpoint != context.Checkpoint)
            throw new ProjectionConcurrencyException("The Fitz projection checkpoint changed. Reload progress before replay.");

        return source;
    }

    ValueTask IProjectionSourceStore.StageCheckpointSourceAsync(ProjectionWriteBatch batch, DomainEventPosition source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(source);
        ct.ThrowIfCancellationRequested();
        var active = batch.GetState<Batch>(_writeOwner);

        if (source.Stream is null || !FitzEventStreamPatternOffsets.Matches(source.Stream, batch.Identity.Pattern))
            throw new ArgumentException("The source event must belong to the active projection's stream pattern.", nameof(source));

        active.Source = source;
        return ValueTask.CompletedTask;
    }

    /// <summary>Reads checkpoint and optional source evidence from the same snapshot as projection data.</summary>
    /// <param name="transaction">The committed read transaction for the projection identity.</param>
    /// <param name="identity">The projection identity pinned by the transaction.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The committed checkpoint and its source evidence.</returns>
    protected internal async ValueTask<(ProjectionCheckpoint Checkpoint, DomainEventPosition? Source)> ReadProgressAsync(
        IKvTransaction transaction,
        CheckpointIdentity identity,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(identity);
        EnsureOwnProjector(identity);
        var stored = await transaction.GetAsync(FitzKvCheckpoints.Key(identity), ct).ConfigureAwait(false);

        try
        {
            return DecodeProgress(stored, identity);
        }
        catch (InvalidDataException error)
        {
            throw new FitzKvProjectionFormatException(SourceFormat, error);
        }
    }

    internal static (ProjectionCheckpoint Checkpoint, DomainEventPosition? Source) DecodeProgress(
        KvGetResult stored,
        CheckpointIdentity identity
    )
    {
        if (stored is not KvFound found)
            return (ProjectionCheckpoint.Start, null);

        if (!IsProjectionProgress(found.Value.Span))
            throw UnsupportedProgress();

        try
        {
            var receipt = JsonSerializer.Deserialize(found.Value.Span[ProgressPrefix.Length..], FitzJsonContext.Default.FitzProjectionSourceReceipt);

            if (receipt is not { Cursor: { } cursor } ||
                receipt.Position is { } position &&
                (cursor.Length == 0 || position.Stream is null || !FitzEventStreamPatternOffsets.Matches(position.Stream, identity.Pattern)))
            {
                throw UnsupportedProgress();
            }

            return (cursor.Length == 0 ? ProjectionCheckpoint.Start : new ProjectionCheckpoint(new EventCursor(cursor)),
                receipt.Position);
        }
        catch (JsonException error)
        {
            throw UnsupportedProgress(error);
        }
    }

    static InvalidDataException UnsupportedProgress(Exception? inner = null) =>
        new("The stored Fitz projection checkpoint is unsupported. Rebuild into a new projection generation.", inner);

    internal static bool IsProjectionProgress(ReadOnlySpan<byte> value) => value.StartsWith(ProgressPrefix);

    internal static ReadOnlyMemory<byte> EncodeProgress(ProjectionCheckpoint checkpoint, DomainEventPosition? source = null)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new FitzProjectionSourceReceipt(checkpoint.Cursor.ToString(), source),
            FitzJsonContext.Default.FitzProjectionSourceReceipt);
        var receipt = new byte[checked(ProgressPrefix.Length + payload.Length)];
        ProgressPrefix.CopyTo(receipt);
        payload.CopyTo(receipt, ProgressPrefix.Length);
        return receipt;
    }
}

sealed record FitzProjectionSourceReceipt(string Cursor, DomainEventPosition? Position);
