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

    /// <summary>Accepts an authorized HTTP request for queued delivery using its validated credential.</summary>
    /// <typeparam name="TRequest">The request contract.</typeparam>
    /// <param name="queue">The publisher that accepts the request.</param>
    /// <param name="request">The authorized request.</param>
    /// <param name="httpContext">The HTTP request that supplied the route.</param>
    /// <param name="context">The authorized execution context.</param>
    /// <param name="ct">Cancels publication.</param>
    /// <returns>The publisher's acceptance.</returns>
    public static ValueTask EnqueueAuthenticatedAsync<TRequest>(
        IRequestQueuePublisher queue,
        TRequest request,
        HttpContext httpContext,
        RequestDispatchContext context,
        CancellationToken ct
    ) where TRequest : IRequest, IQueuable
    {
        var credential = RequestDispatchContext.GetTransportCredential(context)
                         ?? throw new BadHttpRequestException(
                             "Asynchronous delivery requires a validated Bearer credential.");

        return queue.EnqueueAsync(request, new RequestQueueOptions
        {
            RouteValues = ResolveRouteValues(httpContext),
            ActorToken = credential,
            Metadata = context.Metadata
        }, ct);
    }
}
