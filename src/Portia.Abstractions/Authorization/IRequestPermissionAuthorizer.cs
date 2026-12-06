namespace Cntryl.Portia;

/// <summary>Declares application permissions and resolves the scopes at which Portia enforces them.</summary>
/// <typeparam name="TRequest">The concrete request or request family authorized.</typeparam>
public interface IRequestPermissionAuthorizer<TRequest>
    where TRequest : IRequestBase
{
    /// <summary>Gets the permission declarations selected for this request type.</summary>
    static abstract RequestPermissionPolicy<TRequest> Permissions { get; }

    /// <summary>Resolves the resource at the declared scope kind for this request.</summary>
    /// <param name="context">The request and the actor whose access is checked.</param>
    /// <param name="scope">The scope kind declared in the request policy.</param>
    /// <param name="ct">A token that cancels authorization.</param>
    /// <returns>A non-blank scope identity or the reason resolution failed.</returns>
    ValueTask<Result<string>> ResolveScopeAsync(
        IRequestContext<TRequest> context,
        string scope,
        CancellationToken ct
    );
}
