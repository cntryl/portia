using System.Security.Claims;

namespace Cntryl.Portia;

/// <summary>Evaluates the application's named permissions at resolved resource scopes.</summary>
public interface IScopedPermissionEvaluator
{
    /// <summary>Decides whether the actor holds the declared permission at the specified scope.</summary>
    /// <param name="actor">The caller whose access is checked.</param>
    /// <param name="permission">The permission name and scope kind selected from the request policy.</param>
    /// <param name="scopeId">The application-resolved identity of the scope.</param>
    /// <param name="ct">A token that cancels authorization.</param>
    /// <returns>The application authorization outcome.</returns>
    ValueTask<Result> EvaluateAsync(
        ClaimsPrincipal actor,
        RequestPermissionCheck permission,
        string scopeId,
        CancellationToken ct
    );
}
