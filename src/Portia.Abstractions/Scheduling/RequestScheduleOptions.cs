using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;

namespace Cntryl.Portia;

/// <summary>Specifies a durable schedule and the explicit system identity under which it fires.</summary>
public sealed record RequestScheduleOptions
{
    /// <summary>Captures the definition and its firing identity.</summary>
    /// <param name="spec">When and how the request fires.</param>
    /// <param name="systemActor">The system principal to validate before saving the schedule.</param>
    public RequestScheduleOptions(RequestScheduleSpec spec, ClaimsPrincipal systemActor)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(systemActor);
        Spec = spec;
        SystemActor = new RequestActorView(systemActor);
    }

    /// <summary>Gets when and how the request fires.</summary>
    public RequestScheduleSpec Spec { get; }

    /// <summary>Gets the captured identity to validate before saving the schedule.</summary>
    public RequestActorView SystemActor { get; }

    /// <summary>Supplies route segments that the request contract leaves open.</summary>
    public RequestRouteValues RouteValues { get; init; } = RequestRouteValues.None;

    /// <summary>Supplies logical metadata for the schedule template.</summary>
    public RequestMetadata? Metadata { get; init; }

    /// <inheritdoc />
    public override string ToString() => nameof(RequestScheduleOptions);

    internal bool TryGetSystemIdentity([NotNullWhen(true)] out ActorAttribution? identity)
    {
        identity = null;
        return RequestActor.IsSystem(SystemActor) && ActorAttribution.TryFromAuthenticatedActor(SystemActor, out identity);
    }

    internal RequestMetadata ResolveMetadata(IRequest request, string route, bool stable)
    {
        if (Metadata is { } metadata)
            return metadata;

        if (!stable || request is IIdentifiedRequest)
            return RequestMetadata.FromRequest(request);

        var id = Uuid.CreateVersion5(Uuid.UrlNamespace, "portia:schedule:" + route);
        return new RequestMetadata(id, id);
    }
}
