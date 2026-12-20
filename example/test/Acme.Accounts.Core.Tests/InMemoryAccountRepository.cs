using System;
using System.Linq;
using Acme.Accounts.Core.Features.Accounts.Serialization;

namespace Acme.Accounts.Core.Tests;

sealed class InMemoryAccountRepository : InMemoryProjectionStore, IAccountReadRepository, IAccountProjectionRepository
{
    readonly TenantId _servedTenant;
    readonly AccountReadModel? _initial;
    readonly Func<CancellationToken, ValueTask<Result<AccountReadModel>>>? _readCaughtUp;
    readonly CheckpointIdentity _identity;
    readonly InMemoryProjectionTable<Uuid, AccountProjectionEntry> _accounts;

    internal InMemoryAccountRepository(
        TenantId servedTenant,
        AccountReadModel? initial,
        Func<CancellationToken, ValueTask<Result<AccountReadModel>>>? readCaughtUp = null
    )
    {
        _servedTenant = servedTenant;
        _initial = initial;
        _readCaughtUp = readCaughtUp;
        _identity = new(AccountsPortiaExtensions.ProjectorName,
            EventStreamPattern.ForPattern(servedTenant.Value, AccountsPortiaExtensions.StreamArea));
        _accounts = new(this, AccountsJsonContext.Default.AccountProjectionEntry,
            batchLimit: IAccountProjectionRepository.MaxBatchSize);
    }

    internal List<(Uuid Account, DomainEventPosition Latest)> Writes { get; } = [];

    public async ValueTask<Result<AccountReadModel>> GetAsync(TenantId tenant, Uuid accountId, CancellationToken ct)
    {
        if (tenant != _servedTenant)
            return RequestError.NotFound("The account was not found.");

        var (balance, _) = await ReadCommittedAsync(accountId, ct);
        return balance is null ? RequestError.NotFound("The account was not found.") : balance;
    }

    public ValueTask<Result<ProjectionObservation<AccountReadModel?>>> ReadWithFreshnessAsync(TenantId tenant, Uuid accountId, CancellationToken ct) =>
        ValueTask.FromResult<Result<ProjectionObservation<AccountReadModel?>>>(RequestError.Unavailable("This test has no source progress reader."));

    public ValueTask<Result<AccountReadModel>> ReadCaughtUpAsync(TenantId tenant, Uuid accountId, CancellationToken ct) =>
        _readCaughtUp?.Invoke(ct) ??
        ValueTask.FromResult<Result<AccountReadModel>>(RequestError.Unavailable("This test has no source progress reader."));

    public async ValueTask<(AccountReadModel? Balance, AccountProjectionHistory? History)> GetForUpdateAsync(
        ProjectionWriteBatch batch,
        Uuid accountId,
        CancellationToken ct
    ) => BalanceAndHistory(accountId, await batch.Writer(_accounts).GetAsync(accountId, ct));

    public async ValueTask SaveAsync(ProjectionWriteBatch batch, AccountReadModel account, AccountProjectionHistory history, CancellationToken ct)
    {
        await batch.Writer(_accounts).PutAsync(account.AccountId, new AccountProjectionEntry(account, history), ct);
        ObserveWrite(batch, account.AccountId, history.Latest);
    }

    public async ValueTask<Dictionary<Uuid, AccountProjectionEntry>> LoadBatchAsync(
        ProjectionWriteBatch batch,
        IReadOnlySet<Uuid> accountIds,
        CancellationToken ct
    ) => (await batch.Writer(_accounts).GetManyAsync(accountIds, ct)).ToDictionary();

    public async ValueTask SaveBatchAsync(ProjectionWriteBatch batch, IReadOnlyCollection<AccountProjectionEntry> updates, CancellationToken ct)
    {
        await batch.Writer(_accounts).PutManyAsync(updates.Select(static entry => KeyValuePair.Create(entry.Balance.AccountId, entry)).ToArray(), ct);

        foreach (var entry in updates)
            ObserveWrite(batch, entry.Balance.AccountId, entry.History.Latest);
    }

    internal async ValueTask<(AccountReadModel? Balance, AccountProjectionHistory? History)> ReadCommittedAsync(Uuid accountId, CancellationToken ct)
    {
        var snapshot = await _accounts.ReadSnapshotAsync(_identity, accountId, ct);
        return BalanceAndHistory(accountId, snapshot.Value.Model);
    }

    (AccountReadModel? Balance, AccountProjectionHistory? History) BalanceAndHistory(Uuid accountId, AccountProjectionEntry? entry) =>
        entry is not null ? (entry.Balance, entry.History) : (_initial?.AccountId == accountId ? _initial : null, null);

    // Keep the fixture's commit trace for assertions about posting groups.
    void ObserveWrite(ProjectionWriteBatch batch, Uuid id, DomainEventPosition source)
    {
        var position = 0;
        StageWrite(batch, () =>
        {
            position = Writes.Count;
            Writes.Add((id, source));
        }, () => Writes.RemoveAt(position));
    }
}
