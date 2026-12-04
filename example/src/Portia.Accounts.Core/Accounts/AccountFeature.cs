namespace Portia.Accounts;

/// <summary>One explicit feature composition shared by API, worker, and application tests.</summary>
public static class AccountFeature
{
    /// <summary>The stable workload and checkpoint identity for the balance projector.</summary>
    public const string ProjectorName = "AccountProjector";

    /// <summary>The stream area shared by the account aggregate and balance projector.</summary>
    public const string StreamArea = "accounts";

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
            .AddRequestHandler<DepositFundsHandler>()
            .AddRequestHandler<GetAccountHandler>()
            .AddRequestAuthorizer<TenantRequestAuthorizer>()
            .AddRequestAuthorizer<AccountRequestAuthorizer>()
            .AddRequestGuard<AccountTenantGuard>();
    }

    /// <summary>Binds the balance projector to the scoped adapter that owns its writes and progress.</summary>
    public static PortiaBuilder AddAccountProjection<TStore>(this PortiaBuilder builder, string? generation = null)
        where TStore : class, IAccountProjectionRepository, IProjectionStore =>
        builder.AddProjector<AccountProjector, TStore>(ProjectorName, EventStreamPattern.ForTenant(StreamArea),
            static (store, services) => new AccountProjector(store, services.GetRequiredService<IDomainEventReader>()),
            generation is null ? null : options => options.Processing = new ProjectionRunOptions { RebuildId = generation });
}

/// <summary>Account-level authorization supplied by the host's authenticated principal.</summary>
public interface IAccountAccess
{
    /// <summary>Determines whether the principal may access the account.</summary>
    bool CanAccess(ClaimsPrincipal actor, Uuid accountId);
}

/// <summary>Identifies tenants served by the account feature's configured projector.</summary>
public interface IAccountTenantScope
{
    /// <summary>Reports whether the account feature serves the tenant.</summary>
    bool Serves(TenantId tenant);
}

/// <summary>Account operational switch for new writes.</summary>
public interface IAccountOperations
{
    /// <summary>Reports whether account operations are currently available for the tenant.</summary>
    bool IsAvailable(TenantId tenant);
}

/// <summary>
///     Authorizes account access using the account grant on the authenticated principal. Tenant membership is
///     Portia's <see cref="TenantRequestAuthorizer" />'s decision, made before this runs.
/// </summary>
public sealed class ClaimAccountAccess : IAccountAccess
{
    /// <inheritdoc />
    public bool CanAccess(ClaimsPrincipal actor, Uuid accountId) =>
        RequestActor.IsSystem(actor) || actor.HasClaim("account_id", accountId.ToString());
}

sealed class ConfiguredAccountTenantScope(TenantId configuredTenant) : IAccountTenantScope
{
    public bool Serves(TenantId tenant) => tenant == configuredTenant;
}

sealed class ConfiguredAccountOperations(IConfiguration configuration) : IAccountOperations
{
    public bool IsAvailable(TenantId tenant) =>
        !bool.TryParse(configuration["Accounts:Paused"], out var paused) || !paused;
}
