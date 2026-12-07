namespace Cntryl.Portia;

/// <summary>Declares application permissions and resolves the scopes at which Portia enforces them.</summary>
/// <typeparam name="TRequest">The concrete request or request family authorized.</typeparam>
public interface IRequestPermissionAuthorizer<TRequest>
    where TRequest : IRequestBase
{
    /// <summary>Gets the permission declarations selected for this request type.</summary>
    static abstract RequestPermissionPolicy<TRequest> Permissions { get; }

    /// <summary>Resolves the scope for the request.</summary>
    /// <param name="context">The request and the actor whose access is checked.</param>
    /// <param name="scopeKind">The fixed kind to resolve, or null to read the scope from the requested record.</param>
    /// <param name="ct">A token that cancels authorization.</param>
    /// <returns>The resolved kind and identity, or the reason resolution failed.</returns>
    /// <remarks>When record existence is sensitive, scope record lookups to records the actor is authorized to discover.</remarks>
    ValueTask<Result<RequestPermissionScope>> ResolveScopeAsync(
        IRequestContext<TRequest> context,
        string? scopeKind,
        CancellationToken ct
    );
}
