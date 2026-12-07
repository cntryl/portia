using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Portia.Accounts.Core.Features.Accounts.Handlers;

namespace Portia.Accounts.Integration.Tests;

/// <summary>Exercises host composition without starting any provider.</summary>
public sealed class AccountCompositionTests
{
    static readonly TenantId Tenant = new("tenant-a");

    /// <summary>API and Worker register their intended workloads without opening providers.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShouldExposeExpectedWorkloadsGivenAccountHostComposition(bool worker)
    {
        // Arrange
        var builder = ComposeHost(worker);

        // Act
        using var host = builder.Build();

        // Assert
        var registered = host.Services.GetRequiredService<IServiceProviderIsService>();
        Assert.True(registered.IsService(typeof(IAccountReadRepository)));
        string[] expectedWorkloads = worker ? [AccountsPortiaExtensions.ProjectorName] : [];
        Assert.Equal(expectedWorkloads, host.Services.GetServices<WorkloadRegistration>().Select(workload => workload.Name));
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
    public void ShouldRegisterNoProjectionOrSchemaInitializerGivenReadOnlyHost()
    {
        // Arrange
        var services = new ServiceCollection();
        var portia = services.AddPortia();
        var baseline = services.Count;

        // Act
        _ = portia.AddAccountsPostgresStorage("Host=localhost;Database=accounts", projectBalances: false);

        // Assert
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IAccountReadRepository));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(ProjectorRegistration));
        Assert.DoesNotContain(services.Skip(baseline), descriptor => descriptor.ServiceType == typeof(IHostedService));
    }

    /// <summary>Each deployment binds its Accounts projection to one storage adapter.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ShouldRejectCompositionGivenTwoProjectionProviders(bool postgresFirst, bool projectBalances)
    {
        // Arrange
        const string connection = "Host=localhost;Database=accounts";
        var configuration = new ConfigurationBuilder().Build();
        var builder = new ServiceCollection().AddPortia().AddAccountsFeature(Tenant, configuration);

        if (postgresFirst)
            _ = builder.AddAccountsPostgresStorage(connection, projectBalances);
        else
            _ = builder.AddAccountsFitzStorage(configuration, projectBalances);

        var registrations = builder.Services.Count;

        // Act
        var exception = Record.Exception(() => postgresFirst
            ? builder.AddAccountsFitzStorage(configuration, projectBalances)
            : builder.AddAccountsPostgresStorage(connection, projectBalances));

        // Assert
        var error = Assert.IsType<InvalidOperationException>(exception);
        Assert.Contains(AccountsPortiaExtensions.ProjectorName, error.Message, StringComparison.Ordinal);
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
            services.AddAccountsApplication(configuration, environment, projectBalances: false));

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
        var exception = Record.Exception(() => services.AddAccountsApplication(configuration, environment, projectBalances: false));

        // Assert
        var failure = Assert.IsType<InvalidOperationException>(exception);
        Assert.Contains("Accounts:ProjectionGeneration", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>A Cassie reader refuses a mismatched realm before reaching the configured database.</summary>
    [Fact]
    public async Task ShouldRejectTenantGivenDifferentCassieRealm()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(new InMemoryEventStore());
        _ = services.AddPortia().AddAccountsCassieStorage("Host=127.0.0.1;Port=1;Database=accounts", Tenant,
            projectBalances: false);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var accounts = scope.ServiceProvider.GetRequiredService<IAccountReadRepository>();
        var ct = TestContext.Current.CancellationToken;

        // Act
        var error = await Record.ExceptionAsync(async () =>
            await accounts.ReadWithFreshnessAsync(new TenantId("tenant-b"), Uuid.CreateVersion4(), ct));

        // Assert
        Assert.Equal("tenant", Assert.IsType<ArgumentException>(error).ParamName);
    }

    /// <summary>The local demo tenant remains convenient in Development.</summary>
    [Fact]
    public void ShouldServeDemoTenantGivenNoConfiguredTenantWhenEnvironmentIsDevelopment()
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
        _ = services.AddAccountsApplication(configuration, environment, projectBalances: false);
        using var provider = services.BuildServiceProvider();
        var serves = provider.GetRequiredService<IAccountTenantScope>().Serves(new TenantId("demo"));

        // Assert
        Assert.True(serves);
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
        var portia = builder.Services.AddAccountsApplication(builder.Configuration, builder.Environment, worker);

        if (worker)
            _ = portia.AddWorkers();


        return builder;
    }

    sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "Portia.Accounts.Core.Tests";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
