using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Portia.Accounts.Integration.Tests;

/// <summary>Exercises host composition without starting any provider.</summary>
public sealed class AccountCompositionTests
{
    static readonly TenantId Tenant = new("tenant-a");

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

    sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "Portia.Accounts.Core.Tests";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
