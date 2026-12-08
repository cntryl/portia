namespace Cntryl.Portia;

public sealed class TestProjector(ITestProjectionRepository target)
    : IProjectorHandler<ValueChanged>,
        IProjectorHandler<ValueIncremented>
{
    public const string Name = "test-projector";

    public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("test", "projectors");

    public static EventStreamPattern TenantSource { get; } = EventStreamPattern.ForTenant("projectors");

    public ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct)
    {
        target.Projection.Value = context.Trigger.Value;
        target.Projection.HandlerCount++;
        return ValueTask.FromResult(Result.Success);
    }

    public async ValueTask<Result> HandleAsync(IProjectorContext<ValueIncremented> context, CancellationToken ct)
    {
        await target.Projection.LoadAsync(ct);
        target.Projection.Value += context.Trigger.Amount;
        target.Projection.HandlerCount++;

        return Result.Success;
    }
}
