using System.Globalization;
using Acme.Accounts.Common.Features.Transactions.Events;
using Acme.Accounts.Core.Features.Accounts.Aggregates;
using Acme.Accounts.Core.Features.Transactions.Aggregates;
using Acme.Accounts.Core.Features.Transactions.Ports;

namespace Acme.Accounts.Host.Persistence;

sealed class AccountProjectionReader(
    IDomainEventReader events,
    Func<IAccountProjectionView> projection,
    ProjectionFreshnessObserver observer,
    ProjectorIdentity identity,
    LocalReadCache<AccountSnapshotKey, Result<AccountProjectionEntry?>>? cache,
    SemaphoreSlim? verificationSlots
) : IAccountReadRepository, IPostingPeriodHint
{
    public async ValueTask<Result<ProjectionObservation<AccountReadModel?>>> ReadWithFreshnessAsync(
        TenantId tenant,
        Uuid accountId,
        CancellationToken ct
    )
    {
        var bound = identity.Checkpoint.BindTenant(tenant);
        var read = await projection().ReadAsync(bound, accountId, ct).ConfigureAwait(false);

        if (read.IsSuccess && read.Value.Identity != bound &&
            (identity.ModelVersion is null || read.Value.Identity.Pattern != bound.Pattern ||
                read.Value.Identity.ComponentName != bound.ComponentName))
        {
            return RequestError.Unavailable("The balance projection returned progress for a different source.");
        }

        var observation = await observer.ObserveAsync(read, ct).ConfigureAwait(false);
        return observation.Map(static value => new ProjectionObservation<AccountReadModel?>(value.Model?.Balance, value.Freshness));
    }

    public async ValueTask<Result<AccountReadModel>> ReadCaughtUpAsync(TenantId tenant, Uuid accountId, CancellationToken ct)
    {
        var result = await ReadWithFreshnessAsync(tenant, accountId, ct).ConfigureAwait(false);

        if (!result.IsSuccess)
            return result.Error;

        if (result.Value.Freshness.Status != ProjectionFreshnessStatus.CaughtUp)
            return RequestError.Unavailable("The balance projection could not be confirmed as caught up.");

        return result.Value.Model is { } balance
            ? balance
            : RequestError.Unavailable("The balance projection does not contain this account.");
    }

    async ValueTask<long?> IPostingPeriodHint.ReadAsync(TenantId tenant, Uuid accountId, CancellationToken ct)
    {
        var bound = identity.Checkpoint.BindTenant(tenant);
        Result<AccountProjectionEntry?> snapshot;

        try
        {
            snapshot = await ReadSnapshotAsync(bound, accountId, ct).ConfigureAwait(false);
        }
        catch (LocalReadCacheCapacityException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }

        if (!snapshot.IsSuccess || snapshot.Value is not { } entry)
            return null;

        var stream = entry.History.Latest.Stream;
        var first = BalancePeriod.StreamFor(tenant, accountId, 0);
        var prefix = first.Resource.AsSpan(0, first.Resource.Length - 1);

        return stream.Realm == first.Realm && stream.Area == first.Area &&
            stream.Resource.AsSpan().StartsWith(prefix, StringComparison.Ordinal) &&
            long.TryParse(stream.Resource.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var period)
            ? period : null;
    }

    public async ValueTask<Result<AccountReadModel>> GetAsync(TenantId tenant, Uuid accountId, CancellationToken ct)
    {
        var bound = identity.Checkpoint.BindTenant(tenant);
        Result<AccountProjectionEntry?> snapshot;

        try
        {
            snapshot = await ReadSnapshotAsync(bound, accountId, ct).ConfigureAwait(false);
        }
        catch (LocalReadCacheCapacityException)
        {
            ct.ThrowIfCancellationRequested();
            return RequestError.Unavailable("The balance projection is temporarily overloaded.");
        }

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

    ValueTask<Result<AccountProjectionEntry?>> ReadSnapshotAsync(CheckpointIdentity bound, Uuid accountId, CancellationToken ct) =>
        cache is null
            ? projection().ReadBalanceAsync(bound, accountId, ct)
            : cache.GetAsync(new AccountSnapshotKey(bound, accountId), ct);

    internal async ValueTask<Result<AccountReadModel>> GetDirectAsync(TenantId tenant, Uuid accountId, CancellationToken ct)
    {
        var bound = identity.Checkpoint.BindTenant(tenant);
        var snapshot = await projection().ReadAsync(bound, accountId, ct).ConfigureAwait(false);

        if (!snapshot.IsSuccess)
            return snapshot.Error;

        return await VerifyAsync(tenant, accountId, snapshot.Value.Model, ct).ConfigureAwait(false);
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

        if (latest is null || DomainEventPosition.FromRecord(latest) != history.Latest)
            return false;

        return latest.Event switch
        {
            BalanceSettled { Accepted: true } settled when settled.AccountId == accountId =>
                latest.Stream == BalancePeriod.StreamFor(tenant, accountId, settled.Period),
            TransactionPosted posting when posting.AccountId == accountId && posting.Metadata.AggregateVersion == 1 =>
                latest.Stream == Transaction.StreamFor(tenant, posting.Metadata.AggregateId),
            _ => false
        };
    }
}
