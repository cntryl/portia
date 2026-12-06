using Portia.Accounts.Common.Features.Transactions.Events;
using Portia.Accounts.Core.Features.Accounts.Aggregates;
using Portia.Accounts.Core.Features.Transactions.Aggregates;

namespace Portia.Accounts.Host.Persistence;

sealed class AccountProjectionReader(
    IDomainEventReader events,
    Func<IAccountProjectionView> projection,
    ProjectionFreshnessObserver observer,
    string? generation,
    LocalReadCache<AccountSnapshotKey, Result<AccountProjectionEntry?>>? cache,
    SemaphoreSlim? verificationSlots
) : IAccountReadRepository, IFreshness<AccountLookup, AccountReadModel?>
{
    public async ValueTask<Result<ProjectionObservation<AccountReadModel?>>> ObserveAsync(AccountLookup query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var identity = Identity(query.Tenant);
        var snapshot = await projection().ReadAsync(identity, query.AccountId, ct).ConfigureAwait(false);

        if (!snapshot.IsSuccess)
            return snapshot.Error;

        return await observer.ObserveAsync(identity, snapshot.Value.Balance, snapshot.Value.Checkpoint,
            snapshot.Value.Source, ct).ConfigureAwait(false);
    }

    public async ValueTask<Result<AccountReadModel>> GetAsync(TenantId tenant, Uuid accountId, CancellationToken ct)
    {
        var identity = Identity(tenant);
        var snapshot = cache is null
            ? await projection().ReadBalanceAsync(identity, accountId, ct).ConfigureAwait(false)
            : await cache.GetAsync(new AccountSnapshotKey(identity, accountId), ct).ConfigureAwait(false);

        if (!snapshot.IsSuccess)
            return snapshot.Error;

        // A shared snapshot must finish loading before a caller takes a slot for its own live checks.
        if (verificationSlots is not null)
            await verificationSlots.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            return await VerifyAsync(tenant, accountId, snapshot.Value, ct).ConfigureAwait(false);
        }
        finally
        {
            verificationSlots?.Release();
        }
    }

    internal async ValueTask<Result<AccountReadModel>> GetDirectAsync(TenantId tenant, Uuid accountId, CancellationToken ct)
    {
        var snapshot = await projection().ReadAsync(Identity(tenant), accountId, ct).ConfigureAwait(false);

        if (!snapshot.IsSuccess)
            return snapshot.Error;

        var balance = snapshot.Value.ForBalanceRead();
        return balance.IsSuccess
            ? await VerifyAsync(tenant, accountId, balance.Value, ct).ConfigureAwait(false)
            : balance.Error;
    }

    async ValueTask<Result<AccountReadModel>> VerifyAsync(
        TenantId tenant,
        Uuid accountId,
        AccountProjectionEntry? snapshot,
        CancellationToken ct
    )
    {
        try
        {
            if (!await VerifyAccountSnapshotAsync(tenant, accountId, snapshot, ct).ConfigureAwait(false))
                return RequestError.Unavailable("The selected balance projection cannot be confirmed against its event source.");
        }
        catch (InvalidEventCursorException)
        {
            return RequestError.Unavailable("The selected balance projection checkpoint does not match its event source.");
        }
        catch (Exception error) when (Retryability.IsRetryable(error) || error is TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            return RequestError.Unavailable("The account event source is temporarily unavailable.");
        }

        return snapshot?.Balance is { } balance ? balance : RequestError.NotFound("The account was not found.");
    }

    async ValueTask<bool> VerifyAccountSnapshotAsync(
        TenantId tenant,
        Uuid accountId,
        AccountProjectionEntry? snapshot,
        CancellationToken ct
    )
    {
        var opening = await events.ReadRecordAsync(Account.StreamFor(tenant, accountId), 0, ct).ConfigureAwait(false);

        if (snapshot is null)
            return opening is null;

        var history = snapshot.History;

        if (opening?.Event is not AccountOpened || history is not { Latest.Stream: not null } ||
            history.Opening != DomainEventPosition.FromRecord(opening))
        {
            return false;
        }

        if (history.Latest == history.Opening)
            return true;

        var latest = await events.ReadRecordAsync(history.Latest.Stream, history.Latest.Offset, ct).ConfigureAwait(false);
        return latest?.Event is TransactionPosted posting && posting.AccountId == accountId
            && latest.Stream == Transaction.StreamFor(tenant, posting.Metadata.AggregateId)
            && DomainEventPosition.FromRecord(latest) == history.Latest;
    }

    CheckpointIdentity Identity(TenantId tenant) =>
        new(AccountsPortiaExtensions.ProjectorName, EventStreamPattern.ForPattern(tenant.Value, AccountsPortiaExtensions.StreamArea), generation);
}
