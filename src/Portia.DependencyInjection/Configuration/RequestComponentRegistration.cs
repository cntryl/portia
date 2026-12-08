using System.Diagnostics.CodeAnalysis;

namespace Cntryl.Portia;

sealed class RequestComponentRegistration(AuthorizationStage stage = AuthorizationStage.ResourceAccess)
    : IPortiaComponentRegistration
{
    public List<RequestHandlerRegistration> Handlers { get; } = [];
    public List<RequestAuthorizerRegistration> Authorizers { get; } = [];
    public List<RequestGuardRegistration> Guards { get; } = [];
    public List<RequestTransportRegistration> Requests { get; } = [];
    public List<Action<PortiaBuilder>> Events { get; } = [];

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
        Authorizers.Add(new RequestAuthorizerRegistration<TRequest, TAuthorizer>(stage));

    void IPortiaComponentRegistration.AddPermissionAuthorizer<TRequest, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TAuthorizer>() =>
        Authorizers.Add(new RequestPermissionAuthorizerRegistration<TRequest, TAuthorizer>(stage));

    void IPortiaComponentRegistration.AddRequestGuard<TRequest, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TGuard>() =>
        Guards.Add(new RequestGuardRegistration<TRequest, TGuard>());

    void IPortiaComponentRegistration.AddRequest(RequestTransportRegistration registration) => Requests.Add(registration);

    void IPortiaComponentRegistration.AddEvent<TEvent>(int version, string name) =>
        Events.Add(builder => builder.AddGeneratedEvent<TEvent>(version, name));
}
