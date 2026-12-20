using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

public static partial class PortiaHttpBinding
{
    /// <summary>Accepts an authorized HTTP request for queued delivery using its validated credential.</summary>
    /// <typeparam name="TRequest">The request contract.</typeparam>
    /// <param name="queue">The publisher that accepts the request.</param>
    /// <param name="request">The authorized request.</param>
    /// <param name="httpContext">The HTTP request that supplied the route.</param>
    /// <param name="context">The authorized execution context.</param>
    /// <param name="resolveWildcardValues">Supplies the wildcard values the contract cannot determine.</param>
    /// <param name="ct">Cancels publication.</param>
    /// <returns>The publisher's acceptance.</returns>
    public static ValueTask EnqueueAuthenticatedAsync<TRequest>(
        IRequestQueuePublisher queue,
        TRequest request,
        HttpContext httpContext,
        RequestDispatchContext context,
        Func<HttpContext, RequestRouteValues>? resolveWildcardValues,
        CancellationToken ct
    ) where TRequest : IRequest, IQueuable
    {
        var credential = RequestDispatchContext.GetTransportCredential(context)
                         ?? throw new BadHttpRequestException(
                             "Asynchronous delivery requires a validated Bearer credential.");

        return queue.EnqueueAsync(request, new RequestQueueOptions
        {
            RouteValues = ResolveQueueRouteValues(request, httpContext, resolveWildcardValues),
            ActorToken = credential,
            Metadata = context.Metadata
        }, ct);
    }

    static RequestRouteValues ResolveQueueRouteValues(
        IRequest request,
        HttpContext httpContext,
        Func<HttpContext, RequestRouteValues>? resolveWildcardValues
    )
    {
        if (request is not ITenantRequest && resolveWildcardValues is null)
            return RequestRouteValues.None;

        var route = httpContext.RequestServices.GetRequiredService<RequestTransportCatalog>().Get(request.GetType()).Route;
        var tenantRealm = request is ITenantRequest tenant
            ? tenant.Tenant.Value ?? throw new BadHttpRequestException("A tenant request requires a queue route realm.")
            : null;

        if (tenantRealm is not null && route.Realm != RequestRouteAttribute.Wildcard &&
            !string.Equals(tenantRealm, route.Realm, StringComparison.Ordinal))
        {
            throw new BadHttpRequestException("The declared queue route realm conflicts with the request's tenant.");
        }

        var values = resolveWildcardValues is null
            ? RequestRouteValues.None
            : resolveWildcardValues(httpContext) ??
              throw new InvalidOperationException("The queue route values resolver returned null.");

        ValidateWildcardValue(tenantRealm ?? route.Realm, values.Realm, nameof(values.Realm));
        ValidateWildcardValue(route.Area, values.Area, nameof(values.Area));
        ValidateWildcardValue(route.Resource, values.Resource, nameof(values.Resource));
        ValidateWildcardValue(route.Operation, values.Operation, nameof(values.Operation));

        return tenantRealm is not null && route.Realm == RequestRouteAttribute.Wildcard
            ? values with { Realm = tenantRealm }
            : values;
    }

    static void ValidateWildcardValue(string declared, string? supplied, string segment)
    {
        if (supplied is not null && declared != RequestRouteAttribute.Wildcard)
            throw new BadHttpRequestException($"The request already determines the queue route segment '{segment}'.");
    }
}
