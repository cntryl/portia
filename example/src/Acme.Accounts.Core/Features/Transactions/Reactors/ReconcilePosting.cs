using Acme.Accounts.Common.Features.Transactions.Commands;
using Acme.Accounts.Common.Features.Transactions.Events;

namespace Acme.Accounts.Core.Features.Transactions.Reactors;

sealed class ReconcilePosting(IRequestBus bus) : IReactorHandler<TransactionRequested>
{
    public ValueTask<Result> HandleAsync(IReactorContext<TransactionRequested> context, CancellationToken ct) =>
        bus.SendAsync(new SettlePosting(new TenantId(context.Source.Stream.Realm),
            context.Trigger.Metadata.AggregateId, DomainEventPosition.FromRecord(context.Source),
            context.CreateEffectId("settle-posting")), context, ct);
}
