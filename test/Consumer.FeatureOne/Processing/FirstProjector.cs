namespace Cntryl.Portia.Consumer;

public sealed class FirstProjector(IAccountRepository target, IConsumerScope scope)
    : IProjectorHandler<Deposited>, IProjectorHandler<Declined>
{
    public const string Name = "first-projector";

    public static EventStreamPattern Source => ConsumerStreams.AccountsPattern;

    public static EventStreamPattern TenantSource => EventStreamPattern.ForTenant(ConsumerStreams.Accounts);

    public ValueTask<Result> HandleAsync(IProjectorContext<Declined> context, CancellationToken ct)
    {
        target.Add(context.Trigger.Metadata.AggregateId, 0, scope.Id);
        return ValueTask.FromResult(Result.Success);
    }

    public ValueTask<Result> HandleAsync(IProjectorContext<Deposited> context, CancellationToken ct)
    {
        target.Add(context.Trigger.Metadata.AggregateId, context.Trigger.Amount, scope.Id);
        return ValueTask.FromResult(Result.Success);
    }
}
