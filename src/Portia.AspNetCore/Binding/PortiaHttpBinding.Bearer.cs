using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;

namespace Cntryl.Portia;

public static partial class PortiaHttpBinding
{
    /// <summary>Reads exactly one nonempty Bearer credential, or null when authorization is absent.</summary>
    /// <param name="context">The current HTTP request.</param>
    /// <returns>The raw credential, or <see langword="null" /> when no Authorization header was sent.</returns>
    /// <exception cref="Microsoft.AspNetCore.Http.BadHttpRequestException">
    ///     The header is present but does not carry exactly one nonempty Bearer credential.
    /// </exception>
    public static string? ReadBearerCredential(HttpContext context) =>
        TryReadBearerCredential(context, out var credential)
            ? credential
            : throw new BadHttpRequestException("Authorization must contain one Bearer credential.");

    static string? ReadAuthenticatedBearerCredential(HttpContext context)
    {
        var result = context.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult;

        if (result is not { Succeeded: true } || !ReferenceEquals(result.Principal, context.User))
            return null;

        var authenticated = result.Properties?.GetTokenValue("access_token");
        return !string.IsNullOrEmpty(authenticated) && TryReadBearerCredential(context, out var supplied) &&
               string.Equals(supplied, authenticated, StringComparison.Ordinal)
            ? authenticated
            : null;
    }

    static bool TryReadBearerCredential(HttpContext context, out string? credential)
    {
        var values = context.Request.Headers.Authorization;
        credential = null;

        if (values.Count == 0)
            return true;

        if (values.Count != 1 || values[0] is not { } value ||
            !value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var token = value.AsSpan(7).Trim();

        if (token.IsEmpty || token.Contains(' '))
            return false;

        credential = token.ToString();
        return true;
    }

    /// <summary>Reports whether the caller sent an Authorization header or was authenticated by any scheme.</summary>
    /// <param name="context">The current HTTP request.</param>
    /// <returns><see langword="false" /> only for an anonymous caller.</returns>
    public static bool HasCredentials(HttpContext context) =>
        context.Request.Headers.Authorization.Count != 0 || IsAuthenticated(context);

    static bool IsAuthenticated(HttpContext context) =>
        context.User.Identities.Any(identity => identity.IsAuthenticated);

    /// <summary>Rejects an authenticated identity that cannot be replayed by a durable worker.</summary>
    public static string? ReadPortableBearerCredential(HttpContext context)
    {
        var credential = ReadBearerCredential(context);

        if (credential is null && IsAuthenticated(context))
        {
            throw new BadHttpRequestException(
                "Asynchronous delivery of an authenticated request requires a Bearer credential.");
        }


        return credential;
    }
}
