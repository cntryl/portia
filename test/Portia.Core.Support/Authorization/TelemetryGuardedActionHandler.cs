namespace Cntryl.Portia;

public sealed class TelemetryGuardedActionHandler : IRequestHandler<TelemetryGuardedAction>
{
    public ValueTask<Result> HandleAsync(IRequestContext<TelemetryGuardedAction> context, CancellationToken ct) =>
        ValueTask.FromResult(Result.Success);
}
