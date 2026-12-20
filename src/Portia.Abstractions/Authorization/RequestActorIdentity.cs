using System.Collections.Immutable;
using System.Security.Claims;

namespace Cntryl.Portia;

/// <summary>An identity captured with its authentication and claim mappings.</summary>
public sealed class RequestActorIdentity
{
    internal RequestActorIdentity(ClaimsIdentity identity)
    {
        Name = identity.Name;
        AuthenticationType = identity.AuthenticationType;
        IsAuthenticated = identity.IsAuthenticated;
        NameClaimType = identity.NameClaimType;
        RoleClaimType = identity.RoleClaimType;
        Label = identity.Label;
        Claims = [.. identity.Claims.Select(claim => new RequestActorClaim(claim))];
    }

    /// <summary>Gets the selected name of the identity.</summary>
    public string? Name { get; }

    /// <summary>Gets the authentication evidence reported by the identity.</summary>
    public string? AuthenticationType { get; }

    /// <summary>Gets whether the identity was authenticated.</summary>
    public bool IsAuthenticated { get; }

    /// <summary>Gets the claim type used for the name.</summary>
    public string NameClaimType { get; }

    /// <summary>Gets the claim type used for role lookups.</summary>
    public string RoleClaimType { get; }

    /// <summary>Gets the identity label, if present.</summary>
    public string? Label { get; }

    /// <summary>Gets the identity's claims in their original order.</summary>
    public ImmutableArray<RequestActorClaim> Claims { get; }
}
