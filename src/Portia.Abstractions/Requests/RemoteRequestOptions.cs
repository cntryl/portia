namespace Cntryl.Portia;

/// <summary>Specifies routing, credentials, and logical identity for a remote request.</summary>
public sealed class RemoteRequestOptions
{
    /// <summary>Supplies route segments that the request contract leaves open.</summary>
    public RequestRouteValues RouteValues { get; init; } = RequestRouteValues.None;

    /// <summary>Supplies an opaque actor credential for validation by the receiver.</summary>
    public string? ActorToken { get; init; }

    /// <summary>Supplies the logical identity to propagate. Omitting this uses the request's identity.</summary>
    public RequestMetadata? Metadata { get; init; }
}
