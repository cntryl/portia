using Acme.Accounts.Common.Features.Transactions.Events;
using Acme.Accounts.Common.Features.Transactions.Models;
using Acme.Accounts.Common.Features.Transactions.Queries;
using Acme.Accounts.Core.Features.Transactions.Aggregates;

namespace Acme.Accounts.Core.Features.Transactions.Handlers;

[RequestGroupMember<TransactionsPortiaExtensions.TransactionRequests>(RequestComponentRole.Handler)]
sealed class GetPostingStatusHandler(IDomainEventReader events) : IRequestHandler<GetPostingStatus, PostingStatus>
{
    public async ValueTask<Result<PostingStatus>> HandleAsync(IRequestContext<GetPostingStatus> context, CancellationToken ct)
    {
        var request = context.Request;
        var stream = Transaction.StreamFor(request.Tenant, request.TransactionId);
        var first = await events.ReadRecordAsync(stream, 0, ct).ConfigureAwait(false);

        if (first?.Event is TransactionPosted legacy && legacy.AccountId == request.AccountId)
            return new PostingStatus(legacy.AmountCents, PostingState.Accepted);

        if (first?.Event is not TransactionRequested intent || intent.AccountId != request.AccountId)
            return RequestError.NotFound("The posting was not found for this account.");

        var outcome = await events.ReadRecordAsync(stream, 1, ct).ConfigureAwait(false);
        return outcome?.Event switch
        {
            null => new PostingStatus(intent.AmountCents, PostingState.Pending),
            TransactionPosted posted when posted.AccountId == intent.AccountId && posted.AmountCents == intent.AmountCents
                => new PostingStatus(intent.AmountCents, PostingState.Accepted),
            TransactionRefused refused when refused.AccountId == intent.AccountId && refused.AmountCents == intent.AmountCents
                => new PostingStatus(intent.AmountCents, PostingState.Refused),
            _ => RequestError.Unavailable("The committed posting outcome cannot be confirmed.")
        };
    }
}
