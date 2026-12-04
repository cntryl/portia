namespace Portia.Accounts;

/// <summary>
///     Authorizes access to one account within the actor's tenant. Tenant membership itself is decided
///     before this runs by Portia's <see cref="TenantRequestAuthorizer" />.
/// </summary>
public sealed class AccountRequestAuthorizer(IAccountAccess access)
    : IRequestAuthorizer<IAccountRequest>
{
    /// <inheritdoc />
    public ValueTask<Result> AuthorizeAsync(IRequestContext<IAccountRequest> context, CancellationToken ct)
        => ValueTask.FromResult(access.CanAccess(context.Actor, context.Request.AccountId)
            ? Result.Success
            : RequestError.Forbidden("The actor cannot access this account."));
}

/// <summary>Rejects requests for tenants the configured account projector does not serve.</summary>
public sealed class AccountTenantGuard(IAccountTenantScope tenants)
    : IRequestGuard<IAccountRequest>
{
    /// <inheritdoc />
    public ValueTask<Result> GuardAsync(IRequestContext<IAccountRequest> context, CancellationToken ct)
        => ValueTask.FromResult(tenants.Serves(context.Request.Tenant)
            ? Result.Success
            : RequestError.Validation("The account feature is not configured for this tenant."));
}

/// <summary>Opens an account and commits the aggregate's decision.</summary>
public sealed class OpenAccountHandler(IAggregateExecutor aggregates, IAccountOperations operations)
    : IRequestHandler<OpenAccount, PortiaCreateOutcome>
{
    /// <inheritdoc />
    public ValueTask<Result<PortiaCreateOutcome>> HandleAsync(
        IRequestContext<OpenAccount> context,
        CancellationToken ct
    )
    {
        var request = context.Request;
        return aggregates.ExecuteAsync<Account, PortiaCreateOutcome>(new Account(request.Tenant, request.AccountId),
            account => AggregateOutcome.CommitOnSuccess(
                account.Open(request.InitialBalanceCents, operations.IsAvailable(request.Tenant))), context, ct);
    }
}

/// <summary>Deposits money and commits the aggregate's decision.</summary>
public sealed class DepositFundsHandler(IAggregateExecutor aggregates, IAccountOperations operations)
    : IRequestHandler<DepositFunds>
{
    /// <inheritdoc />
    public ValueTask<Result> HandleAsync(
        IRequestContext<DepositFunds> context,
        CancellationToken ct
    )
    {
        var request = context.Request;

        if (!ActorAttribution.TryFromAuthenticatedPrincipal(context.Actor, out var actor))
            return ValueTask.FromResult(Result.Failure(RequestError.Forbidden("A deposit requires an issued actor identity.")));

        return aggregates.ExecuteAsync(new Account(request.Tenant, request.AccountId, request.DepositId),
            account => AggregateOutcome.CommitOnSuccess(
                account.Deposit(request.AmountCents, actor, operations.IsAvailable(request.Tenant))), context, ct);
    }
}

/// <summary>Reads one projected account.</summary>
public sealed class GetAccountHandler(IAccountReadRepository accounts) : IRequestHandler<GetAccount, AccountReadModel>
{
    /// <inheritdoc />
    public ValueTask<Result<AccountReadModel>> HandleAsync(
        IRequestContext<GetAccount> context,
        CancellationToken ct
    ) => accounts.GetAsync(context.Request.Tenant, context.Request.AccountId, ct);
}
