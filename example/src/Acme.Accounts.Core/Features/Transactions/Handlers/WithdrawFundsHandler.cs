using Acme.Accounts.Common.Features.Transactions.Commands;
using Acme.Accounts.Core.Features.Transactions.Execution;

namespace Acme.Accounts.Core.Features.Transactions.Handlers;

[RequestGroupMember<TransactionsPortiaExtensions.TransactionRequests>(RequestComponentRole.Handler)]
sealed class WithdrawFundsHandler(IAccountReadRepository accounts, TransactionPosting postings)
    : IRequestHandler<WithdrawFunds>
{
    public ValueTask<Result> HandleAsync(IRequestContext<WithdrawFunds> context, CancellationToken ct)
    {
        var request = context.Request;
        return postings.PostAsync(request, context, debit: true, ct, async token =>
        {
            var observation = await accounts.ReadWithFreshnessAsync(request.Tenant, request.AccountId, token)
                .ConfigureAwait(false);

            if (!observation.IsSuccess)
                return observation.Error;

            if (observation.Value.Freshness.Status != ProjectionFreshnessStatus.CaughtUp || observation.Value.Model is not { } balance)
                return RequestError.Unavailable("The balance projection could not be confirmed as caught up.");

            return balance.BalanceCents >= request.AmountCents
                ? Result.Success : RequestError.Conflict("The projected balance shows insufficient funds.");
        });
    }
}
