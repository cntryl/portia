using Acme.Accounts.Adapters.Cassie.Features.Accounts.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Acme.Accounts.Adapters.Cassie.Hosting;

/// <summary>Supplies the Cassie adapters for the Accounts projection ports.</summary>
public static class CassieAccountHostingExtensions
{
    /// <summary>Registers the scoped Cassie repository.</summary>
    public static IServiceCollection AddCassieAccountRepositories(this IServiceCollection services, CheckpointIdentity identity)
    {
        services.TryAddScoped(provider => new CassieAccountRepository(
            provider.GetRequiredService<CassieProjectionDatabase>(), identity));
        return services;
    }
}
