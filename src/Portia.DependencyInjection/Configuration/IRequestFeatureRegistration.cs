namespace Cntryl.Portia;

/// <summary>Selects the components registered together for one request feature.</summary>
public interface IRequestFeatureRegistration
{
    /// <summary>Selects a generated request handler.</summary>
    IRequestFeatureRegistration AddRequestHandler<THandler>() where THandler : class;

    /// <summary>Selects a generated authorizer at its authorization stage.</summary>
    IRequestFeatureRegistration AddRequestAuthorizer<TAuthorizer>(AuthorizationStage stage = AuthorizationStage.ResourceAccess)
        where TAuthorizer : class;

    /// <summary>Selects a generated pipeline behavior. Lower orders execute outermost.</summary>
    IRequestFeatureRegistration AddRequestPipelineBehavior<TBehavior>(int order = 0) where TBehavior : class;

    /// <summary>Selects a generated request guard.</summary>
    IRequestFeatureRegistration AddRequestGuard<TGuard>() where TGuard : class;
}
