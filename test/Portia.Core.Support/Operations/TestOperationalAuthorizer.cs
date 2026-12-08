using System.Security.Claims;
using Microsoft.Extensions.Configuration;

namespace Cntryl.Portia;

public sealed class TestOperationalAuthorizer : IOperationalAuthorizer
{
    public const string AdministratorRole = "platform-operators";

    public static IConfiguration Configuration() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["PORTIA_SYSTEM_ADMIN_ROLE"] = AdministratorRole })
        .Build();

    public ValueTask<bool> AuthorizeAsync(
        ClaimsPrincipal actor,
        OperationalScope scope,
        OperationalAccess permission,
        CancellationToken ct = default
    )
    {
        ct.ThrowIfCancellationRequested();
        var allowed = actor.HasClaim("scope", scope.Tenant ?? "global")
                      && (permission != OperationalAccess.Approve || actor.IsInRole("operator"));
        return ValueTask.FromResult(allowed);
    }

    public static ClaimsPrincipal Actor(bool approval = false, string scope = "global") => new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.NameIdentifier, approval ? "operator" : "agent"), new Claim("scope", scope),
        new Claim(ClaimTypes.Role, approval ? "operator" : "agent")
    ], "test"));

    public static ClaimsPrincipal AdministratorActor(bool approval = false, string scope = "global")
    {
        var actor = Actor(approval, scope);
        ((ClaimsIdentity)actor.Identity!).AddClaim(new Claim(ClaimTypes.Role, AdministratorRole));
        return actor;
    }
}
