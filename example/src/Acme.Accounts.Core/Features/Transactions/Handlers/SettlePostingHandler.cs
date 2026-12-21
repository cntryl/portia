using Acme.Accounts.Common.Features.Transactions.Commands;
using Acme.Accounts.Core.Features.Transactions.Execution;

namespace Acme.Accounts.Core.Features.Transactions.Handlers;

[RequestGroupMember<TransactionsPortiaExtensions.TransactionRequests>(RequestComponentRole.Handler)]
sealed class SettlePostingHandler(TransactionPosting postings) : IRequestHandler<SettlePosting>
{
    public ValueTask<Result> HandleAsync(IRequestContext<SettlePosting> context, CancellationToken ct) =>
        postings.ReconcileAsync(context, ct);
}
