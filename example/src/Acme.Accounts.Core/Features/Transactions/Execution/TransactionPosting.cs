using System.Numerics;
using Acme.Accounts.Common.Features.Transactions.Commands;
using Acme.Accounts.Common.Features.Transactions.Events;
using Acme.Accounts.Core.Features.Accounts;
using Acme.Accounts.Core.Features.Transactions.Aggregates;

namespace Acme.Accounts.Core.Features.Transactions.Execution;

sealed class TransactionPosting(
    IAggregateReader reader,
    IAggregateExecutor aggregates,
    IAccountOperations operations,
    IDomainEventReader events
)
{
    internal async ValueTask<Result> PostAsync(
        ITransactionRequest request,
        IExecutionContext context,
        bool debit,
        CancellationToken ct,
        Func<CancellationToken, ValueTask<Result>>? preflight = null
    )
    {
        if (!ActorAttribution.TryFromAuthenticatedPrincipal(context.Actor, out var actor))
            return RequestError.Forbidden("A transaction requires an issued actor identity.");

        if (request.AmountCents is <= 0 or > Transaction.MaximumAmountCents)
            return RequestError.Validation("The amount must be positive and within the posting limit.");

        var signedAmount = debit ? -request.AmountCents : request.AmountCents;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await SettleAsync(request, signedAmount, context, actor, preflight, ct).ConfigureAwait(false);
            }
            catch (EventStreamConcurrencyException) when (attempt < 4)
            {
                ct.ThrowIfCancellationRequested();
            }
            catch (EventStreamConcurrencyException)
            {
                return RequestError.Unavailable("The transaction is still contending for its ledger. Retry with the same ID.");
            }
        }
    }

    async ValueTask<Result> SettleAsync(
        ITransactionRequest request,
        long amount,
        IExecutionContext context,
        ActorAttribution actor,
        Func<CancellationToken, ValueTask<Result>>? preflight,
        CancellationToken ct
    )
    {
        var transaction = await reader.HydrateAsync(new Transaction(request.Tenant, request.RequestId), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        Account? account = null;
        Result<bool> started;

        if (transaction.IsNew)
        {
            var admission = await AdmitAsync(request, preflight, ct).ConfigureAwait(false);
            account = admission.IsSuccess ? admission.Value : null;
            started = await aggregates.ExecuteAsync<Transaction, bool>(transaction,
                current => AggregateOutcome.CommitOnSuccess(current.IsNew && !admission.IsSuccess
                    ? admission.Error! : current.Request(request.AccountId, amount, actor)), context, ct).ConfigureAwait(false);
        }
        else
        {
            started = transaction.ConfirmTerms(request.AccountId, amount, actor);
        }

        if (!started.IsSuccess)
            return started.Error;

        if (started.Value)
            return Result.Success;

        account ??= await reader.HydrateAsync(new Account(request.Tenant, request.AccountId), ct).ConfigureAwait(false);
        var opening = await ReadOpeningBalanceAsync(request, account, ct).ConfigureAwait(false);

        if (!opening.IsSuccess)
            return opening.Error;

        var carry = opening.Value;

        for (long period = 0; ; period = checked(period + 1))
        {
            var owner = new BalancePeriod(request.Tenant, request.AccountId, period);
            var decision = await aggregates.ExecuteAsync<BalancePeriod, BalancePeriod.Decision>(owner,
                current => AggregateOutcome.CommitOnSuccess(current.Decide(request.RequestId, amount, carry)),
                context, ct).ConfigureAwait(false);

            if (!decision.IsSuccess)
                return decision.Error;

            if (decision.Value.Outcome is not { } outcome)
            {
                carry = decision.Value.Balance;
                continue;
            }

            return await aggregates.ExecuteAsync(new Transaction(request.Tenant, request.RequestId),
                current => AggregateOutcome.Commit(current.Resolve(outcome)), context, ct).ConfigureAwait(false);
        }
    }

    async ValueTask<Result<Account>> AdmitAsync(
        ITransactionRequest request,
        Func<CancellationToken, ValueTask<Result>>? preflight,
        CancellationToken ct
    )
    {
        if (!operations.IsAvailable(request.Tenant))
            return RequestError.Conflict("Account operations are paused.", isTransient: true);

        // The opening establishes immutable ownership. This stream contains only the opening fact.
        var account = await reader.HydrateAsync(new Account(request.Tenant, request.AccountId), ct).ConfigureAwait(false);

        if (account.Owner is null)
            return RequestError.NotFound("The account is not open.");

        var checkedBalance = preflight is null ? Result.Success : await preflight(ct).ConfigureAwait(false);
        return checkedBalance.IsSuccess ? account : checkedBalance.Error;
    }

    async ValueTask<Result<long>> ReadOpeningBalanceAsync(
        ITransactionRequest request,
        Account account,
        CancellationToken ct
    )
    {
        if (account.UsesBalancePeriods)
            return 0L;

        if (account.Owner is null)
            return RequestError.Unavailable("The transaction's account opening cannot be confirmed.");

        var first = await reader.HydrateAsync(new BalancePeriod(request.Tenant, request.AccountId, 0), ct)
            .ConfigureAwait(false);

        if (!first.IsNew)
            return 0L;

        // The previous Accounts writer must be stopped before this one-time adoption.
        var pattern = EventStreamPattern.ForPattern(request.Tenant.Value, AccountsPortiaExtensions.StreamArea);
        var total = BigInteger.Zero;

        await foreach (var record in events.ReadAsync(pattern, EventCursor.Start, ct).ConfigureAwait(false))
        {
            if (record.Event is TransactionPosted posting && posting.Metadata.AggregateVersion == 1 &&
                posting.AccountId == request.AccountId && record.Stream == Transaction.StreamFor(request.Tenant, posting.Metadata.AggregateId))
            {
                total += posting.AmountCents;
            }
        }

        return total < long.MinValue || total > long.MaxValue
            ? RequestError.Unavailable("The legacy account balance needs reconciliation.") : (long)total;
    }
}
