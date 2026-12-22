using Microsoft.AspNetCore.Authentication;

namespace Acme.Accounts.Support.Host.Authentication;

/// <summary>Registers the example's development authentication for HTTP entry points.</summary>
public static class AccountsAuthentication
{
    /// <summary>Enables demo authentication in Development and registers authorization services.</summary>
    public static IServiceCollection AddAccountsAuthentication(this IServiceCollection services, IHostEnvironment environment)
    {
        var useDemoAuthentication = environment.IsDevelopment();
        var authentication = services.AddAuthentication(options =>
        {
            if (useDemoAuthentication)
                options.DefaultScheme = AccountDemoAuthenticationHandler.SchemeName;
        });

        if (useDemoAuthentication)
        {
            authentication.AddScheme<AuthenticationSchemeOptions, AccountDemoAuthenticationHandler>(
                AccountDemoAuthenticationHandler.SchemeName, _ => { });
        }

        return services.AddAuthorization();
    }
}
