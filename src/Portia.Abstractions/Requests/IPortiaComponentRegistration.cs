using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;

namespace Cntryl.Portia;

/// <summary>Receives typed component metadata from Portia's source generator.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IPortiaComponentRegistration
{
    /// <summary>Contributes a unary request handler.</summary>
    void AddRequestHandler<TRequest, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>(
        Func<TRequest, string>? permission,
        string? staticPermission
    )
        where TRequest : IRequest
        where THandler : class, IRequestHandler<TRequest>;

    /// <summary>Contributes a result-bearing request handler.</summary>
    void AddRequestHandler<TRequest, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler, TResult>(
        Func<TRequest, string>? permission,
        string? staticPermission
    )
        where TRequest : IRequest<TResult>
        where THandler : class, IRequestHandler<TRequest, TResult>;

    /// <summary>Contributes a streaming request handler.</summary>
    void AddStreamHandler<TRequest, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler, TResult>(
        Func<TRequest, string>? permission,
        string? staticPermission
    )
        where TRequest : IStreamRequest<TResult>
        where THandler : class, IStreamRequestHandler<TRequest, TResult>;

    /// <summary>Contributes a request or request-family authorizer.</summary>
    void AddRequestAuthorizer<TRequest, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TAuthorizer>()
        where TRequest : IRequestBase
        where TAuthorizer : class, IRequestAuthorizer<TRequest>;

    /// <summary>Contributes a request or request-family permission authorizer.</summary>
    void AddPermissionAuthorizer<TRequest, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TAuthorizer>()
        where TRequest : IRequestBase
        where TAuthorizer : class, IRequestPermissionAuthorizer<TRequest>;

    /// <summary>Contributes a request or request-family guard.</summary>
    void AddRequestGuard<TRequest, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TGuard>()
        where TRequest : IRequestBase
        where TGuard : class, IRequestGuard<TRequest>;

    /// <summary>Contributes a typed pipeline behavior.</summary>
    void AddRequestBehavior<TRequest, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TBehavior>()
        where TRequest : IRequest
        where TBehavior : class, IRequestPipelineBehavior<TRequest>;

    /// <summary>Contributes a typed pipeline behavior.</summary>
    void AddRequestBehavior<TRequest, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TBehavior, TResult>()
        where TRequest : IRequest<TResult>
        where TBehavior : class, IRequestPipelineBehavior<TRequest, TResult>;

    /// <summary>Contributes a typed pipeline behavior.</summary>
    void AddStreamBehavior<TRequest, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TBehavior, TResult>()
        where TRequest : IStreamRequest<TResult>
        where TBehavior : class, IStreamRequestPipelineBehavior<TRequest, TResult>;

    /// <summary>Contributes request transport metadata.</summary>
    void AddRequest(RequestTransportRegistration registration);

    /// <summary>Contributes a domain event declared or used by the component assembly.</summary>
    void AddEvent<TEvent>(int version, string name) where TEvent : DomainEvent;
}
