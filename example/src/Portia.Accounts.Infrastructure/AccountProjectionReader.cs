namespace Portia.Accounts;

/// <summary>The committed balance, checkpoint, and source evidence read from the same projection snapshot.</summary>
/// <param name="Checkpoint">The projection's committed progress.</param>
/// <param name="Balance">The balance for the requested account, when present.</param>
/// <param name="Source">The source record that advanced the projection to its checkpoint.</param>
/// <param name="History">Evidence for the requested balance.</param>
public sealed record AccountProjectionSnapshot(
    ProjectionCheckpoint Checkpoint,
    AccountReadModel? Balance,
    DomainEventPosition? Source,
    AccountProjectionHistory? History
);

interface IAccountProjectionView
{
    ValueTask<Result<AccountProjectionSnapshot>> ReadAsync(CheckpointIdentity identity, Uuid account, CancellationToken ct);
}

sealed class AccountProjectionReader(AccountEventSource events, IAccountProjectionView projection, string? generation)
    : IAccountReadRepository
{
    public async ValueTask<Result<AccountReadModel>> GetAsync(TenantId tenant, Uuid accountId, CancellationToken ct)
    {
        var pattern = EventStreamPattern.ForPattern(tenant.Value, AccountFeature.StreamArea);
        var identity = new CheckpointIdentity(AccountFeature.ProjectorName, pattern, generation);
        var snapshot = await projection.ReadAsync(identity, accountId, ct).ConfigureAwait(false);

        if (!snapshot.IsSuccess)
            return snapshot.Error;

        var balance = snapshot.Value.Balance;
        var history = snapshot.Value.History;
        var stream = new EventStreamAddress(tenant.Value, AccountFeature.StreamArea, accountId.ToString());
        var resource = EventStreamPattern.ForPattern(stream.Realm, stream.Area, stream.Resource);
        var freshness = await events.ObserveAsync(async reader =>
        {
            var tail = await reader.GetTailCursorAsync(resource, ct).ConfigureAwait(false);

            if (balance is null)
                return tail == EventCursor.Start;

            if (tail == EventCursor.Start || history is null || history.Opening.Stream != stream || history.Latest.Stream != stream)
                return false;

            var latest = await reader.ReadRecordAsync(stream, history.Latest.Offset, ct).ConfigureAwait(false);
            return latest is not null && latest.NextCursor == tail && DomainEventPosition.FromRecord(latest) == history.Latest
                && (history.Latest == history.Opening || await history.Opening.MatchesAsync(reader, ct).ConfigureAwait(false));
        }).ConfigureAwait(false);

        if (!freshness.IsSuccess)
            return freshness.Error;

        if (!freshness.Value)
            return RequestError.Unavailable("The selected balance projection cannot be confirmed against its event source.");

        return balance is null ? RequestError.NotFound("The account was not found.") : balance;
    }
}
