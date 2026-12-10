using Acme.Accounts.Common.Features.Transactions.Commands;
using Acme.Accounts.Core.Features.Transactions.Execution;

namespace Acme.Accounts.Core.Features.Transactions.Handlers;

[RequestGroupMember<TransactionsPortiaExtensions.TransactionRequests>(RequestComponentRole.Handler)]
sealed class DepositFundsHandler(TransactionPosting postings) : IRequestHandler<DepositFunds>
{
    public ValueTask<Result> HandleAsync(IRequestContext<DepositFunds> context, CancellationToken ct) =>
        postings.PostAsync(context.Request, context, debit: false, ct);
}
