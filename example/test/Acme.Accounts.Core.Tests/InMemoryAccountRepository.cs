using System;

namespace Acme.Accounts.Core.Tests;

sealed class InMemoryAccountRepository(
    TenantId servedTenant,
    AccountReadModel? initial,
    Func<CancellationToken, ValueTask<Result<AccountReadModel>>>? readCaughtUp = null
) : InMemoryProjectionStore, IAccountReadRepository, IAccountProjectionRepository
{
    readonly Dictionary<Uuid, AccountReadModel> _accounts = initial is null
        ? []
        : new Dictionary<Uuid, AccountReadModel> { [initial.AccountId] = initial };
    readonly Dictionary<Uuid, AccountProjectionHistory> _history = [];

    internal List<(Uuid Account, DomainEventPosition Latest)> Writes { get; } = [];

    public ValueTask<Result<AccountReadModel>> GetAsync(TenantId tenant, Uuid accountId, CancellationToken ct) =>
        ValueTask.FromResult<Result<AccountReadModel>>(tenant == servedTenant && _accounts.TryGetValue(accountId, out var balance)
            ? balance
            : RequestError.NotFound("The account was not found."));

    public ValueTask<Result<ProjectionObservation<AccountReadModel?>>> ReadWithFreshnessAsync(TenantId tenant, Uuid accountId, CancellationToken ct) =>
        ValueTask.FromResult<Result<ProjectionObservation<AccountReadModel?>>>(RequestError.Unavailable("This test has no source progress reader."));

    public ValueTask<Result<AccountReadModel>> ReadCaughtUpAsync(TenantId tenant, Uuid accountId, CancellationToken ct) =>
        readCaughtUp?.Invoke(ct) ??
        ValueTask.FromResult<Result<AccountReadModel>>(RequestError.Unavailable("This test has no source progress reader."));

    public ValueTask<(AccountReadModel? Balance, AccountProjectionHistory? History)> GetForUpdateAsync(
        Uuid accountId,
        CancellationToken ct
    ) => ValueTask.FromResult(ReadForUpdate(PendingWrites(), accountId));

    public ValueTask SaveAsync(AccountReadModel account, AccountProjectionHistory history, CancellationToken ct)
    {
        var id = account.AccountId;
        var pending = PendingWrites();
        AccountReadModel? previousAccount = null;
        AccountProjectionHistory? previousHistory = null;
        var previousWriteCount = 0;

        StageWrite(
            () =>
            {
                previousAccount = _accounts.GetValueOrDefault(id);
                previousHistory = _history.GetValueOrDefault(id);
                previousWriteCount = Writes.Count;
                _accounts[id] = account;
                _history[id] = history;
                Writes.Add((id, history.Latest));
            },
            () =>
            {
                if (previousAccount is null)
                {
                    _ = _accounts.Remove(id);
                }
                else
                {
                    _accounts[id] = previousAccount;
                }

                if (previousHistory is null)
                {
                    _ = _history.Remove(id);
                }
                else
                {
                    _history[id] = previousHistory;
                }

                if (Writes.Count > previousWriteCount)
                    Writes.RemoveAt(previousWriteCount);
            });
        pending[id] = new AccountProjectionEntry(account, history);
        return ValueTask.CompletedTask;
    }

    public ValueTask<Dictionary<Uuid, AccountProjectionEntry>> LoadBatchAsync(IReadOnlySet<Uuid> accountIds, CancellationToken ct)
    {
        var pending = PendingWrites();
        var loaded = new Dictionary<Uuid, AccountProjectionEntry>();

        foreach (var id in accountIds)
        {
            var (balance, history) = ReadForUpdate(pending, id);

            if (balance is not null && history is not null)
                loaded.Add(id, new AccountProjectionEntry(balance, history));
        }

        return ValueTask.FromResult(loaded);
    }

    public async ValueTask SaveBatchAsync(IReadOnlyCollection<AccountProjectionEntry> updates, CancellationToken ct)
    {
        foreach (var entry in updates)
            await SaveAsync(entry.Balance, entry.History, ct);
    }

    Dictionary<Uuid, AccountProjectionEntry> PendingWrites() =>
        GetBatchState(static () => new Dictionary<Uuid, AccountProjectionEntry>());

    (AccountReadModel? Balance, AccountProjectionHistory? History) ReadForUpdate(
        Dictionary<Uuid, AccountProjectionEntry> pending,
        Uuid id
    ) => pending.TryGetValue(id, out var entry)
        ? (entry.Balance, entry.History)
        : ReadCommitted(id);

    internal (AccountReadModel? Balance, AccountProjectionHistory? History) ReadCommitted(Uuid accountId) =>
        (_accounts.GetValueOrDefault(accountId), _history.GetValueOrDefault(accountId));
}
