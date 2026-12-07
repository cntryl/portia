using System.Security.Claims;

namespace Cntryl.Portia;

/// <summary>Evaluates the application's named permissions at resolved resource scopes.</summary>
public interface IScopedPermissionEvaluator
{
    /// <summary>Decides whether the actor holds the declared permission at the specified scope.</summary>
    /// <param name="actor">The caller whose access is checked.</param>
    /// <param name="permission">The permission name selected from the request policy.</param>
    /// <param name="scope">The application-resolved scope validated against the request policy.</param>
    /// <param name="ct">A token that cancels authorization.</param>
    /// <returns>The application authorization outcome.</returns>
    ValueTask<Result> EvaluateAsync(
        ClaimsPrincipal actor,
        string permission,
        RequestPermissionScope scope,
        CancellationToken ct
    );
}
