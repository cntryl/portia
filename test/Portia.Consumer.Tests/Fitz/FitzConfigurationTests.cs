using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia.Consumer;

/// <summary>
///     Verifies what <c>AddFitz(configuration)</c> refuses. Every value here arrives from appsettings or
///     the environment, so a typo is the normal case rather than the exceptional one — and each of these
///     would otherwise surface much later as a connection that never succeeds, a startup that hangs for
///     an unintended length of time, or a fleet whose members never find each other.
/// </summary>
public sealed class FitzConfigurationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("127.0.0.1:4090")]
    [InlineData("http://127.0.0.1:4090/")]
    [InlineData("https://127.0.0.1:4090/")]
    [InlineData("/relative/ws")]
    public void ShouldRejectEndpointGivenNonAbsoluteWebSocketUri(string? endpoint)
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        var error = Record.Exception(() =>
            services.AddPortia().AddFitz(Configuration(("Endpoint", endpoint))));

        // Assert
        var invalid = Assert.IsType<ArgumentException>(error);
        Assert.Contains("absolute ws:// or wss:// URI", invalid.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ws://127.0.0.1:4090/ws")]
    [InlineData("wss://broker.example/ws")]
    public void ShouldAcceptEndpointGivenEitherWebSocketScheme(string endpoint)
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        _ = services.AddPortia().AddFitz(Configuration(("Endpoint", endpoint)));

        // Assert
        Assert.Contains(services, item => item.ServiceType.Name == "FitzApplicationConnection");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("two words")]
    [InlineData("has/slash")]
    [InlineData("star*")]
    public void ShouldRejectApplicationNameGivenNonRouteSegment(string name)
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        var error = Record.Exception(() => services.AddPortia().AddFitz(
            Configuration(("Endpoint", "ws://127.0.0.1:4090/ws"), ("ApplicationName", name))));

        // Assert
        var invalid = Assert.IsType<ArgumentException>(error);
        Assert.Contains("exact route segment", invalid.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldUseFleetMembershipSelectorGivenApplicationName()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        _ = services.AddPortia().AddFitz(
            Configuration(("Endpoint", "ws://127.0.0.1:4090/ws"), ("ApplicationName", "orders")));

        // Assert
        Assert.Contains(services, item => item.ServiceType.Name == "FitzApplicationConnection");
    }

    [Theory]
    [InlineData(null, 1000)]
    [InlineData("00:00:00.100", 100)]
    public void ShouldUseReconciliationIntervalGivenNamedApplication(string? interval, int expectedMilliseconds)
    {
        // Arrange
        var services = new ServiceCollection();
        var configuration = Configuration(("Endpoint", "ws://127.0.0.1:4090/ws"),
            ("ApplicationName", "orders"), ("ReconciliationInterval", interval));

        // Act
        var error = Record.Exception(() => services.AddPortia().AddFitz(configuration, fitz =>
            fitz.UseFleet(new FleetRunOptions
            {
                MembershipSelector = "lease://orders/portia-members/*",
                ReconciliationInterval = TimeSpan.FromMilliseconds(expectedMilliseconds)
            })));

        // Assert
        Assert.Null(error);
    }

    [Theory]
    [InlineData("orders", "00:00:00")]
    [InlineData("orders", "-00:00:01")]
    [InlineData("orders", "50.00:00:00")]
    [InlineData("orders", "invalid")]
    [InlineData(null, "00:00:00.100")]
    public void ShouldRejectInvalidReconciliationIntervalGivenConfiguration(string? name, string interval)
    {
        // Arrange
        var services = new ServiceCollection();
        var configuration = Configuration(("Endpoint", "ws://127.0.0.1:4090/ws"),
            ("ApplicationName", name), ("ReconciliationInterval", interval));

        // Act
        var error = Record.Exception(() => services.AddPortia().AddFitz(configuration));

        // Assert
        Assert.Contains("Fitz:ReconciliationInterval", Assert.IsType<ArgumentException>(error).Message, StringComparison.Ordinal);
        Assert.DoesNotContain(services, item => item.ServiceType.Name == "FitzApplicationConnection");
    }

    [Theory]
    [InlineData(null, 256)]
    [InlineData("1", 1)]
    [InlineData("4", 4)]
    [InlineData("65536", 65536)]
    public void ShouldUseConfiguredFleetSizeGivenNamedApplication(string? count, int expected)
    {
        // Arrange
        var services = new ServiceCollection();
        var configuration = Configuration(("Endpoint", "ws://127.0.0.1:4090/ws"),
            ("ApplicationName", "orders"), ("ShardCount", count));

        // Act
        var error = Record.Exception(() => services.AddPortia().AddFitz(configuration, fitz =>
            fitz.UseFleet(new FleetRunOptions { MembershipSelector = "lease://orders/portia-members/*", ShardCount = expected })));

        // Assert
        Assert.Null(error);
    }

    [Theory]
    [InlineData("orders", "0")]
    [InlineData("orders", "65537")]
    [InlineData("orders", "invalid")]
    [InlineData("orders", "")]
    [InlineData(null, "4")]
    public void ShouldRejectInvalidFleetSizeGivenConfiguration(string? name, string count)
    {
        // Arrange
        var services = new ServiceCollection();
        var configuration = Configuration(("Endpoint", "ws://127.0.0.1:4090/ws"),
            ("ApplicationName", name), ("ShardCount", count));

        // Act
        var error = Record.Exception(() => services.AddPortia().AddFitz(configuration));

        // Assert
        Assert.Contains("Fitz:ShardCount", Assert.IsType<ArgumentException>(error).Message, StringComparison.Ordinal);
        Assert.DoesNotContain(services, item => item.ServiceType.Name == "FitzApplicationConnection");
    }

    [Fact]
    public void ShouldRejectSecondConnectionGivenDifferentSettings()
    {
        // Arrange
        var services = new ServiceCollection();
        var portia = services.AddPortia();

        // Act
        _ = portia.AddFitz(Configuration(("Endpoint", "ws://127.0.0.1:4090/ws")));

        // Assert
        var error = Assert.Throws<InvalidOperationException>(() =>
            portia.AddFitz(Configuration(("Endpoint", "ws://127.0.0.1:4091/ws"))));

        Assert.Contains("conflicting Fitz connections", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldComposeOntoOneConnectionGivenRepeatedSameConfiguration()
    {
        // Arrange
        var services = new ServiceCollection();
        var portia = services.AddPortia();
        _ = portia.AddFitz(Configuration(("Endpoint", "ws://127.0.0.1:4090/ws")));
        var count = services.Count(item => item.ServiceType.Name == "FitzApplicationConnection");

        // Act
        _ = portia.AddFitz(Configuration(("Endpoint", "ws://127.0.0.1:4090/ws")));

        // Assert
        Assert.Equal(count, services.Count(item => item.ServiceType.Name == "FitzApplicationConnection"));
    }

    [Fact]
    public void ShouldRejectSecondOwnerGivenOwnedConnectionAndCallerSuppliedClient()
    {
        // Arrange
        var services = new ServiceCollection();
        var portia = services.AddPortia();

        // Act
        _ = portia.AddFitz(Configuration(("Endpoint", "ws://127.0.0.1:4090/ws")));

        // Assert
        var error = Assert.Throws<InvalidOperationException>(() =>
            portia.AddFitz(new FitzClient(new ClientConfig(new Uri("ws://127.0.0.1:4090/ws"))), _ => { }));

        Assert.Contains("conflicting Fitz connections", error.Message, StringComparison.Ordinal);
    }

    static IConfiguration Configuration(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(item => item.Key, item => item.Value))
            .Build();
}
