using Acme.Accounts.Adapters.Cassie.Features.Accounts.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Acme.Accounts.Adapters.Cassie.Hosting;

/// <summary>Supplies the Cassie adapters for the Accounts projection ports.</summary>
public static class CassieAccountHostingExtensions
{
    /// <summary>Registers the scoped Cassie repository under its projection ports and the balance directory.</summary>
    public static PortiaBuilder AddCassieAccountRepositories(this PortiaBuilder builder, CheckpointIdentity identity)
    {
        builder.Services.TryAddScoped(provider => new CassieAccountRepository(
            provider.GetRequiredService<CassieProjectionDatabase>(), identity));
        return builder.ExposeProjectionStore<CassieAccountRepository>(
            typeof(IAccountProjectionRepository), typeof(IAccountProjectionView), typeof(IAccountBalanceDirectory));
    }
}
