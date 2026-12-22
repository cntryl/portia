using System.Security.Claims;
using System.Text.Encodings.Web;
using Acme.Accounts.Core.Features.Accounts.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Acme.Accounts.Support.Host.Authentication;

/// <summary>Development-only header authentication for the self-contained sample.</summary>
sealed class AccountDemoAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "AccountsDemo";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("X-Demo-Tenant", out var tenant))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        if (!Request.Headers.TryGetValue("X-Demo-Account", out var accountId))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        if (tenant.Count != 1 || string.IsNullOrWhiteSpace(tenant[0]))
        {
            return Task.FromResult(AuthenticateResult.Fail("X-Demo-Tenant must contain one tenant ID."));
        }

        if (accountId.Count != 1 || string.IsNullOrWhiteSpace(accountId[0]))
        {
            return Task.FromResult(AuthenticateResult.Fail("X-Demo-Account must contain one account ID."));
        }

        var identity = new ClaimsIdentity(
            [new Claim("tenant_id", tenant[0]!),
                new Claim("account_id", accountId[0]!),
                new Claim("sub", "accounts-demo-user", ClaimValueTypes.String, "https://accounts.example.test")],
            SchemeName);

        if (Request.Headers.TryGetValue("X-Demo-Balance-Directory", out var directory) &&
            directory.Count == 1 && directory[0] == "true")
        {
            identity.AddClaim(new Claim(ClaimTypes.Role, AccountBalanceDirectoryAuthorizer.Role));
        }

        var principal = new ClaimsPrincipal(identity);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
    }
}
