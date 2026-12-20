using Acme.Accounts.Core.Features.Accounts.Authorization;
using Acme.Accounts.Core.Features.Accounts.Execution;
using Acme.Accounts.Core.Features.Accounts.Handlers;
using Acme.Accounts.Core.Features.Accounts.Projectors;

namespace Acme.Accounts.Core.Features.Accounts;

/// <summary>One explicit feature composition shared by API, worker, and application tests.</summary>
public static class AccountsPortiaExtensions
{
    /// <summary>The stream area shared by the account aggregate and balance projector.</summary>
    public const string StreamArea = "ledger";

    /// <summary>The deployed Accounts balance model version.</summary>
    public const long BalanceVersion = 1;

    /// <summary>The stable workload and checkpoint identity for the balance projector.</summary>
    public static ProjectorIdentity BalanceProjection { get; } = new("AccountProjector", EventStreamPattern.ForTenant(StreamArea));

    /// <summary>Registers the Accounts feature, its authorization and the tenant directory.</summary>
    /// <param name="builder">The shared Portia application composition.</param>
    /// <param name="tenant">The tenant the application serves.</param>
    /// <param name="configuration">Application settings, including the account operations switch.</param>
    /// <returns>The same builder for further host composition.</returns>
    public static PortiaBuilder AddAccountsFeature(this PortiaBuilder builder, TenantId tenant, IConfiguration configuration)
    {
        var services = builder.Services;
        services.TryAddSingleton<IActorTenantResolver>(_ => new ClaimTenantResolver("tenant_id"));
        services.TryAddSingleton<IAccountAccess, ClaimAccountAccess>();
        services.TryAddSingleton<IAccountOperations>(_ => new ConfiguredAccountOperations(configuration));
        services.TryAddSingleton<ITenantDirectory>(_ => new FixedTenantDirectory(tenant));

        return builder.AddEventStreamSource<AccountOpened>(EventStreamPattern.ForTenant(StreamArea))
            .RequireRequestActors()
            .AddRequestActorPolicy<IAccountRequest>(RequestActorPolicy.Authenticated)
            .AddRequestAuthorizer<TenantRequestAuthorizer>()
            .AddRequestFeature(static feature => feature
                .AddRequestHandler<OpenAccountHandler>()
                .AddRequestHandler<GetAccountHandler>()
                .AddRequestAuthorizer<AccountRequestAuthorizer>());
    }

    /// <summary>Registers the balance directory when the host supplies its read port.</summary>
    public static PortiaBuilder AddAccountBalanceDirectory(this PortiaBuilder builder) =>
        builder.AddRequestActorPolicy<ListAccountBalances>(RequestActorPolicy.Authenticated)
            .AddRequestFeature(static feature => feature
                .AddRequestHandler<ListAccountBalancesHandler>()
                .AddRequestGuard<ListAccountBalancesGuard>()
                .AddRequestAuthorizer<AccountBalanceDirectoryAuthorizer>());

    /// <summary>Registers the provider-neutral balance projector.</summary>
    public static PortiaBuilder AddAccountProjection(this PortiaBuilder builder, ProjectorIdentity identity) =>
        builder.AddProjector<AccountProjector, IAccountProjectionRepository>(identity,
            configure: options => options.Processing = new ProjectionRunOptions
            {
                MaxBatchSize = IAccountProjectionRepository.MaxBatchSize
            });
}
