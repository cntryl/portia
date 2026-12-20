namespace Cntryl.Portia;

/// <summary>Specifies the route, credential, and identity for one notice publication.</summary>
public sealed record RequestNoticeOptions
{
    /// <summary>Supplies route segments that the request contract leaves open.</summary>
    public RequestRouteValues RouteValues { get; init; } = RequestRouteValues.None;

    /// <summary>Supplies an opaque actor credential for validation at delivery.</summary>
    public string? ActorToken { get; init; }

    /// <summary>Supplies the logical identity to propagate. Omitting this uses the request's identity.</summary>
    public RequestMetadata? Metadata { get; init; }

    /// <inheritdoc />
    public override string ToString() => nameof(RequestNoticeOptions);
}
