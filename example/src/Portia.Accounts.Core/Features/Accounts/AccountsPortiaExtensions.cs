using Portia.Accounts.Core.Features.Accounts.Authorization;
using Portia.Accounts.Core.Features.Accounts.Execution;
using Portia.Accounts.Core.Features.Accounts.Handlers;
using Portia.Accounts.Core.Features.Accounts.Projectors;

namespace Portia.Accounts.Core.Features.Accounts;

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
            .AddEvent<AccountOpened>()
            .AddRequestHandler<OpenAccountHandler>()
            .AddRequestHandler<GetAccountHandler>()
            .AddRequestAuthorizer<TenantRequestAuthorizer>(AuthorizationStage.Principal)
            .AddRequestAuthorizer<AccountRequestAuthorizer>()
            .AddRequestGuard<AccountTenantGuard>();
    }

    /// <summary>Identifies the balance projection and generation shared by readers and writers.</summary>
    public static CheckpointIdentity BalanceProjection(string? generation = null) =>
        new(ProjectorName, EventStreamPattern.ForTenant(StreamArea), generation);

    /// <summary>Binds the balance projector to the scoped adapter that owns its writes and progress.</summary>
    public static PortiaBuilder AddAccountProjection<TStore>(this PortiaBuilder builder, CheckpointIdentity identity)
        where TStore : class, IAccountProjectionRepository, IProjectionStore =>
        builder.AddProjector<AccountProjector, TStore>(identity.ComponentName, identity.Pattern,
            configure: options => options.Processing = new ProjectionRunOptions
            {
                RebuildId = identity.RebuildId,
                MaxBatchSize = IAccountProjectionRepository.MaxBatchSize
            });
}
