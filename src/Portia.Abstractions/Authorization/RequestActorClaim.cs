using System.Collections.Immutable;
using System.Security.Claims;

namespace Cntryl.Portia;

/// <summary>The captured evidence for one claim on a request or reaction actor.</summary>
public sealed class RequestActorClaim
{
    internal RequestActorClaim(Claim claim)
    {
        Type = claim.Type;
        Value = claim.Value;
        ValueType = claim.ValueType;
        Issuer = claim.Issuer;
        OriginalIssuer = claim.OriginalIssuer;
        Properties = claim.Properties.ToImmutableDictionary(StringComparer.Ordinal);
    }

    /// <summary>Gets the kind of claim.</summary>
    public string Type { get; }

    /// <summary>Gets the claim value.</summary>
    public string Value { get; }

    /// <summary>Gets the declared type of the value.</summary>
    public string ValueType { get; }

    /// <summary>Gets the issuer that supplied the claim.</summary>
    public string Issuer { get; }

    /// <summary>Gets the original issuer, before any reissuance.</summary>
    public string OriginalIssuer { get; }

    /// <summary>Gets the captured claim properties.</summary>
    public ImmutableDictionary<string, string> Properties { get; }
}
