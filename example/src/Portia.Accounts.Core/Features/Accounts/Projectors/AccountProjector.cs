using System.Collections.Generic;
using Portia.Accounts.Common.Features.Transactions.Events;

namespace Portia.Accounts.Core.Features.Accounts.Projectors;

/// <summary>Builds account balances from committed openings and postings.</summary>
public sealed class AccountProjector(IAccountProjectionRepository accounts)
    : IProjectorHandler<AccountOpened>, IBatchProjectorHandler<TransactionPosted>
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
    public async ValueTask<Result> HandleAsync(IReadOnlyList<IProjectorContext<TransactionPosted>> contexts, CancellationToken ct)
    {
        var touched = new HashSet<Uuid>();

        foreach (var context in contexts)
            _ = touched.Add(context.Trigger.AccountId);

        var updates = await accounts.LoadBatchAsync(touched, ct).ConfigureAwait(false);

        foreach (var context in contexts)
        {
            var posting = context.Trigger;

            if (!updates.TryGetValue(posting.AccountId, out var entry))
                return RequestError.Unavailable("The posting's projected account opening is unconfirmed.");

            updates[posting.AccountId] = new AccountProjectionEntry(
                entry.Balance with { BalanceCents = entry.Balance.BalanceCents + posting.AmountCents },
                entry.History with { Latest = DomainEventPosition.FromRecord(context.Source) });
        }

        await accounts.SaveBatchAsync(updates.Values, ct).ConfigureAwait(false);
        return Result.Success;
    }
}
