using Portia.Accounts.Common.Features.Transactions.Events;
using Portia.Accounts.Core.Features.Accounts;

namespace Portia.Accounts.Core.Features.Transactions.Aggregates;

/// <summary>Commits a single debit or credit under a stable posting identity.</summary>
public sealed class Transaction : Aggregate
{
    /// <summary>The maximum amount of an individual posting in cents.</summary>
    public const long MaximumAmountCents = 100_000_000;

    TransactionPosted? _posting;

    /// <summary>Creates a transaction aggregate for the supplied posting identity.</summary>
    public Transaction(TenantId tenant, Uuid id) : base(id, StreamFor(tenant, id))
    {
        On<TransactionPosted>(posting => _posting = posting);
    }

    /// <summary>Gets the stream for one transaction's posting.</summary>
    public static EventStreamAddress StreamFor(TenantId tenant, Uuid id) =>
        new(tenant.Value, AccountsPortiaExtensions.StreamArea, $"transaction-{id}");

    /// <summary>Records a posting or confirms a replay with identical terms and actor.</summary>
    public Result Post(Uuid accountId, long signedAmountCents, ActorAttribution actor)
    {
        if (_posting is not null)
            return ConfirmPosting(accountId, signedAmountCents, actor);

        if (accountId == Uuid.Empty || signedAmountCents is 0 or < -MaximumAmountCents or > MaximumAmountCents)
            return RequestError.Validation("A posting requires an account and a nonzero amount within the posting limit.");

        RaiseEvent(new TransactionPosted(accountId, signedAmountCents));
        return Result.Success;
    }

    internal Result ConfirmPosting(Uuid accountId, long signedAmountCents, ActorAttribution actor)
    {
        var existing = _posting ?? throw new InvalidOperationException("The loaded transaction has no posting.");
        return existing.AccountId == accountId && existing.AmountCents == signedAmountCents && existing.Metadata.Actor == actor
            ? Result.Success : RequestError.Conflict("The transaction ID already identifies a different posting.");
    }
}
