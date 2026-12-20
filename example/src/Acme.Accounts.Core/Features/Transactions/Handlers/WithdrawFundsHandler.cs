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
            var balance = await accounts.ReadCaughtUpAsync(request.Tenant, request.AccountId, token)
                .ConfigureAwait(false);

            if (!balance.IsSuccess)
                return balance.Error;

            return balance.Value.BalanceCents >= request.AmountCents
                ? Result.Success : RequestError.Conflict("The projected balance shows insufficient funds.");
        });
    }
}
