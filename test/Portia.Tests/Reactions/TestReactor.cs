namespace Cntryl.Portia;

sealed class TestReactor(RecordingAggregateRepository repository)
    : IReactorHandler<ValueChanged>,
        IReactorHandler<ValueIncremented>
{
    public const string Name = "test-reactor";

    public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("test", "reactors");

    public static EventStreamPattern TenantSource { get; } = EventStreamPattern.ForTenant("reactors");

    public int? LastIncrementAmount { get; private set; }

    public async ValueTask<Result> HandleAsync(IReactorContext<ValueChanged> context, CancellationToken ct)
    {
        var target = await repository.HydrateAsync(new TestAggregate(Uuid.CreateVersion4()), ct);
        target.ChangeValue(context.Trigger.Value);
        await repository.SaveAsync(target, context, ct);

        return Result.Success;
    }

    public ValueTask<Result> HandleAsync(IReactorContext<ValueIncremented> context, CancellationToken ct)
    {
        LastIncrementAmount = context.Trigger.Amount;
        return ValueTask.FromResult(Result.Success);
    }
}
