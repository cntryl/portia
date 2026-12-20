using System.Collections.Concurrent;
using System.Collections.Frozen;

namespace Cntryl.Portia;

/// <summary>Composes generated descriptors without resolving any application components.</summary>
public sealed class RequestRegistry
{
    readonly RequestAuthorizerRegistration[] _authorizers;
    readonly RequestPipelineBehaviorRegistration[] _behaviors;
    readonly RequestGuardRegistration[] _guards;
    readonly Dictionary<Type, RequestHandlerRegistration> _handlers = [];

    readonly Dictionary<Type, string> _names = [];
    readonly Dictionary<Type, RequestActorPolicy> _actorPolicies = [];

    // Registrations are fixed for the life of the process, so the applicable set for a request
    // type is computed once instead of re-filtered and re-allocated on every dispatch.
    readonly ConcurrentDictionary<Type, RequestPolicies> _policies = new();

    /// <summary>Creates the registry and rejects conflicting registrations.</summary>
    /// <param name="handlers">Generated handler descriptors.</param>
    /// <param name="authorizers">Generated authorizer descriptors.</param>
    /// <param name="behaviors">Generated ordered pipeline behavior descriptors.</param>
    /// <param name="requests">
    ///     Generated transport descriptors, which carry each transported
    ///     request's declared discriminator. A request absent here is never transported and reports
    ///     its CLR type name.
    /// </param>
    public RequestRegistry(
        IEnumerable<RequestHandlerRegistration> handlers,
        IEnumerable<RequestAuthorizerRegistration> authorizers,
        IEnumerable<RequestPipelineBehaviorRegistration> behaviors,
        IEnumerable<RequestTransportRegistration> requests
    )
        : this(handlers, authorizers, behaviors, [], requests)
    {
    }

    /// <summary>Creates the registry with unary guards and rejects conflicting registrations.</summary>
    /// <param name="handlers">Generated handler descriptors.</param>
    /// <param name="authorizers">Generated authorizer descriptors.</param>
    /// <param name="behaviors">Generated ordered pipeline behavior descriptors.</param>
    /// <param name="guards">Generated request guard descriptors, in registration order.</param>
    /// <param name="requests">Generated request transport descriptors.</param>
    public RequestRegistry(
        IEnumerable<RequestHandlerRegistration> handlers,
        IEnumerable<RequestAuthorizerRegistration> authorizers,
        IEnumerable<RequestPipelineBehaviorRegistration> behaviors,
        IEnumerable<RequestGuardRegistration> guards,
        IEnumerable<RequestTransportRegistration> requests
    )
        : this(handlers, authorizers, behaviors, guards, requests, null)
    {
    }

