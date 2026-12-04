namespace Portia.Accounts;

/// <summary>The committed balance, checkpoint, and source evidence read from the same projection snapshot.</summary>
/// <param name="Checkpoint">The projection's committed progress.</param>
/// <param name="Balance">The balance for the requested account, when present.</param>
/// <param name="Source">The most recent business event represented by this projection.</param>
public sealed record AccountProjectionSnapshot(
    ProjectionCheckpoint Checkpoint,
    AccountReadModel? Balance,
    AccountProjectionSource? Source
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
        var tail = await events.ObserveAsync(reader => reader.GetTailCursorAsync(pattern, ct)).ConfigureAwait(false);

        if (!tail.IsSuccess)
            return tail.Error;

        var snapshot = await projection.ReadAsync(identity, accountId, ct).ConfigureAwait(false);

        if (!snapshot.IsSuccess)
            return snapshot.Error;

        var (checkpoint, balance, source) = snapshot.Value;
        var freshness = await events.ObserveAsync(async reader =>
        {
            var position = checkpoint.Cursor;

            if (position != tail.Value)
            {
                if (reader is not IDomainEventCursorComparer comparer
                    || comparer.Compare(pattern, position, tail.Value) < 0)
                {
                    return false;
                }

                // A worker may advance after the initial sample. Check that the newer position actually exists.
                var current = await reader.GetTailCursorAsync(pattern, ct).ConfigureAwait(false);

                if (comparer.Compare(pattern, position, current) > 0)
                    return false;
            }

            if (source is { } evidence)
                return await evidence.MatchesAsync(reader, ct).ConfigureAwait(false);

            return checkpoint == ProjectionCheckpoint.Start && balance is null;
        }).ConfigureAwait(false);

        if (!freshness.IsSuccess)
            return freshness.Error;

        if (!freshness.Value)
            return RequestError.Unavailable("The selected balance projection cannot be confirmed against its event source.");

        return balance is null ? RequestError.NotFound("The account was not found.") : balance;
    }
}
