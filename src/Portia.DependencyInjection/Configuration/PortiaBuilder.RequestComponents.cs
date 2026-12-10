using System.ComponentModel;

namespace Cntryl.Portia;

public sealed partial class PortiaBuilder
{
    /// <summary>Registers the request handlers declared by a component.</summary>
    /// <typeparam name="THandler">The component whose handler role to activate.</typeparam>
    /// <returns>This builder, for chaining.</returns>
    public PortiaBuilder AddRequestHandler<THandler>() where THandler : class =>
        AddRequestComponent<THandler>(RequestComponentRole.Handler);

    /// <summary>Registers the authorizers declared by a component at the selected pipeline stage.</summary>
    /// <typeparam name="TAuthorizer">The component whose authorizer role to activate.</typeparam>
    /// <param name="stage">The pipeline stage at which its policies run.</param>
    /// <returns>This builder, for chaining.</returns>
    public PortiaBuilder AddRequestAuthorizer<TAuthorizer>(AuthorizationStage stage = AuthorizationStage.ResourceAccess)
        where TAuthorizer : class
    {
        if (!Enum.IsDefined(stage))
            throw new ArgumentOutOfRangeException(nameof(stage), stage, "Choose a defined authorization stage.");

        return AddRequestComponent<TAuthorizer>(RequestComponentRole.Authorizer, stage);
    }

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

    /// <summary>Registers the request roles explicitly declared for the selected feature group.</summary>
    /// <typeparam name="TGroup">The feature's request group marker.</typeparam>
    /// <returns>This builder, for chaining.</returns>
    public PortiaBuilder AddRequestGroup<TGroup>() where TGroup : class
    {
        var register = GeneratedRequestGroup<TGroup>.Load() ?? throw new InvalidOperationException(
            $"No generated request group metadata exists for '{typeof(TGroup)}'. Declare group members and enable Portia.Generators in their assembly.");

        lock (_generatedRegistrationGate)
        {
            if (_generatedRegistrations.Contains(register))
                return this;

            var registrations = new RequestComponentRegistration();
            register(registrations);
            ValidateGroupRoleSeparation(registrations);
            ApplyRequestComponents(registrations);
            _ = _generatedRegistrations.Add(register);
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
        AuthorizationStage stage = AuthorizationStage.ResourceAccess,
        int order = 0
    ) where TComponent : class
    {
        lock (_generatedRegistrationGate)
        {
            var registrations = new RequestComponentRegistration();
            registrations.Add<TComponent>(role, stage, order);
            ApplyRequestComponents(registrations);
        }

        return this;
    }

    void ApplyRequestComponents(RequestComponentRegistration registrations)
    {
        ValidateRequestComponents(registrations);

        if (registrations.SharedEvents is { } events)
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

    void ValidateGroupRoleSeparation(RequestComponentRegistration registrations)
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
        var authorizers = registrations.Authorizers.Count > 1 ? new Dictionary<(Type, Type), AuthorizationStage>() : null;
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

        foreach (var authorizer in registrations.Authorizers)
        {
            ValidateAuthorizer(authorizer, _catalog.Authorizers);

            if (authorizers is not null)
            {
                ValidateAuthorizer(authorizer, authorizers);
                authorizers[(authorizer.ScopeType, authorizer.AuthorizerType)] = authorizer.Stage;
            }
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
