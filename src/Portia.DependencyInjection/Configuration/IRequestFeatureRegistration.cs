using System.Diagnostics.CodeAnalysis;

namespace Cntryl.Portia;

/// <summary>Selects the components registered together for one request feature.</summary>
public interface IRequestFeatureRegistration
{
    /// <summary>Selects a generated request handler.</summary>
    IRequestFeatureRegistration AddRequestHandler<THandler>() where THandler : class;

    /// <summary>Selects a generated authorizer in application registration order.</summary>
    IRequestFeatureRegistration AddRequestAuthorizer<TAuthorizer>()
        where TAuthorizer : class;

    /// <summary>Selects named permissions and a scoped resolver in application registration order.</summary>
    IRequestFeatureRegistration AddScopedPermissionPolicy<TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TResolver>(
        RequestPermissionPolicy<TRequest> permissions
    )
        where TRequest : IRequestBase
        where TResolver : class, IRequestPermissionScopeResolver<TRequest>;

    /// <summary>Selects a generated pipeline behavior. Lower orders execute outermost.</summary>
    IRequestFeatureRegistration AddRequestPipelineBehavior<TBehavior>(int order = 0) where TBehavior : class;

    /// <summary>Selects a generated request guard.</summary>
    IRequestFeatureRegistration AddRequestGuard<TGuard>() where TGuard : class;
}
