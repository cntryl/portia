using Portia.Accounts.Common.Features.Transactions.Commands;
using Portia.Accounts.Core.Features.Transactions.Aggregates;

namespace Portia.Accounts.Core.Features.Transactions.Execution;

sealed class TransactionPosting(IAggregateReader reader, IAggregateExecutor aggregates, IAccountOperations operations)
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

        var transaction = await reader.HydrateAsync(new Transaction(request.Tenant, request.RequestId), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var signedAmount = debit ? -request.AmountCents : request.AmountCents;

        if (!transaction.IsNew)
            return transaction.ConfirmPosting(request.AccountId, signedAmount, actor);

        var admission = await AdmitAsync(request, preflight, ct).ConfigureAwait(false);
        return await aggregates.ExecuteAsync(transaction,
            current => AggregateOutcome.CommitOnSuccess(current.IsNew && !admission.IsSuccess
                ? admission : current.Post(request.AccountId, signedAmount, actor)), context, ct).ConfigureAwait(false);
    }

    async ValueTask<Result> AdmitAsync(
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

        return preflight is null ? Result.Success : await preflight(ct).ConfigureAwait(false);
    }
}
