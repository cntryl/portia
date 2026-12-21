using Acme.Accounts.Core.Features.Accounts.Execution;
using Acme.Accounts.Core.Features.Transactions;
using Acme.Accounts.Core.Features.Transactions.Ports;
using Acme.Accounts.Host.Bootstrap;
using Acme.Accounts.Host.Persistence;

namespace Acme.Accounts.Host;

/// <summary>Application setup shared by the API, MCP, and worker hosts.</summary>
public static class AccountsApplication
{
    /// <summary>Registers shared services, account feature composition, and the Fitz client.</summary>
    /// <param name="services">Host services.</param>
    /// <param name="configuration">Application configuration.</param>
    /// <param name="environment">Host environment.</param>
    /// <returns>The configured Portia builder.</returns>
    public static PortiaBuilder AddAccountsApplication(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        var configured = configuration["Accounts:Tenant"];

        if (string.IsNullOrWhiteSpace(configured))
        {
            if (!environment.IsDevelopment())
            {
                throw new InvalidOperationException(
                    "Configuration value 'Accounts:Tenant' is required outside Development.");
            }

            configured = "demo";
        }

        var tenant = new TenantId(configured);
        var application = services.AddPortia().AddAccountsFeature(tenant, configuration).AddTransactionsFeature();
        services.Configure<PortiaStartupOptions>(configuration.GetSection("Portia:Startup"));
        var probes = services.AddPortiaProbes();

        _ = configuration["Accounts:ProjectionProvider"] switch
        {
            null or "Fitz" => application.AddAccountsFitzStorage(configuration),
            "Postgres" => application.AddAccountsPostgresStorage(configuration.GetConnectionString("AccountsProjection")
                ?? throw new InvalidOperationException("Configuration value 'ConnectionStrings:AccountsProjection' is required."),
                generation: configuration["Accounts:ProjectionGeneration"],
                shareBalanceReads: configuration.GetValue<bool>("Accounts:ShareBalanceReads")),
            "Cassie" when configuration["Accounts:ProjectionGeneration"] is not null =>
                throw new InvalidOperationException("Cassie uses the repository's declared version. Clear 'Accounts:ProjectionGeneration'."),
            "Cassie" => application.AddAccountsCassieStorage(configuration.GetConnectionString("Cassie")
                ?? throw new InvalidOperationException("Configuration value 'ConnectionStrings:Cassie' is required."),
                tenant, shareBalanceReads: configuration.GetValue<bool>("Accounts:ShareBalanceReads"),
                readOnly: configuration.GetValue<bool>("Accounts:CassieReadOnly")),
            var provider => throw new InvalidOperationException($"Unsupported Accounts projection provider '{provider}'.")
        };

        if (configuration.GetValue<bool>("Accounts:UsePostingPeriodHint"))
            services.TryAddScoped<IPostingPeriodHint>(static scope => scope.GetRequiredService<AccountProjectionReader>());

        if (application.HasAccountBalanceDirectory())
            _ = application.AddAccountBalanceDirectory();

        if (configuration["Accounts:BootstrapAccountId"] is { } bootstrapAccountId)
        {
            var accountId = Uuid.Parse(bootstrapAccountId, null);
            services.TryAddScoped(provider => new StartupAccountReadiness(provider.GetRequiredService<IDomainEventReader>(),
                provider.GetRequiredService<AccountProjectionReader>(), tenant, accountId));
            _ = probes.AddReadinessCheck<StartupAccountReadiness>("reference-account");

            services.TryAddScoped(provider => new OpenStartupAccount(provider.GetRequiredService<IRequestBus>(),
                provider.GetRequiredService<WorkloadContext>(), accountId));
            _ = application.AddBootstrap<OpenStartupAccount>($"accounts.open/{accountId}", WorkloadScope.PerTenant);
        }

        var checkpoints = configuration["Accounts:ReconciliationCheckpointRoute"] ?? "kv://portia/accounts/reconciliation";
        return application.AddFitz(configuration.GetSection("Fitz"),
            fitz => fitz.DisableRequestWorkers().UseKvCheckpoints(checkpoints, KvDurability.Sync));
    }
}
