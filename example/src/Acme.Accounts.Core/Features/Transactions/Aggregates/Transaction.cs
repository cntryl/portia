using Acme.Accounts.Common.Features.Transactions.Events;
using Acme.Accounts.Common.Features.Transactions.Models;
using Acme.Accounts.Core.Features.Accounts;

namespace Acme.Accounts.Core.Features.Transactions.Aggregates;

/// <summary>Retains one posting's immutable terms and its eventual outcome.</summary>
public sealed class Transaction : Aggregate
{
    /// <summary>The maximum amount of an individual posting in cents.</summary>
    public const long MaximumAmountCents = 100_000_000;

    TransactionRequested? _requested;
    TransactionPosted? _posted;
    TransactionRefused? _refused;

    /// <summary>Creates a transaction aggregate for the supplied posting identity.</summary>
    public Transaction(TenantId tenant, Uuid id) : base(id, StreamFor(tenant, id))
    {
        On<TransactionRequested>(requested => _requested = requested);
        On<TransactionPosted>(posted => _posted = posted);
        On<TransactionRefused>(refused => _refused = refused);
    }

    /// <summary>Gets the stream for one transaction's posting.</summary>
    public static EventStreamAddress StreamFor(TenantId tenant, Uuid id) =>
        new(tenant.Value, AccountsPortiaExtensions.StreamArea, $"transaction-{id}");

    internal long StartPeriod => _requested?.StartPeriod ?? 0;

    /// <summary>Records a pending posting or confirms a retry of its original terms.</summary>
    public Result<bool> Request(Uuid accountId, long signedAmountCents, ActorAttribution actor) =>
        Request(accountId, signedAmountCents, actor, 0);

    internal Result<bool> Request(Uuid accountId, long signedAmountCents, ActorAttribution actor, long startPeriod)
    {
        if (!IsNew)
            return ConfirmTerms(accountId, signedAmountCents, actor);

        if (accountId == Uuid.Empty || signedAmountCents is 0 or < -MaximumAmountCents or > MaximumAmountCents)
            return RequestError.Validation("A posting requires an account and a nonzero amount within the posting limit.");

        if (startPeriod < 0)
            return RequestError.Validation("The starting ledger period must be nonnegative.");

        RaiseEvent(new TransactionRequested(accountId, signedAmountCents, startPeriod));
        return false;
    }

    internal Result<bool> ConfirmTerms(Uuid accountId, long signedAmountCents, ActorAttribution actor)
    {
        var recordedAccount = _requested?.AccountId ?? _posted!.AccountId;
        var recordedAmount = _requested?.AmountCents ?? _posted!.AmountCents;
        var recordedActor = _requested is { } pending ? pending.Metadata.Actor : _posted!.Metadata.Actor;

        if (recordedAccount != accountId || recordedAmount != signedAmountCents || recordedActor != actor)
            return RequestError.Conflict("The transaction ID already identifies a different posting.");

        return _refused is not null ? Refusal(signedAmountCents) : _posted is not null;
    }

    internal Result<PostingStatus> ReadStatus(Uuid accountId)
    {
        if ((_requested?.AccountId ?? _posted?.AccountId) != accountId)
            return RequestError.NotFound("The posting was not found for this account.");

        if (_posted is { } posted)
            return new PostingStatus(posted.AmountCents, PostingState.Accepted);

        return new PostingStatus(_requested!.AmountCents, _refused is null ? PostingState.Pending : PostingState.Refused);
    }

    internal bool Resolve(BalanceSettled outcome)
    {
        if (_requested is not { } terms || outcome.TransactionId != Id ||
            outcome.AccountId != terms.AccountId || outcome.AmountCents != terms.AmountCents)
        {
            throw new InvalidOperationException("The authoritative outcome does not identify this pending posting.");
        }

        if (_posted is null && _refused is null)
        {
            if (outcome.Accepted)
                RaiseEvent(new TransactionPosted(terms.AccountId, terms.AmountCents));
            else
                RaiseEvent(new TransactionRefused(terms.AccountId, terms.AmountCents));
        }

        return _posted is not null;
    }

    internal static RequestError Refusal(long amount) => amount < 0
        ? RequestError.Conflict("The ledger refused the withdrawal because its available balance was insufficient.")
        : RequestError.Conflict("The ledger refused the deposit because it would exceed the balance limit.");
}
