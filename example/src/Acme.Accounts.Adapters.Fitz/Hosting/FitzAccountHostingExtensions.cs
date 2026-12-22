using Acme.Accounts.Adapters.Fitz.Features.Accounts.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Acme.Accounts.Adapters.Fitz.Hosting;

/// <summary>Supplies the Fitz adapters for the Accounts projection ports.</summary>
public static class FitzAccountHostingExtensions
{
    /// <summary>Registers the scoped Fitz repository under the Accounts projection ports it serves.</summary>
    public static PortiaBuilder AddFitzAccountRepositories(this PortiaBuilder builder, string route)
    {
        builder.Services.TryAddScoped(provider => new FitzAccountRepository(
            provider.GetRequiredService<IFitzClientAccessor>().Client.Kv, route));
        return builder.ExposeProjectionStore<FitzAccountRepository>(
            typeof(IAccountProjectionRepository), typeof(IAccountProjectionView));
    }
}
