namespace Cntryl.Portia;

sealed class FlakyOnSecondEventReactor : IBatchReactorHandler<ValueChanged>
{
    public const string Name = "flaky-on-second-event-reactor";

    public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("test", "reactors");

    bool _hasFailedOnce;


    public List<int> HandledValues { get; } = [];

    public ValueTask<Result> HandleAsync(IReadOnlyList<IReactorContext<ValueChanged>> contexts, CancellationToken ct)
    {
        foreach (var context in contexts)
        {
            if (context.Trigger.Value == 2 && !_hasFailedOnce)
            {
                _hasFailedOnce = true;
                throw new InvalidOperationException("Simulated transient failure reacting to the second event.");
            }

            HandledValues.Add(context.Trigger.Value);
        }

        return ValueTask.FromResult(Result.Success);
    }
}
