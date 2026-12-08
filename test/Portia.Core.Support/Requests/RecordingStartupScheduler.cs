using System.Security.Claims;

namespace Cntryl.Portia;

public sealed class RecordingStartupScheduler : IRequestScheduler
{
    public List<string> Requests { get; } = [];
    public Exception? Failure { get; init; }

    public ValueTask<string> EnsureAsync<TRequest>(
        TRequest request,
        RequestScheduleSpec spec,
        RequestRouteValues routeValues,
        ClaimsPrincipal actor,
        CancellationToken ct = default
    ) where TRequest : IRequest, ISchedulable
    {
        if (Failure is not null)
            return ValueTask.FromException<string>(Failure);

        Requests.Add(routeValues.Realm!);
        return ValueTask.FromResult(routeValues.Realm!);
    }

    public ValueTask<string> ScheduleAsync<TRequest>(
        TRequest request,
        RequestScheduleSpec spec,
        RequestRouteValues routeValues,
        ClaimsPrincipal actor,
        RequestMetadata metadata,
        CancellationToken ct = default
    ) where TRequest : IRequest, ISchedulable =>
        throw new NotSupportedException();

    public ValueTask CancelAsync(string scheduleId, CancellationToken ct = default) => ValueTask.CompletedTask;
}
