namespace Acme.Accounts.Core.Features.Accounts.Handlers;

/// <summary>Opens an account and commits the aggregate's decision.</summary>
[RequestGroupMember<AccountsPortiaExtensions.AccountRequests>(RequestComponentRole.Handler)]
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

        var owner = context.Actor.RequireIssuedIdentity("Opening an account requires an issued actor identity.");

        if (!owner.IsSuccess)
            return owner.Error.ToValueTask<PortiaCreateOutcome>();

        return aggregates.ExecuteAsync<Account, PortiaCreateOutcome>(new Account(request.Tenant, request.AccountId),
            account => AggregateOutcome.CommitOnSuccess(
                account.Open(owner.Value, operations.IsAvailable(request.Tenant))), context, ct);
    }
}
