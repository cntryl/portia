using Portia.Accounts.Common.Features.Transactions.Events;

namespace Portia.Accounts.Core.Features.Accounts.Projectors;

/// <summary>Builds account balances from committed openings and postings.</summary>
public sealed class AccountProjector(IAccountProjectionRepository accounts)
    : IProjectorHandler<AccountOpened>, IProjectorHandler<TransactionPosted>
{
    /// <inheritdoc />
    public async ValueTask<Result> HandleAsync(IProjectorContext<AccountOpened> context, CancellationToken ct)
    {
        var id = context.Source.Event.Metadata.AggregateId;
        var (balance, _) = await accounts.GetForUpdateAsync(id, ct).ConfigureAwait(false);

        if (balance is not null)
            throw new InvalidOperationException("An account projection cannot open the same account twice.");

        var opening = DomainEventPosition.FromRecord(context.Source);
        await accounts.SaveAsync(new AccountReadModel(id, 0), new AccountProjectionHistory(opening, opening), ct)
            .ConfigureAwait(false);
        return Result.Success;
    }

    /// <inheritdoc />
    public async ValueTask<Result> HandleAsync(IProjectorContext<TransactionPosted> context, CancellationToken ct)
    {
        var posting = context.Trigger;
        var (balance, history) = await accounts.GetForUpdateAsync(posting.AccountId, ct).ConfigureAwait(false);

        if (balance is null || history is null)
            return RequestError.Unavailable("The posting's projected account opening is unconfirmed.");

        var updated = balance with { BalanceCents = balance.BalanceCents + posting.AmountCents };
        await accounts.SaveAsync(updated, history with { Latest = DomainEventPosition.FromRecord(context.Source) }, ct)
            .ConfigureAwait(false);
        return Result.Success;
    }
}
