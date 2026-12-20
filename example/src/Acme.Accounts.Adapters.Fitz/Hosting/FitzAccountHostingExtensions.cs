using Acme.Accounts.Adapters.Fitz.Features.Accounts.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Acme.Accounts.Adapters.Fitz.Hosting;

/// <summary>Supplies the Fitz adapters for the Accounts projection ports.</summary>
public static class FitzAccountHostingExtensions
{
    /// <summary>Registers the scoped Fitz repository.</summary>
    public static IServiceCollection AddFitzAccountRepositories(
        this IServiceCollection services,
        string route,
        ProjectorIdentity projection
    )
    {
        services.TryAddScoped(provider => new FitzAccountRepository(
            provider.GetRequiredService<IFitzClientAccessor>().Client.Kv, route, projection));
        return services;
    }
}
