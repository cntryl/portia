using System.Collections.Generic;
using System.Linq;
using Acme.Accounts.Common.Features.Transactions.Events;

namespace Acme.Accounts.Core.Features.Accounts.Projectors;

/// <summary>Builds account balances from committed openings and postings.</summary>
public sealed class AccountProjector(IAccountProjectionRepository accounts)
    : IProjectorHandler<AccountOpened>, IBatchProjectorHandler<TransactionPosted>, IBatchProjectorHandler<BalanceSettled>
{
    /// <inheritdoc />
    public async ValueTask<Result> HandleAsync(IProjectorContext<AccountOpened> context, CancellationToken ct)
    {
        var id = context.Trigger.Metadata.AggregateId;
        var (balance, _) = await accounts.GetForUpdateAsync(context.Batch, id, ct).ConfigureAwait(false);

        if (balance is not null)
            throw new InvalidOperationException("An account projection cannot open the same account twice.");

        var opening = DomainEventPosition.FromRecord(context.Source);
        await accounts.SaveAsync(context.Batch, new AccountReadModel(id, 0), new AccountProjectionHistory(opening, opening), ct)
            .ConfigureAwait(false);
        return Result.Success;
    }

    /// <inheritdoc />
    public ValueTask<Result> HandleAsync(IReadOnlyList<IProjectorContext<TransactionPosted>> contexts, CancellationToken ct) =>
        contexts.Count == 0 ? ValueTask.FromResult(Result.Success) : ApplyAsync(contexts[0].Batch, contexts.Where(context => context.Trigger.Metadata.AggregateVersion == 1)
            .Select(context => new Posting(context.Trigger.AccountId, context.Trigger.AmountCents, context.Source)), ct);

    /// <inheritdoc />
    public ValueTask<Result> HandleAsync(IReadOnlyList<IProjectorContext<BalanceSettled>> contexts, CancellationToken ct) =>
        contexts.Count == 0 ? ValueTask.FromResult(Result.Success) : ApplyAsync(contexts[0].Batch, contexts.Where(context => context.Trigger.Accepted)
            .Select(context => new Posting(context.Trigger.AccountId, context.Trigger.AmountCents, context.Source)), ct);

    async ValueTask<Result> ApplyAsync(ProjectionWriteBatch batch, IEnumerable<Posting> changes, CancellationToken ct)
    {
        var postings = changes.ToArray();

        if (postings.Length == 0)
            return Result.Success;

        var updates = await accounts.LoadBatchAsync(batch, postings.Select(posting => posting.AccountId).ToHashSet(), ct)
            .ConfigureAwait(false);

        foreach (var posting in postings)
        {
            if (!updates.TryGetValue(posting.AccountId, out var entry))
                return RequestError.Unavailable("The posting's projected account opening is unconfirmed.");

            updates[posting.AccountId] = new AccountProjectionEntry(
                entry.Balance with { BalanceCents = checked(entry.Balance.BalanceCents + posting.AmountCents) },
                entry.History with { Latest = DomainEventPosition.FromRecord(posting.Source) });
        }

        await accounts.SaveBatchAsync(batch, updates.Values, ct).ConfigureAwait(false);
        return Result.Success;
    }

    readonly record struct Posting(Uuid AccountId, long AmountCents, DomainEventRecord Source);
}
