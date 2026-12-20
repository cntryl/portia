using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

/// <summary>Inspects a host's generated request registrations without activating application handlers.</summary>
public static class PortiaRequestCatalogExtensions
{
    static readonly ILookup<Type, JsonObject> NoRoutes = Array.Empty<(Type Request, JsonObject Route)>()
        .ToLookup(value => value.Request, value => value.Route);

    /// <summary>Creates a deterministic JSON inventory of the request registrations selected by the host.</summary>
    /// <param name="services">The built application's service provider.</param>
    /// <returns>An independent snapshot for tests or tooling.</returns>
    /// <remarks>The snapshot includes internal and send-only registrations. No endpoint is mapped.</remarks>
    public static JsonObject CreatePortiaRequestCatalog(this IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return CreateCatalog(services, NoRoutes);
    }

    internal static JsonObject CreateCatalog(IServiceProvider services, ILookup<Type, JsonObject> routes)
    {
        var registry = services.GetRequiredService<RequestRegistry>();
        var transport = services.GetServices<RequestTransportRegistration>()
            .DistinctBy(item => item.RequestType).ToDictionary(item => item.RequestType);
        var types = services.GetServices<RequestHandlerRegistration>().Select(item => item.RequestType)
            .Concat(transport.Keys).Concat(routes.Select(group => group.Key)).Distinct()
            .OrderBy(type => transport.GetValueOrDefault(type)?.Discriminator.Name, StringComparer.Ordinal)
            .ThenBy(type => transport.GetValueOrDefault(type)?.Discriminator.Version)
            .ThenBy(type => type.ToString(), StringComparer.Ordinal)
            .ThenBy(type => type.Assembly.GetName().Name, StringComparer.Ordinal);
        var requests = new JsonArray();

        foreach (var type in types)
        {
            var descriptor = transport.GetValueOrDefault(type);
            var registration = registry.FindHandler(type);
            var declaredRoute = descriptor?.Route;
            requests.Add((JsonNode)new JsonObject
            {
                ["type"] = type.ToString(),
                ["assembly"] = type.Assembly.GetName().Name,
                ["discriminator"] = descriptor?.Discriminator.Name,
                ["schemaVersion"] = descriptor?.Discriminator.Version,
                ["handled"] = registration is not null,
                ["callable"] = typeof(ICallable).IsAssignableFrom(type),
                ["readOnly"] = typeof(IReadOnlyRequest).IsAssignableFrom(type),
                ["authorization"] = DescribeAuthorization(registry, type),
                ["transports"] = new JsonArray(descriptor?.Transports.Select(item => item.Value)
                    .Order(StringComparer.Ordinal).Select(value => (JsonNode?)JsonValue.Create(value)).ToArray() ?? []),
                ["transportRoute"] = declaredRoute is null ? null : new JsonObject
                {
                    ["realm"] = declaredRoute.Realm,
                    ["area"] = declaredRoute.Area,
                    ["resource"] = declaredRoute.Resource,
                    ["operation"] = declaredRoute.Operation
                },
                ["http"] = new JsonArray(routes[type].Cast<JsonNode?>().ToArray())
            });
        }


        return new JsonObject { ["formatVersion"] = 1, ["requests"] = requests };
    }

    internal static JsonObject DescribeAuthorization(RequestRegistry registry, Type type)
    {
        var handler = registry.FindHandler(type);
        var authorizers = registry.Policies(type).Authorizers;
        var composed = registry.ActorPolicy(type);
        var authenticated = typeof(IAuthenticatedRequest).IsAssignableFrom(type);
        var system = typeof(ISystemRequest).IsAssignableFrom(type);
        var isPublic = typeof(IPublicRequest).IsAssignableFrom(type);
        var actor = composed?.ToString().ToLowerInvariant() ?? ((authenticated, system, isPublic) switch
        {
            (true, false, false) => "authenticated",
            (false, true, false) => "system",
            (false, false, true) => "public",
            (false, false, false) => "unspecified",
            _ => "ambiguous"
        });

        var description = new JsonObject
        {
            ["actor"] = actor,
            ["standardActorPolicy"] = composed.HasValue || authorizers.Any(item => item.AuthorizerType == typeof(AuthenticatedRequestActorAuthorizer)
                || item.AuthorizerType == typeof(SystemRequestActorAuthorizer)),
            ["permission"] = handler?.StaticPermission,
            ["dynamicPermission"] = handler is { StaticPermission: null, Permission: not null },
            ["hasAuthorizer"] = authorizers.Any(item => item is not PermissionAuthorizerRegistration
                && item.AuthorizerType != typeof(AuthenticatedRequestActorAuthorizer)
                && item.AuthorizerType != typeof(SystemRequestActorAuthorizer))
        };

        var permissions = new JsonArray();

        foreach (var authorizer in authorizers)
        {
            if (authorizer.DescribePermissions() is { } policy)
                permissions.Add((JsonNode)policy);
        }

        if (permissions.Count != 0)
            description.Add("authorizerPermissions", permissions);

        return description;
    }
}
