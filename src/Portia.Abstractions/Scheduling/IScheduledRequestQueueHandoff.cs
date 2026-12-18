using System.Security.Claims;

namespace Cntryl.Portia;

/// <summary>Accepts a validated single schedule firing for queue publication.</summary>
public interface IScheduledRequestQueueHandoff
{
    /// <summary>Publishes the firing and returns when the application can confirm queue acceptance.</summary>
    /// <param name="delivery">The validated firing and its request identity.</param>
    /// <param name="ct">A token that can cancel the handoff.</param>
    /// <returns>The asynchronous queue publication.</returns>
    ValueTask EnqueueAsync(ScheduledRequestQueueDelivery delivery, CancellationToken ct = default);
}

/// <summary>Provides the application with the validated inputs needed to publish a scheduled request to a queue.</summary>
/// <param name="Request">The schedulable and queuable request carried by the firing.</param>
/// <param name="ScheduleRoute">The concrete schedule route that fired.</param>
/// <param name="RouteValues">The route values from that firing for resolving the request's queue destination.</param>
/// <param name="Actor">The application-approved system actor for the firing.</param>
/// <param name="Metadata">The logical request identity to carry into the queue.</param>
public sealed record ScheduledRequestQueueDelivery(
    IRequest Request,
    string ScheduleRoute,
    RequestRouteValues RouteValues,
    ClaimsPrincipal Actor,
    RequestMetadata Metadata);