    internal RequestRegistry(
        IEnumerable<RequestHandlerRegistration> handlers,
        IEnumerable<RequestAuthorizerRegistration> authorizers,
        IEnumerable<RequestPipelineBehaviorRegistration> behaviors,
        IEnumerable<RequestGuardRegistration> guards,
        IEnumerable<RequestTransportRegistration> requests,
        RequestAuthorizationRequirement? authorization,
        bool requestActorAuthorizationRequired = false,
        IReadOnlyDictionary<Type, RequestActorPolicy>? actorPolicies = null
    )
    {
        ArgumentNullException.ThrowIfNull(handlers);
        ArgumentNullException.ThrowIfNull(authorizers);
        ArgumentNullException.ThrowIfNull(behaviors);
        ArgumentNullException.ThrowIfNull(guards);
        ArgumentNullException.ThrowIfNull(requests);
        var transportRegistrations = new Dictionary<Type, RequestTransportRegistration>();

        foreach (var registration in requests)
        {
            if (transportRegistrations.TryGetValue(registration.RequestType, out var existing))
            {
                if (!existing.HasSameContractAs(registration))
                {
                    throw registration.ConflictingContract();
                }

                continue;
            }

            transportRegistrations.Add(registration.RequestType, registration);
            _names.Add(registration.RequestType, registration.Discriminator.Name);
        }


        foreach (var registration in handlers)
        {
            if (_handlers.TryGetValue(registration.RequestType, out var existing) &&
                existing.HandlerType != registration.HandlerType)
            {
                throw new InvalidOperationException(
                    $"Request '{registration.RequestType}' has conflicting handlers '{existing.HandlerType}' and '{registration.HandlerType}'.");
            }

            // One registration serves a request type, so a second shape would replace the first and the
            // replaced shape would stop dispatching.
            if (existing is not null && existing.Shape != registration.Shape)
            {
                throw new InvalidOperationException(
                    $"Request '{registration.RequestType}' is handled as both {existing.Shape} and {registration.Shape}. Handle a request through one contract.");
            }

            _handlers[registration.RequestType] = registration;
        }

        var policies = authorizers.ToArray();

        if (policies.FirstOrDefault(registration => !Enum.IsDefined(registration.Stage)) is { } invalid)
        {
            throw new ArgumentOutOfRangeException(nameof(authorizers), invalid.Stage,
                "Choose a defined authorization stage.");
        }


        foreach (var group in policies.GroupBy(registration => (registration.ScopeType, registration.AuthorizerType)))
        {
            if (group.Select(registration => registration.Stage).Distinct().Skip(1).Any())
            {
                throw new InvalidOperationException($"Authorizer '{group.Key.AuthorizerType}' has conflicting stages.");
            }
        }

        // Dispatch runs this list as given, so the stage order is established here once.
        _authorizers =
        [
            .. policies
                .DistinctBy(registration => (registration.ScopeType, registration.AuthorizerType))
                .OrderBy(registration => registration.Stage)
        ];
        var extensions = behaviors.ToArray();

        foreach (var group in extensions.GroupBy(registration => (registration.ScopeType, registration.BehaviorType)))
        {
            if (group.Select(registration => registration.Order).Distinct().Skip(1).Any())
            {
                throw new InvalidOperationException(
                    $"Pipeline behavior '{group.Key.BehaviorType}' has conflicting orders.");
            }
        }


        _behaviors =
        [
            .. extensions.DistinctBy(registration => (registration.ScopeType, registration.BehaviorType))
                .OrderBy(registration => registration.Order)
        ];
        _guards =
        [
            .. guards.DistinctBy(registration => (registration.ScopeType, registration.GuardType))
        ];

        if (_guards.Select(registration => registration.GuardType)
                .Intersect(_authorizers.Select(registration => registration.AuthorizerType))
                .FirstOrDefault() is { } dualRole)
        {
            throw ConflictingAuthorizationRole(dualRole);
        }


        TenantRequestTypes = _handlers.Keys.Where(typeof(ITenantRequest).IsAssignableFrom).ToFrozenSet();
        PermissionRequestTypes = _handlers.Values
            .Where(registration => registration.Permission is not null)
            .Select(registration => registration.RequestType)
            .ToFrozenSet();
        var scopedAuthorizers = _authorizers.Where(authorizer => authorizer.RequiresScopedPermissionEvaluator).ToArray();
        ScopedPermissionRequestTypes = _handlers.Keys
            .Where(type => scopedAuthorizers.Any(authorizer => authorizer.ScopeType.IsAssignableFrom(type)))
            .ToFrozenSet();
        var conflictingActorPolicies = new HashSet<Type>();

        if (actorPolicies is { Count: > 0 })
        {
            foreach (var type in _handlers.Keys)
            {
                var selected = actorPolicies.Where(item => item.Key.IsAssignableFrom(type))
                    .Select(item => item.Value).Distinct().ToArray();

                if (selected.Length == 0)
                    continue;

                if (selected is not [var policy] || ActorClassificationCount(type) > 1 ||
                    LegacyActorPolicy(type) is { } legacy && policy != legacy)
                {
                    _ = conflictingActorPolicies.Add(type);
                    continue;
                }

                _actorPolicies.Add(type, policy);
            }
        }

        ConflictingActorPolicyTypes = conflictingActorPolicies.ToFrozenSet();
        RequiresAuthorization = authorization is not null;
        var unprotected = authorization is null
            ? FrozenSet<Type>.Empty
            : _handlers.Values
                .Where(registration => registration.Permission is null &&
                                       !authorization.AllowsAnonymous(registration.RequestType) &&
                                       !_actorPolicies.ContainsKey(registration.RequestType) &&
                                       !_authorizers.Any(authorizer =>
                                           authorizer.ScopeType.IsAssignableFrom(registration.RequestType)))
                .Select(registration => registration.RequestType)
                .ToFrozenSet();

        InvalidActorClassificationTypes = authorization is not null || requestActorAuthorizationRequired
            ? _handlers.Keys.Where(type =>
            {
                var count = ActorClassificationCount(type);
                return count > 1 || (requestActorAuthorizationRequired && count == 0 && !_actorPolicies.ContainsKey(type));
            }).ToFrozenSet()
            : FrozenSet<Type>.Empty;
        MissingActorAuthorizationTypes = authorization is null
            ? FrozenSet<Type>.Empty
            : _handlers.Keys.Where(type =>
            {
                if (_actorPolicies.ContainsKey(type) || ActorClassificationCount(type) != 1)
                    return false;

                if (typeof(IPublicRequest).IsAssignableFrom(type))
                    return !authorization.AllowsAnonymous(type);

                var family = typeof(ISystemRequest).IsAssignableFrom(type)
                    ? typeof(ISystemRequest)
                    : typeof(IAuthenticatedRequest);
                return !_authorizers.Any(authorizer => authorizer.Stage == AuthorizationStage.Principal &&
                    authorizer.ScopeType.IsInterface && family.IsAssignableFrom(authorizer.ScopeType) &&
                    authorizer.ScopeType.IsAssignableFrom(type));
            }).ToFrozenSet();
        UnprotectedRequestTypes = unprotected.Concat(InvalidActorClassificationTypes)
            .Concat(MissingActorAuthorizationTypes).Concat(ConflictingActorPolicyTypes).ToFrozenSet();
    }

