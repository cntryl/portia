namespace Cntryl.Portia;

/// <summary>Checks application permissions whose declarations can be exported without activating the authorizer.</summary>
/// <typeparam name="TRequest">The concrete request or request family authorized.</typeparam>
public interface IRequestPermissionAuthorizer<TRequest>
    where TRequest : IRequestBase
{
    /// <summary>Gets the permission declarations selected for this request type.</summary>
    static abstract RequestPermissionPolicy<TRequest> Permissions { get; }

    /// <summary>Evaluates the declared permissions using the request's actor and application-owned resource scope.</summary>
    /// <param name="context">The request and the actor whose access is checked.</param>
    /// <param name="permissions">The declared checks selected for this request instance.</param>
    /// <param name="ct">A token that cancels authorization.</param>
    /// <returns>The application authorization outcome.</returns>
    ValueTask<Result> AuthorizeAsync(
        IRequestContext<TRequest> context,
        IReadOnlyList<RequestPermissionCheck> permissions,
        CancellationToken ct
    );
}
