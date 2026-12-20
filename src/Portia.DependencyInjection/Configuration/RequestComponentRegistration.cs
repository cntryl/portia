using System.Diagnostics.CodeAnalysis;

namespace Cntryl.Portia;

sealed class RequestComponentRegistration : IPortiaComponentRegistration, IRequestFeatureRegistration
{
    AuthorizationStage _stage;
    int _order;

    public List<RequestHandlerRegistration> Handlers { get; } = [];
    public List<RequestAuthorizerRegistration> Authorizers { get; } = [];
    public List<RequestGuardRegistration> Guards { get; } = [];
    public List<RequestPipelineBehaviorRegistration> Behaviors { get; } = [];
    public List<RequestTransportRegistration> Requests { get; } = [];
    public List<Action<PortiaBuilder>> Events { get; } = [];
    public List<Action<IPortiaComponentRegistration>> SharedEvents { get; } = [];

    public void Add<TComponent>(RequestComponentRole role, AuthorizationStage stage, int order) where TComponent : class
    {
        var metadata = GeneratedRequestComponent<TComponent>.Load();
        var (register, name) = role switch
        {
            RequestComponentRole.Handler => (metadata?.Handler, "request handler"),
            RequestComponentRole.Authorizer => (metadata?.Authorizer, "request authorizer"),
            RequestComponentRole.Guard => (metadata?.Guard, "request guard"),
            RequestComponentRole.Behavior => (metadata?.Behavior, "request pipeline behavior"),
            _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Choose a defined request component role.")
        };

        if (register is null)
        {
            throw new InvalidOperationException(
                $"No generated {name} metadata exists for '{typeof(TComponent)}'. Enable Portia.Generators in the declaring assembly and implement the corresponding Portia interface.");
        }

        _stage = stage;
        _order = order;
        register(this);

        if (metadata?.Events is { } events && !SharedEvents.Contains(events))
            SharedEvents.Add(events);
    }

    IRequestFeatureRegistration IRequestFeatureRegistration.AddRequestHandler<T>() =>
        Select<T>(RequestComponentRole.Handler);

    IRequestFeatureRegistration IRequestFeatureRegistration.AddRequestAuthorizer<T>(AuthorizationStage stage)
    {
        if (!Enum.IsDefined(stage))
            throw new ArgumentOutOfRangeException(nameof(stage), stage, "Choose a defined authorization stage.");

        return Select<T>(RequestComponentRole.Authorizer, stage);
    }

    IRequestFeatureRegistration IRequestFeatureRegistration.AddRequestPipelineBehavior<T>(int order) =>
        Select<T>(RequestComponentRole.Behavior, order: order);

    IRequestFeatureRegistration IRequestFeatureRegistration.AddRequestGuard<T>() =>
        Select<T>(RequestComponentRole.Guard);

    RequestComponentRegistration Select<T>(
        RequestComponentRole role,
        AuthorizationStage stage = AuthorizationStage.ResourceAccess,
        int order = 0
    ) where T : class
    {
        Add<T>(role, stage, order);
        return this;
    }

    void IPortiaComponentRegistration.AddRequestHandler<TRequest, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>(
        Func<TRequest, string>? permission,
        string? staticPermission
    ) =>
        Handlers.Add(new RequestRegistration<TRequest, THandler>(permission) { StaticPermission = staticPermission });

    void IPortiaComponentRegistration.AddRequestHandler<TRequest, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler, TResult>(
        Func<TRequest, string>? permission,
        string? staticPermission
    ) =>
        Handlers.Add(new RequestRegistration<TRequest, THandler, TResult>(permission) { StaticPermission = staticPermission });

    void IPortiaComponentRegistration.AddStreamHandler<TRequest, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler, TResult>(
        Func<TRequest, string>? permission,
        string? staticPermission
    ) =>
        Handlers.Add(new StreamRequestRegistration<TRequest, THandler, TResult>(permission) { StaticPermission = staticPermission });

    void IPortiaComponentRegistration.AddRequestAuthorizer<TRequest, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TAuthorizer>() =>
        Authorizers.Add(new RequestAuthorizerRegistration<TRequest, TAuthorizer>(_stage));

    void IPortiaComponentRegistration.AddPermissionAuthorizer<TRequest, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TAuthorizer>() =>
        Authorizers.Add(new RequestPermissionAuthorizerRegistration<TRequest, TAuthorizer>(_stage));

    void IPortiaComponentRegistration.AddRequestGuard<TRequest, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TGuard>() =>
        Guards.Add(new RequestGuardRegistration<TRequest, TGuard>());

    void IPortiaComponentRegistration.AddRequestBehavior<TRequest, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TBehavior>() =>
        Behaviors.Add(new RequestPipelineBehaviorRegistration<TRequest, TBehavior>(_order));

    void IPortiaComponentRegistration.AddRequestBehavior<TRequest, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TBehavior, TResult>() =>
        Behaviors.Add(new RequestPipelineBehaviorRegistration<TRequest, TBehavior, TResult>(_order));

    void IPortiaComponentRegistration.AddStreamBehavior<TRequest, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TBehavior, TResult>() =>
        Behaviors.Add(new StreamRequestPipelineBehaviorRegistration<TRequest, TBehavior, TResult>(_order));

    void IPortiaComponentRegistration.AddRequest(RequestTransportRegistration registration) => Requests.Add(registration);

    void IPortiaComponentRegistration.AddEvent<TEvent>(int version, string name) =>
        Events.Add(builder => builder.AddGeneratedEvent<TEvent>(version, name));
}
