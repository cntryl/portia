namespace Cntryl.Portia;

sealed class FlakyOnThirdAttemptReactor : IReactorHandler<ValueChanged>
{
    public const string Name = "flaky-on-third-attempt-reactor";

    public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("test", "reactors");

    bool _hasFailedOnce;


    public List<int> HandledValues { get; } = [];

    public ValueTask<Result> HandleAsync(IReactorContext<ValueChanged> context, CancellationToken ct)
    {
        if (context.Trigger.Value == 3 && !_hasFailedOnce)
        {
            _hasFailedOnce = true;
            throw new InvalidOperationException("Simulated transient failure reacting to the third event.");
        }

        HandledValues.Add(context.Trigger.Value);
        return ValueTask.FromResult(Result.Success);
    }
}
