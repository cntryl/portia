namespace Cntryl.Portia;

/// <summary>
///     Schedules a no-result request for future or recurring dispatch. Schedules are durable system
///     work and carry only the approved system identity in the stored definition.
/// </summary>
public interface IRequestScheduler
{
    /// <summary>Ensures that the concrete schedule route contains the requested durable definition.</summary>
    /// <typeparam name="TRequest">The concrete request type.</typeparam>
    /// <param name="request">The request to schedule.</param>
    /// <param name="options">The definition, system identity, and optional route values and logical metadata.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>The concrete schedule route, which can later cancel or replace the schedule.</returns>
    /// <remarks>Identical inputs at a route produce a stable definition across worker restarts.</remarks>
    ValueTask<string> EnsureAsync<TRequest>(
        TRequest request,
        RequestScheduleOptions options,
        CancellationToken ct = default
    ) where TRequest : IRequest, ISchedulable;

    /// <summary>Schedules a request marked <see cref="ISchedulable" />.</summary>
    /// <typeparam name="TRequest">The concrete request type.</typeparam>
    /// <param name="request">The request to schedule.</param>
    /// <param name="options">The definition, system identity, and optional route values and logical metadata.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>The concrete schedule route, which can later cancel or replace the schedule.</returns>
    ValueTask<string> ScheduleAsync<TRequest>(
        TRequest request,
        RequestScheduleOptions options,
        CancellationToken ct = default
    ) where TRequest : IRequest, ISchedulable;

    /// <summary>Cancels a previously scheduled request.</summary>
    /// <param name="scheduleId">The concrete route returned by <c>ScheduleAsync</c> or <c>EnsureAsync</c>.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>A task representing the cancellation.</returns>
    ValueTask CancelAsync(string scheduleId, CancellationToken ct = default);
}
