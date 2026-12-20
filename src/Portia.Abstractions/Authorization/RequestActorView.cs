using System.Collections.Immutable;
using System.Security.Claims;

namespace Cntryl.Portia;

/// <summary>Immutable identity evidence shared by the participants in a request or reaction.</summary>
public sealed class RequestActorView
{
    readonly ClaimsPrincipal _principal;

    /// <summary>Captures the principal at an execution boundary.</summary>
    /// <param name="principal">The principal established by the caller or validated ingress.</param>
    public RequestActorView(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        _principal = Copy(principal);
        var selected = _principal.Identity;

        var identities = ImmutableArray.CreateBuilder<RequestActorIdentity>();

        foreach (var identity in _principal.Identities)
        {
            var view = new RequestActorIdentity(identity);
            identities.Add(view);

            if (ReferenceEquals(identity, selected))
                Identity = view;
        }

        Identities = identities.ToImmutable();
        Claims = [.. Identities.SelectMany(identity => identity.Claims)];
    }

    /// <summary>Gets the principal's selected identity, when present.</summary>
    public RequestActorIdentity? Identity { get; }

    /// <summary>Gets all identities in the order captured from the principal.</summary>
    public ImmutableArray<RequestActorIdentity> Identities { get; }

    /// <summary>Gets the claims from every identity, including duplicates.</summary>
    public ImmutableArray<RequestActorClaim> Claims { get; }

    /// <summary>Finds the first claim of the specified type.</summary>
    public RequestActorClaim? FindFirst(string type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return Claims.FirstOrDefault(claim => string.Equals(claim.Type, type, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Returns whether a claim has the given type and value.</summary>
    public bool HasClaim(string type, string value) => _principal.HasClaim(type, value);

    /// <summary>Applies each identity's role mapping to the role lookup.</summary>
    public bool IsInRole(string role) => _principal.IsInRole(role);

    /// <summary>Requires one unambiguous authenticated subject and issuer for an application decision.</summary>
    /// <param name="denialMessage">The operation-specific denial when the actor cannot be attributed.</param>
    /// <returns>The issued identity, or a forbidden result.</returns>
    public Result<ActorAttribution> RequireIssuedIdentity(string denialMessage) =>
        ActorAttribution.TryFromAuthenticatedActor(this, out var attribution)
            ? Result<ActorAttribution>.Success(attribution)
            : RequestError.Forbidden(denialMessage);

    /// <summary>Creates a mutable principal for an API that requires one.</summary>
    public ClaimsPrincipal ToClaimsPrincipal() => Copy(_principal);

    internal ClaimsPrincipal Principal => _principal;

    static ClaimsPrincipal Copy(ClaimsPrincipal principal) =>
        new(principal.Identities.Select(identity => new ClaimsIdentity(identity)));
}
