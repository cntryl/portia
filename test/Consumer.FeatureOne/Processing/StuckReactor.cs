namespace Cntryl.Portia.Consumer;

/// <summary>Reports when a <see cref="StuckReactor" /> has started and decides when it may finish.</summary>
public sealed class StuckState
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Finished { get; set; }
}

/// <summary>Ignores cancellation until the test releases it.</summary>
public sealed class StuckReactor(StuckState state) : IReactorHandler<Deposited>
{
    public async ValueTask<Result> HandleAsync(IReactorContext<Deposited> context, CancellationToken ct)
    {
        _ = state.Started.TrySetResult();
        await state.Release.Task;
        state.Finished = true;
        return Result.Success;
    }
}
