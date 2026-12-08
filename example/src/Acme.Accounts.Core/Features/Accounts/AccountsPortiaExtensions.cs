using Acme.Accounts.Core.Features.Accounts.Authorization;
using Acme.Accounts.Core.Features.Accounts.Execution;
using Acme.Accounts.Core.Features.Accounts.Handlers;
using Acme.Accounts.Core.Features.Accounts.Projectors;

namespace Acme.Accounts.Core.Features.Accounts;

/// <summary>One explicit feature composition shared by API, worker, and application tests.</summary>
public static class AccountsPortiaExtensions
{
    /// <summary>The stable workload and checkpoint identity for the balance projector.</summary>
    public const string ProjectorName = "AccountProjector";

    /// <summary>The stream area shared by the account aggregate and balance projector.</summary>
    public const string StreamArea = "ledger";

    /// <summary>Registers the account feature and its authorization, guards, and tenant scope.</summary>
    /// <param name="builder">The shared Portia application composition.</param>
    /// <param name="tenant">The tenant the application serves.</param>
    /// <param name="configuration">Application settings, including the account operations switch.</param>
    /// <returns>The same builder for further host composition.</returns>
    public static PortiaBuilder AddAccountsFeature(this PortiaBuilder builder, TenantId tenant, IConfiguration configuration)
    {
        var services = builder.Services;
        services.TryAddSingleton<IAccountTenantScope>(_ => new ConfiguredAccountTenantScope(tenant));
        services.TryAddSingleton<IActorTenantResolver>(_ => new ClaimTenantResolver("tenant_id"));
        services.TryAddSingleton<IAccountAccess, ClaimAccountAccess>();
        services.TryAddSingleton<IAccountOperations>(_ => new ConfiguredAccountOperations(configuration));
        services.TryAddSingleton<ITenantDirectory>(_ => new FixedTenantDirectory(tenant));

        return builder.RequireAuthorization()
            .AddRequestHandler<OpenAccountHandler>()
            .AddRequestHandler<GetAccountHandler>()
            .AddRequestAuthorizer<TenantRequestAuthorizer>(AuthorizationStage.Principal)
            .AddRequestAuthorizer<AccountRequestAuthorizer>()
            .AddRequestGuard<AccountTenantGuard>();
    }

    /// <summary>Registers the balance directory when the host supplies its read port.</summary>
    public static PortiaBuilder AddAccountBalanceDirectory(this PortiaBuilder builder) =>
        builder.AddRequestHandler<ListAccountBalancesHandler>().AddRequestAuthorizer<AccountBalanceDirectoryAuthorizer>();

    /// <summary>Registers the provider-neutral balance projector.</summary>
    public static PortiaBuilder AddAccountProjection(this PortiaBuilder builder, CheckpointIdentity identity) =>
        builder.AddProjector<AccountProjector, IAccountProjectionRepository>(identity,
            configure: options => options.Processing = new ProjectionRunOptions
            {
                MaxBatchSize = IAccountProjectionRepository.MaxBatchSize
            });
}
