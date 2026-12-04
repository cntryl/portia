namespace Portia.Accounts;

/// <summary>Query-side repository for the account projection.</summary>
public interface IAccountReadRepository
{
    /// <summary>Reads a projected account or reports why the read cannot be answered.</summary>
    ValueTask<Result<AccountReadModel>> GetAsync(TenantId tenant, Uuid accountId, CancellationToken ct);
}

/// <summary>Repository writes performed by the pure account projector.</summary>
public interface IAccountProjectionRepository
{
    /// <summary>Reads the account value from the currently open projection transaction.</summary>
    ValueTask<AccountReadModel?> GetForUpdateAsync(Uuid accountId, CancellationToken ct);

    /// <summary>Reads the checkpoint and source evidence from the currently open projection transaction.</summary>
    ValueTask<(ProjectionCheckpoint Checkpoint, AccountProjectionSource? Source)> GetProgressAsync(
        CheckpointIdentity identity,
        CancellationToken ct
    );

    /// <summary>Writes the updated balance and its source evidence in the same projection transaction.</summary>
    ValueTask SaveAsync(AccountReadModel account, AccountProjectionSource source, CancellationToken ct);
}


/// <summary>Identifies one committed source record that contributed to a projection generation.</summary>
/// <param name="Stream">The actual resource stream that contained the event.</param>
/// <param name="Offset">The event's physical offset within the resource.</param>
/// <param name="EventId">The identity of the committed event at that position.</param>
public sealed record AccountProjectionSource(EventStreamAddress Stream, ulong Offset, Uuid EventId)
{
    /// <summary>Checks that the event still exists at its recorded position in the current source.</summary>
    public async ValueTask<bool> MatchesAsync(IDomainEventReader events, CancellationToken ct)
    {
        await using var records = events.ReadAsync(Stream, Offset, ct).GetAsyncEnumerator(ct);
        return await records.MoveNextAsync().ConfigureAwait(false)
            && records.Current.Stream == Stream
            && records.Current.ResourceOffset == Offset
            && records.Current.Event.Metadata.EventId == EventId;
    }
}
