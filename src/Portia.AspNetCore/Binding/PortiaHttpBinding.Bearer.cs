using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;

namespace Cntryl.Portia;

public static partial class PortiaHttpBinding
{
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
}
