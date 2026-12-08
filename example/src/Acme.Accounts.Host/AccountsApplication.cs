using Acme.Accounts.Core.Features.Transactions;
using Acme.Accounts.Core.Features.Accounts.Execution;
using Acme.Accounts.Host.Bootstrap;
using Acme.Accounts.Host.Persistence;

namespace Acme.Accounts.Host;

/// <summary>Central application setup reused by the API and worker hosts.</summary>
public static class AccountsApplication
{
    /// <summary>Registers shared services, account feature composition, and the Fitz client.</summary>
    /// <param name="services">Host services.</param>
    /// <param name="configuration">Application configuration.</param>
    /// <param name="environment">Host environment.</param>
    /// <param name="projectBalances">Whether this host writes the balance projection.</param>
    /// <returns>The configured Portia builder.</returns>
    public static PortiaBuilder AddAccountsApplication(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment,
        bool projectBalances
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
            null or "Fitz" => application.AddAccountsFitzStorage(configuration, projectBalances),
            "Postgres" => application.AddAccountsPostgresStorage(configuration.GetConnectionString("AccountsProjection")
                ?? throw new InvalidOperationException("Configuration value 'ConnectionStrings:AccountsProjection' is required."),
                projectBalances, configuration["Accounts:ProjectionGeneration"], configuration.GetValue<bool>("Accounts:ShareBalanceReads")),
            "Cassie" when configuration["Accounts:ProjectionGeneration"] is not null =>
                throw new InvalidOperationException("Cassie uses the repository's declared version. Clear 'Accounts:ProjectionGeneration'."),
            "Cassie" => application.AddAccountsCassieStorage(configuration.GetConnectionString("Cassie")
                ?? throw new InvalidOperationException("Configuration value 'ConnectionStrings:Cassie' is required."),
                tenant, projectBalances, configuration.GetValue<bool>("Accounts:ShareBalanceReads")),
            var provider => throw new InvalidOperationException($"Unsupported Accounts projection provider '{provider}'.")
        };

        if (configuration["Accounts:BootstrapAccountId"] is { } bootstrapAccountId)
        {
            var accountId = Uuid.Parse(bootstrapAccountId, null);
            services.TryAddScoped(provider => new StartupAccountReadiness(provider.GetRequiredService<IDomainEventReader>(),
                provider.GetRequiredService<AccountProjectionReader>(), tenant, accountId));
            _ = probes.AddReadinessCheck<StartupAccountReadiness>("reference-account");

            if (projectBalances)
            {
                services.TryAddScoped(provider => new OpenStartupAccount(provider.GetRequiredService<IRequestBus>(),
                    provider.GetRequiredService<WorkloadContext>(), accountId));
                _ = application.AddBootstrap<OpenStartupAccount>($"accounts.open/{accountId}", WorkloadScope.PerTenant);
            }
        }

        return application.AddFitz(configuration.GetSection("Fitz"), fitz => fitz.DisableRequestWorkers());
    }
}
