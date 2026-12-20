namespace Cntryl.Portia;

/// <summary>Resolves the resource scope used by a composed request permission policy.</summary>
/// <typeparam name="TRequest">The request or request family whose scope is resolved.</typeparam>
public interface IRequestPermissionScopeResolver<TRequest>
    where TRequest : IRequestBase
{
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
