using Acme.Accounts.Common.Features.Transactions.Models;
using Acme.Accounts.Common.Features.Transactions.Queries;
using Acme.Accounts.Core.Features.Transactions.Aggregates;

namespace Acme.Accounts.Core.Features.Transactions.Handlers;

[RequestGroupMember<TransactionsPortiaExtensions.TransactionRequests>(RequestComponentRole.Handler)]
sealed class GetPostingStatusHandler(IAggregateReader reader) : IRequestHandler<GetPostingStatus, PostingStatus>
{
    public async ValueTask<Result<PostingStatus>> HandleAsync(IRequestContext<GetPostingStatus> context, CancellationToken ct)
    {
        var request = context.Request;
        var transaction = await reader.HydrateAsync(new Transaction(request.Tenant, request.TransactionId), ct)
            .ConfigureAwait(false);

        return transaction.ReadStatus(request.AccountId);
    }
}
