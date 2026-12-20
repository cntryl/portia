using System.Collections.Generic;
using System.Linq;
using Acme.Accounts.Adapters.Postgres.Hosting;
using Acme.Accounts.Core.Features.Accounts.Handlers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Acme.Accounts.Integration.Tests;

/// <summary>Exercises host composition without starting any provider.</summary>
public sealed class AccountCompositionTests
{
    static readonly TenantId Tenant = new("tenant-a");

    /// <summary>Both host roles declare the workloads, and the worker initializes the projection schema.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShouldActivateOnlyWorkerServicesGivenSharedAccountComposition(bool worker)
    {
        // Arrange
        var builder = ComposeHost(worker);

        // Act
        using var host = builder.Build();

        // Assert
        var registered = host.Services.GetRequiredService<IServiceProviderIsService>();
        Assert.True(registered.IsService(typeof(IAccountReadRepository)));
        var workloads = host.Services.GetServices<WorkloadRegistration>().ToArray();
        Assert.Equal(2, workloads.Length);
        Assert.Contains(workloads, workload => workload.Name == AccountsPortiaExtensions.BalanceProjection.Name);
        Assert.Contains(workloads, workload => workload.Name == "ReconcilePosting" && workload.Scope == WorkloadScope.PerTenant);
        Assert.Equal(worker, builder.Services.Any(descriptor => descriptor.IsKeyedService &&
            descriptor.ServiceType.DeclaringType == typeof(PostgresAccountHostingExtensions) &&
            typeof(IStartupDependency).IsAssignableFrom(descriptor.ServiceType)));
    }

    /// <summary>An omitted repository fails at build time with the affected handler named.</summary>
    [Fact]
    public void ShouldReportHandlerAndDependencyGivenMissingAccountRepository()
    {
        // Arrange
        var builder = ComposeHost(true);
        _ = builder.Services.RemoveAll<IAccountReadRepository>();

        // Act
        var exception = Record.Exception(() => builder.Build());

        // Assert
        var failure = Assert.IsType<AggregateException>(exception);
        Assert.Contains(failure.Flatten().InnerExceptions, error =>
            error.Message.Contains(nameof(GetAccountHandler), StringComparison.Ordinal) &&
            error.Message.Contains(nameof(IAccountReadRepository), StringComparison.Ordinal));
    }

    /// <summary>Query hosts can use credentials without schema or checkpoint write privileges.</summary>
    [Fact]
    public void ShouldDeclareProjectionWithoutActivatingSchemaInitializerGivenReadOnlyHost()
    {
        // Arrange
        var services = new ServiceCollection();
        var portia = services.AddPortia();
        var baseline = services.Count;

        // Act
        _ = portia.AddAccountsPostgresStorage("Host=localhost;Database=accounts");

        // Assert
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IAccountReadRepository));
        Assert.Contains(services, descriptor => typeof(IProjector).IsAssignableFrom(descriptor.ServiceType));
        Assert.DoesNotContain(services.Skip(baseline), descriptor =>
            typeof(IStartupDependency).IsAssignableFrom(descriptor.ServiceType));
    }

    /// <summary>Each deployment binds its Accounts projection to one storage adapter.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShouldRejectCompositionGivenTwoProjectionProviders(bool postgresFirst)
    {
        // Arrange
        const string connection = "Host=localhost;Database=accounts";
        var configuration = new ConfigurationBuilder().Build();
        var builder = new ServiceCollection().AddPortia().AddAccountsFeature(Tenant, configuration);

        if (postgresFirst)
            _ = builder.AddAccountsPostgresStorage(connection);
        else
            _ = builder.AddAccountsFitzStorage(configuration);

        var registrations = builder.Services.Count;

        // Act
        var exception = Record.Exception(() => postgresFirst
            ? builder.AddAccountsFitzStorage(configuration)
            : builder.AddAccountsPostgresStorage(connection));

        // Assert
        var error = Assert.IsType<InvalidOperationException>(exception);
        Assert.Contains(AccountsPortiaExtensions.BalanceProjection.Name, error.Message, StringComparison.Ordinal);
        Assert.Equal(registrations, builder.Services.Count);
    }

    /// <summary>The copied sample must not silently configure its demo tenant in production.</summary>
    [Fact]
    public void ShouldRejectRegistrationGivenNoConfiguredTenantWhenEnvironmentIsProduction()
    {
        // Arrange
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        var environment = new TestHostEnvironment(Environments.Production);

        // Act
        var exception = Record.Exception(() =>
            services.AddAccountsApplication(configuration, environment));

        // Assert
        _ = Assert.IsType<InvalidOperationException>(exception);
    }

    /// <summary>A named cutover cannot switch the Cassie repository away from its code-declared version.</summary>
    [Fact]
    public void ShouldRejectNamedGenerationGivenCassieStorage()
    {
        // Arrange
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Accounts:ProjectionProvider"] = "Cassie",
            ["Accounts:ProjectionGeneration"] = "candidate",
            ["ConnectionStrings:Cassie"] = "Host=localhost;Database=accounts",
            ["Fitz:Endpoint"] = "ws://127.0.0.1:4090/ws"
        }).Build();
        var environment = new TestHostEnvironment(Environments.Development);

        // Act
        var exception = Record.Exception(() => services.AddAccountsApplication(configuration, environment));

        // Assert
        var failure = Assert.IsType<InvalidOperationException>(exception);
        Assert.Contains("Accounts:ProjectionGeneration", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>The local demo tenant remains convenient in Development.</summary>
    [Fact]
    public async Task ShouldServeDemoTenantGivenNoConfiguredTenantWhenEnvironmentIsDevelopment()
    {
        // Arrange
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Fitz:Endpoint"] = "ws://127.0.0.1:4090/ws"
            })
            .Build();
        var environment = new TestHostEnvironment(Environments.Development);

        // Act
        _ = services.AddAccountsApplication(configuration, environment);
        using var provider = services.BuildServiceProvider();
        var participation = await provider.GetRequiredService<ITenantDirectory>()
            .GetParticipationAsync(new TenantId("demo"), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(TenantParticipation.Active, participation);
    }

    static HostApplicationBuilder ComposeHost(bool worker)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = Environments.Production
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Accounts:Tenant"] = "tenant-a",
            ["Accounts:ProjectionProvider"] = "Postgres",
            ["ConnectionStrings:AccountsProjection"] = "Host=127.0.0.1;Database=accounts",
            ["Fitz:Endpoint"] = "ws://127.0.0.1:4090/ws"
        });
        builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        }));
        var portia = builder.Services.AddAccountsApplication(builder.Configuration, builder.Environment);

        if (worker)
            _ = portia.AddWorkers();


        return builder;
    }

    sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "Acme.Accounts.Core.Tests";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
