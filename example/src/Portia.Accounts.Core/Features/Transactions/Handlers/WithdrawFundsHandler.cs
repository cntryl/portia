using Portia.Accounts.Common.Features.Transactions.Commands;
using Portia.Accounts.Core.Features.Transactions.Execution;

namespace Portia.Accounts.Core.Features.Transactions.Handlers;

sealed class WithdrawFundsHandler(IFreshness<AccountLookup, AccountReadModel?> accounts, TransactionPosting postings)
    : IRequestHandler<WithdrawFunds>
{
    public ValueTask<Result> HandleAsync(IRequestContext<WithdrawFunds> context, CancellationToken ct)
    {
        var request = context.Request;
        return postings.PostAsync(request, context, debit: true, ct, async token =>
        {
            var observation = await accounts.ObserveAsync(new AccountLookup(request.Tenant, request.AccountId), token)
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
