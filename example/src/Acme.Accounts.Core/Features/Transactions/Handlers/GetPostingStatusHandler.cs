using Acme.Accounts.Common.Features.Transactions.Events;
using Acme.Accounts.Common.Features.Transactions.Models;
using Acme.Accounts.Common.Features.Transactions.Queries;
using Acme.Accounts.Core.Features.Transactions.Aggregates;

namespace Acme.Accounts.Core.Features.Transactions.Handlers;

[RequestGroupMember<TransactionsPortiaExtensions.TransactionRequests>(RequestComponentRole.Handler)]
sealed class GetPostingStatusHandler(IDomainEventReader events) : IRequestHandler<GetPostingStatus, PostingStatus>
{
    static readonly RequestError Unconfirmed = RequestError.Unavailable("The committed posting facts cannot be confirmed.");

    public async ValueTask<Result<PostingStatus>> HandleAsync(IRequestContext<GetPostingStatus> context, CancellationToken ct)
    {
        var request = context.Request;
        var stream = Transaction.StreamFor(request.Tenant, request.TransactionId);
        var first = await events.ReadRecordAsync(stream, 0, ct).ConfigureAwait(false);

        if (first?.Event is TransactionPosted legacy && legacy.AccountId == request.AccountId)
        {
            return MatchesPosting(first, stream, 0, request.TransactionId)
                ? new PostingStatus(legacy.AmountCents, PostingState.Accepted)
                : Unconfirmed;
        }

        if (first?.Event is not TransactionRequested intent || intent.AccountId != request.AccountId)
            return RequestError.NotFound("The posting was not found for this account.");

        if (!MatchesPosting(first, stream, 0, request.TransactionId))
            return Unconfirmed;

        var outcome = await events.ReadRecordAsync(stream, 1, ct).ConfigureAwait(false);

        if (outcome is not null && !MatchesPosting(outcome, stream, 1, request.TransactionId))
            return Unconfirmed;

        return outcome?.Event switch
        {
            null => new PostingStatus(intent.AmountCents, PostingState.Pending),
            TransactionPosted posted when posted.AccountId == intent.AccountId && posted.AmountCents == intent.AmountCents
                => new PostingStatus(intent.AmountCents, PostingState.Accepted),
            TransactionRefused refused when refused.AccountId == intent.AccountId && refused.AmountCents == intent.AmountCents
                => new PostingStatus(intent.AmountCents, PostingState.Refused),
            _ => Unconfirmed
        };
    }

    static bool MatchesPosting(DomainEventRecord record, EventStreamAddress stream, ulong offset, Uuid transactionId) =>
        record.Stream == stream && record.ResourceOffset == offset &&
        record.Event.Metadata.AggregateId == transactionId && record.Event.Metadata.AggregateVersion == offset + 1;
}