    internal static InvalidOperationException ConflictingAuthorizationRole(Type type) => new(
        $"'{type}' is registered as both a request authorizer and a request guard. Authorization and preflight run at different lifecycle phases; split it into two types.");

    // Fail-closed authorization is a composition decision, so the unprotected set is computed once
    // from the complete registration graph; dispatch only reads a cached flag per request type.
    internal bool RequiresAuthorization { get; }

    internal IReadOnlySet<Type> UnprotectedRequestTypes { get; }

    // This can only be known after generated registrations from every feature assembly compose.
    // Hosting validates the resulting immutable set without resolving a scoped evaluator.
    internal IReadOnlySet<Type> TenantRequestTypes { get; }
    internal IReadOnlySet<Type> PermissionRequestTypes { get; }
    internal IReadOnlySet<Type> ScopedPermissionRequestTypes { get; }

    internal IReadOnlySet<Type> InvalidActorClassificationTypes { get; }

    internal IReadOnlySet<Type> MissingActorAuthorizationTypes { get; }

    internal IReadOnlySet<Type> ConflictingActorPolicyTypes { get; }

    internal RequestActorPolicy? ActorPolicy(Type type) =>
        _actorPolicies.TryGetValue(type, out var policy) ? policy : null;

    static RequestActorPolicy? LegacyActorPolicy(Type type) =>
        typeof(IAuthenticatedRequest).IsAssignableFrom(type) ? RequestActorPolicy.Authenticated
        : typeof(ISystemRequest).IsAssignableFrom(type) ? RequestActorPolicy.System
        : typeof(IPublicRequest).IsAssignableFrom(type) ? RequestActorPolicy.Public
        : null;

    static int ActorClassificationCount(Type type) =>
        (typeof(IAuthenticatedRequest).IsAssignableFrom(type) ? 1 : 0) +
        (typeof(ISystemRequest).IsAssignableFrom(type) ? 1 : 0) +
        (typeof(IPublicRequest).IsAssignableFrom(type) ? 1 : 0);

    internal RequestHandlerRegistration Handler(Type requestType) =>
        FindHandler(requestType) ??
        throw new InvalidOperationException($"No handler is registered for request type '{requestType}'.");

    internal RequestHandlerRegistration? FindHandler(Type requestType) => _handlers.GetValueOrDefault(requestType);

    internal RequestPolicies Policies(Type requestType) => _policies.GetOrAdd(requestType, static (type, registry) =>
            new RequestPolicies(
                registry._names.TryGetValue(type, out var name) ? name : type.Name,
                registry.Authorizers(type),
                [
                    .. registry._behaviors.Where(registration => registration.ScopeType.IsAssignableFrom(type))
                        .Reverse()
                ],
                [
                    .. registry._guards.Where(registration => registration.ScopeType.IsAssignableFrom(type))
                ],
                registry.UnprotectedRequestTypes.Contains(type),
                registry.TenantRequestTypes.Contains(type),
                registry.ActorPolicy(type)),
        this);

    // A declared permission joins the list at its own stage. The sort is stable, so the declared check
    // precedes authorizers registered at that stage and registration order holds within every stage.
    RequestAuthorizerRegistration[] Authorizers(Type requestType)
    {
        var applicable = _authorizers.Where(registration => registration.ScopeType.IsAssignableFrom(requestType));
        return _handlers.TryGetValue(requestType, out var handler) && handler.Permission is { } permission
            ?
            [
                .. applicable.Prepend(new PermissionAuthorizerRegistration(requestType, permission))
                    .OrderBy(registration => registration.Stage)
            ]
            : [.. applicable];
    }
}
