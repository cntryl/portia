namespace Cntryl.Portia;

public sealed class RecordingStartupScheduler : IRequestScheduler
{
    public List<string> Requests { get; } = [];
    public Exception? Failure { get; init; }

    public ValueTask<string> EnsureAsync<TRequest>(
        TRequest request,
        RequestScheduleOptions options,
        CancellationToken ct = default
    ) where TRequest : IRequest, ISchedulable
    {
        if (Failure is not null)
            return ValueTask.FromException<string>(Failure);

        Requests.Add(options.RouteValues.Realm!);
        return ValueTask.FromResult(options.RouteValues.Realm!);
    }

    public ValueTask<string> ScheduleAsync<TRequest>(
        TRequest request,
        RequestScheduleOptions options,
        CancellationToken ct = default
    ) where TRequest : IRequest, ISchedulable =>
        throw new NotSupportedException();

    public ValueTask CancelAsync(string scheduleId, CancellationToken ct = default) => ValueTask.CompletedTask;
}
