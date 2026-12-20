using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;

namespace Cntryl.Portia;

public sealed partial class PortiaBuilder
{
    /// <summary>Registers the request handlers declared by a component.</summary>
    /// <typeparam name="THandler">The component whose handler role to activate.</typeparam>
    /// <returns>This builder, for chaining.</returns>
    public PortiaBuilder AddRequestHandler<THandler>() where THandler : class =>
        AddRequestComponent<THandler>(RequestComponentRole.Handler);

    /// <summary>Registers the authorizers declared by a component in application registration order.</summary>
    /// <typeparam name="TAuthorizer">The component whose authorizer role to activate.</typeparam>
    /// <returns>This builder, for chaining.</returns>
    public PortiaBuilder AddRequestAuthorizer<TAuthorizer>() where TAuthorizer : class =>
        AddRequestComponent<TAuthorizer>(RequestComponentRole.Authorizer);

    /// <summary>Registers named permissions and a scope resolver in application registration order.</summary>
    public PortiaBuilder AddScopedPermissionPolicy<TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TResolver>(
        RequestPermissionPolicy<TRequest> permissions
    )
        where TRequest : IRequestBase
        where TResolver : class, IRequestPermissionScopeResolver<TRequest> =>
        AddRequestFeature(feature => feature.AddScopedPermissionPolicy<TRequest, TResolver>(permissions));

    /// <summary>Registers the declared pipeline behaviors at the given order. Lower orders execute outermost.</summary>
    /// <typeparam name="TBehavior">The component whose behavior role to activate.</typeparam>
    /// <param name="order">The position of the behavior in the pipeline.</param>
    /// <returns>This builder, for chaining.</returns>
    public PortiaBuilder AddRequestPipelineBehavior<TBehavior>(int order = 0) where TBehavior : class =>
        AddRequestComponent<TBehavior>(RequestComponentRole.Behavior, order: order);

    /// <summary>Registers the request guards declared by a component.</summary>
    /// <typeparam name="TGuard">The component whose guard role to activate.</typeparam>
    /// <returns>This builder, for chaining.</returns>
    public PortiaBuilder AddRequestGuard<TGuard>() where TGuard : class =>
        AddRequestComponent<TGuard>(RequestComponentRole.Guard);

    /// <summary>Validates and registers a feature's selected request components together.</summary>
    /// <param name="configure">Selects the feature components at the composition site.</param>
    /// <returns>This builder, for chaining.</returns>
    public PortiaBuilder AddRequestFeature(Action<IRequestFeatureRegistration> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        lock (_generatedRegistrationGate)
        {
            var registrations = new RequestComponentRegistration();
            configure(registrations);
            ValidateRoleSeparation(registrations);
            ApplyRequestComponents(registrations);
        }

        return this;
    }

    /// <summary>Applies the declaring assembly's generated event metadata once.</summary>
    /// <param name="events">The shared event registration callback.</param>
    /// <returns>This builder, for chaining.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public PortiaBuilder AddGeneratedComponentEvents(Action<IPortiaComponentRegistration> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        return AddGeneratedRegistrations(events, builder =>
        {
            var registrations = new RequestComponentRegistration();
            events(registrations);

            foreach (var register in registrations.Events)
                register(builder);
        });
    }

    PortiaBuilder AddRequestComponent<TComponent>(
        RequestComponentRole role,
        int order = 0
    ) where TComponent : class
    {
        lock (_generatedRegistrationGate)
        {
            var registrations = new RequestComponentRegistration();
            registrations.Add<TComponent>(role, order);
            ApplyRequestComponents(registrations);
        }

        return this;
    }

    void ApplyRequestComponents(RequestComponentRegistration registrations)
    {
        ValidateRequestComponents(registrations);

        foreach (var events in registrations.SharedEvents)
            _ = AddGeneratedComponentEvents(events);

        foreach (var handler in registrations.Handlers)
            _ = AddGeneratedHandler(handler);

        foreach (var authorizer in registrations.Authorizers)
            _ = AddGeneratedAuthorizer(authorizer);

        foreach (var guard in registrations.Guards)
            _ = AddGeneratedGuard(guard);

        foreach (var behavior in registrations.Behaviors)
            _ = AddGeneratedBehavior(behavior);

        foreach (var request in registrations.Requests)
            _ = AddGeneratedRequest(request);
    }

    void ValidateRoleSeparation(RequestComponentRegistration registrations)
    {
        if (registrations.Guards.Count != 0)
        {
            var guards = registrations.Guards.Select(guard => guard.GuardType).ToHashSet();
            var authorizers = registrations.Authorizers.Select(authorizer => authorizer.AuthorizerType)
                .Concat(_catalog.Authorizers.Keys.Select(key => key.AuthorizerType));

            if (authorizers.FirstOrDefault(guards.Contains) is { } conflict)
                throw RequestRegistry.ConflictingAuthorizationRole(conflict);
        }

        if (registrations.Authorizers.Count != 0 && _catalog.Guards.Count != 0)
        {
            var authorizers = registrations.Authorizers.Select(authorizer => authorizer.AuthorizerType).ToHashSet();

            if (_catalog.Guards.Select(key => key.GuardType).FirstOrDefault(authorizers.Contains) is { } conflict)
                throw RequestRegistry.ConflictingAuthorizationRole(conflict);
        }
    }

    void ValidateRequestComponents(RequestComponentRegistration registrations)
    {
        // Check the host catalog and conflicts within this selection before registering services or events.
        var handlers = registrations.Handlers.Count > 1 ? new Dictionary<Type, Type>() : null;
        var behaviors = registrations.Behaviors.Count > 1 ? new Dictionary<(Type, Type), int>() : null;
        var requests = registrations.Requests.Count > 1 ? new Dictionary<Type, RequestTransportRegistration>() : null;

        foreach (var handler in registrations.Handlers)
        {
            ValidateHandler(handler, _catalog.HandlerRequests);

            if (handlers is not null)
            {
                ValidateHandler(handler, handlers);
                handlers[handler.RequestType] = handler.HandlerType;
            }
        }

        var authorizers = registrations.Authorizers.Count > 1
            ? new Dictionary<(Type, Type), RequestAuthorizerRegistration>() : null;

        foreach (var authorizer in registrations.Authorizers)
        {
            var key = (authorizer.ScopeType, authorizer.AuthorizerType);

            if (_catalog.Authorizers.TryGetValue(key, out var existing) && !existing.HasSameConfiguration(authorizer))
                throw RequestRegistry.ConflictingAuthorizationDeclaration(authorizer);

            if (authorizers is not null)
                _ = AddAuthorizerDeclaration(authorizer, authorizers);
        }

        foreach (var behavior in registrations.Behaviors)
        {
            ValidateBehavior(behavior, _catalog.Behaviors);

            if (behaviors is not null)
            {
                ValidateBehavior(behavior, behaviors);
                behaviors[(behavior.ScopeType, behavior.BehaviorType)] = behavior.Order;
            }
        }

        foreach (var request in registrations.Requests)
        {
            ValidateRequest(request, _catalog.Requests);

            if (requests is not null)
            {
                ValidateRequest(request, requests);
                requests[request.RequestType] = request;
            }
        }
    }
}
