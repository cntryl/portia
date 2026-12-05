namespace Portia.Accounts.Core.Tests;

sealed class InMemoryAccountRepository(TenantId servedTenant, AccountReadModel? initial)
    : InMemoryProjectionStore, IAccountReadRepository, IAccountProjectionRepository, IFreshness<AccountLookup, AccountReadModel?>
{
    readonly Dictionary<Uuid, AccountReadModel> _accounts = initial is null
        ? []
        : new Dictionary<Uuid, AccountReadModel> { [initial.AccountId] = initial };
    readonly Dictionary<Uuid, AccountProjectionHistory> _history = [];

    public ValueTask<Result<AccountReadModel>> GetAsync(TenantId tenant, Uuid accountId, CancellationToken ct) =>
        ValueTask.FromResult<Result<AccountReadModel>>(tenant == servedTenant && _accounts.TryGetValue(accountId, out var balance)
            ? balance
            : RequestError.NotFound("The account was not found."));

    public ValueTask<Result<ProjectionObservation<AccountReadModel?>>> ObserveAsync(AccountLookup query, CancellationToken ct = default) =>
        ValueTask.FromResult<Result<ProjectionObservation<AccountReadModel?>>>(RequestError.Unavailable("This test has no source progress reader."));

    public ValueTask<(AccountReadModel? Balance, AccountProjectionHistory? History)> GetForUpdateAsync(
        Uuid accountId,
        CancellationToken ct
    ) =>
        ValueTask.FromResult((_accounts.GetValueOrDefault(accountId), _history.GetValueOrDefault(accountId)));

    public ValueTask SaveAsync(AccountReadModel account, AccountProjectionHistory history, CancellationToken ct)
    {
        _accounts[account.AccountId] = account;
        _history[account.AccountId] = history;
        return ValueTask.CompletedTask;
    }
}
