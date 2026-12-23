using System.Security.Claims;
using Microsoft.Extensions.Configuration;

namespace Cntryl.Portia;

public sealed class ProcessorScopeAuthorizer : IRequestAuthorizer<GetProcessorStatus>
{
    public const string AdministratorRole = "platform-operators";

    public static IConfiguration Configuration() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["PORTIA_SYSTEM_ADMIN_ROLE"] = AdministratorRole })
        .Build();

    public ValueTask<Result> AuthorizeAsync(IRequestContext<GetProcessorStatus> context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(context.Actor.HasClaim("scope", context.Request.Tenant ?? "global")
            ? Result.Success : Result.Failure(RequestError.Forbidden("The requested scope is not authorized.")));
    }

    public static ClaimsPrincipal Actor(string scope = "global") => new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.NameIdentifier, "agent"), new Claim("scope", scope),
        new Claim(ClaimTypes.Role, "agent")
    ], "test"));

    public static ClaimsPrincipal AdministratorActor(string scope = "global")
    {
        var actor = Actor(scope);
        ((ClaimsIdentity)actor.Identity!).AddClaim(new Claim(ClaimTypes.Role, AdministratorRole));
        return actor;
    }
}
