using Acme.Accounts.Common.Features.Transactions.Events;
using Acme.Accounts.Core.Features.Transactions.Execution;

namespace Acme.Accounts.Core.Features.Transactions.Reactors;

sealed class ReconcilePosting(TransactionPosting postings) : IReactorHandler<TransactionRequested>
{
    public ValueTask<Result> HandleAsync(IReactorContext<TransactionRequested> context, CancellationToken ct) =>
        postings.ReconcileAsync(new TenantId(context.Source.Stream.Realm), context, ct);
}
