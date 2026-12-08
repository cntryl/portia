namespace Cntryl.Portia.Consumer;

public sealed class FirstReactor(IConsumerEffects effects, IConsumerScope scope)
    : IReactorHandler<Deposited>, IReactorHandler<Declined>
{
    public const string Name = "first-reactor";

    public static EventStreamPattern Source => ConsumerStreams.AccountsPattern;

    public static EventStreamPattern TenantSource => EventStreamPattern.ForTenant(ConsumerStreams.Accounts);

    public ValueTask<Result> HandleAsync(IReactorContext<Declined> context, CancellationToken ct)
    {
        effects.Record(Name, context.Trigger.Metadata.AggregateId, 0, scope.Id);
        return ValueTask.FromResult(Result.Success);
    }

    public ValueTask<Result> HandleAsync(IReactorContext<Deposited> context, CancellationToken ct)
    {
        effects.Record(Name, context.Trigger.Metadata.AggregateId, context.Trigger.Amount, scope.Id);
        return ValueTask.FromResult(Result.Success);
    }
}
