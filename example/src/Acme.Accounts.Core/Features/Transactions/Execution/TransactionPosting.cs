using System.Data.Common;
using System.Numerics;
using Acme.Accounts.Common.Features.Transactions.Commands;
using Acme.Accounts.Common.Features.Transactions.Events;
using Acme.Accounts.Common.Features.Transactions.Models;
using Acme.Accounts.Core.Features.Accounts;
using Acme.Accounts.Core.Features.Transactions.Aggregates;
using Acme.Accounts.Core.Features.Transactions.Ports;

namespace Acme.Accounts.Core.Features.Transactions.Execution;

sealed class TransactionPosting(
    IAggregateReader reader,
    IAggregateExecutor aggregates,
    IAccountOperations operations,
    IDomainEventReader events,
    IPostingPeriodHint? periodHint = null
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

    internal async ValueTask<Result> ReconcileAsync(IRequestContext<SettlePosting> context, CancellationToken ct)
    {
        var request = context.Request;
        var stream = Transaction.StreamFor(request.Tenant, request.TransactionId);

        if (request.Source.Stream != stream || request.Source.Offset != 0 ||
            request.Source.EventId == Uuid.Empty || request.Source.EventId != context.CausationId)
        {
            return RequestError.Conflict("The posting intent is outside its transaction stream.");
        }

        var record = await events.ReadRecordAsync(stream, request.Source.Offset, ct).ConfigureAwait(false);

        if (record?.Event is not TransactionRequested terms ||
            DomainEventPosition.FromRecord(record) != request.Source || terms.Metadata.AggregateId != request.TransactionId)
        {
            return RequestError.Unavailable("The committed posting intent cannot be confirmed.");
        }

        var transaction = await reader.HydrateAsync(new Transaction(request.Tenant, request.TransactionId), ct)
            .ConfigureAwait(false);
        var status = transaction.ReadStatus(terms.AccountId);

        if (!status.IsSuccess || status.Value.AmountCents != terms.AmountCents || transaction.StartPeriod != terms.StartPeriod)
            return RequestError.Unavailable("The committed posting terms cannot be confirmed.");

        if (status.Value.State != PostingState.Pending)
            return Result.Success;

        try
        {
            var settled = await SettlePendingAsync(request.Tenant, terms.AccountId, request.TransactionId,
                    terms.AmountCents, terms.StartPeriod, null, context, ct)
                .ConfigureAwait(false);
            return settled.IsSuccess ? Result.Success : settled.Error;
        }
        catch (EventStreamConcurrencyException)
        {
            return RequestError.Unavailable("The posting ledger is contended.");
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
            var startPeriod = account is null ? 0 : await FindStartPeriodAsync(request.Tenant, request.AccountId, ct)
                .ConfigureAwait(false);
            started = await aggregates.ExecuteAsync<Transaction, bool>(transaction,
                current => AggregateOutcome.CommitOnSuccess(current.IsNew && !admission.IsSuccess
                    ? admission.Error! : current.Request(request.AccountId, amount, actor, startPeriod)), context, ct).ConfigureAwait(false);
        }
        else
        {
            started = transaction.ConfirmTerms(request.AccountId, amount, actor);
        }

        if (!started.IsSuccess)
            return started.Error;

        if (started.Value)
            return Result.Success;

        var settled = await SettlePendingAsync(request.Tenant, request.AccountId, request.RequestId, amount, transaction.StartPeriod, account, context, ct)
            .ConfigureAwait(false);

        if (!settled.IsSuccess)
            return settled.Error;

        return settled.Value ? Result.Success : Transaction.Refusal(amount);
    }

    async ValueTask<Result<bool>> SettlePendingAsync(
        TenantId tenant,
        Uuid accountId,
        Uuid transactionId,
        long amount,
        long startPeriod,
        Account? account,
        IExecutionContext context,
        CancellationToken ct
    )
    {
        if (startPeriod < 0)
            return RequestError.Unavailable("The committed posting has an invalid starting ledger period.");

        var carry = 0L;

        if (startPeriod == 0)
        {
            account ??= await reader.HydrateAsync(new Account(tenant, accountId), ct).ConfigureAwait(false);
            var opening = await ReadOpeningBalanceAsync(tenant, accountId, account, ct).ConfigureAwait(false);

            if (!opening.IsSuccess)
                return opening.Error;

            carry = opening.Value;
        }

        for (var period = startPeriod; ; period = checked(period + 1))
        {
            var owner = new BalancePeriod(tenant, accountId, period);
            var decision = await aggregates.ExecuteAsync<BalancePeriod, BalancePeriod.Decision>(owner,
                current => AggregateOutcome.CommitOnSuccess(current.IsNew && period == startPeriod && startPeriod > 0
                    ? RequestError.Unavailable("The original posting period is missing from the ledger.")
                    : current.Decide(transactionId, amount, carry)),
                context, ct).ConfigureAwait(false);

            if (!decision.IsSuccess)
                return decision.Error;

            if (decision.Value.Outcome is not { } outcome)
            {
                carry = decision.Value.Balance;
                continue;
            }

            return await aggregates.ExecuteAsync<Transaction, bool>(new Transaction(tenant, transactionId),
                current => AggregateOutcome.Commit<bool>(current.Resolve(outcome)), context, ct).ConfigureAwait(false);
        }
    }

    async ValueTask<long> FindStartPeriodAsync(TenantId tenant, Uuid accountId, CancellationToken ct)
    {
        if (periodHint is null)
            return 0;

        try
        {
            var candidate = await periodHint.ReadAsync(tenant, accountId, ct).ConfigureAwait(false);

            if (candidate is not > 0)
                return 0;

            // A nonzero period can open only after its predecessor sealed and supplied its closing balance.
            var owner = new BalancePeriod(tenant, accountId, candidate.Value);
            var opening = await events.ReadRecordAsync(owner.Stream, 0, ct).ConfigureAwait(false);
            return opening is { ResourceOffset: 0, Event: BalancePeriodOpened opened } &&
                opening.Stream == owner.Stream && opened.Metadata.AggregateId == owner.Id ? candidate.Value : 0;
        }
        catch (Exception error) when (error is TimeoutException or DbException { IsTransient: true })
        {
            ct.ThrowIfCancellationRequested();
            return 0;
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
        TenantId tenant,
        Uuid accountId,
        Account account,
        CancellationToken ct
    )
    {
        if (account.UsesBalancePeriods)
            return 0L;

        if (account.Owner is null)
            return RequestError.Unavailable("The transaction's account opening cannot be confirmed.");

        var first = await reader.HydrateAsync(new BalancePeriod(tenant, accountId, 0), ct)
            .ConfigureAwait(false);

        if (!first.IsNew)
            return 0L;

        // The previous Accounts writer must be stopped before this one-time adoption.
        var pattern = EventStreamPattern.ForPattern(tenant.Value, AccountsPortiaExtensions.StreamArea);
        var total = BigInteger.Zero;

#pragma warning disable PORTIA220 // One-time adoption reads committed postings before the first balance period opens.
        await foreach (var record in events.ReadAsync(pattern, EventCursor.Start, ct).ConfigureAwait(false))
#pragma warning restore PORTIA220
        {
            if (record.Event is TransactionPosted posting && posting.Metadata.AggregateVersion == 1 &&
                posting.AccountId == accountId && record.Stream == Transaction.StreamFor(tenant, posting.Metadata.AggregateId))
            {
                total += posting.AmountCents;
            }
        }

        return total < long.MinValue || total > long.MaxValue
            ? RequestError.Unavailable("The legacy account balance needs reconciliation.") : (long)total;
    }
}
