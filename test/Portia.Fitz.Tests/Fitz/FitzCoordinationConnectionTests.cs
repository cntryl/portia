namespace Cntryl.Portia;

/// <summary>Fleet coordination uses its own connection, so lease renewals never wait behind processor traffic.</summary>
public sealed class FitzCoordinationConnectionTests
{
    static readonly Uri Endpoint = new("ws://127.0.0.1:1/ws");

    /// <summary>An unavailable broker retries startup instead of becoming a permanent configuration failure.</summary>
    [Fact]
    public async Task ShouldRetryConnectionGivenBrokerUnavailable()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().AddFitz(new ClientConfig(Endpoint));
        await using var provider = services.BuildServiceProvider();
        var connection = provider.GetRequiredService<FitzApplicationConnection>();

        // Act
        var status = await connection.ConnectAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(StartupDependencyStatus.TemporarilyUnavailable, status);
    }

    /// <summary>A closed Fitz client remains retryable rather than becoming a permanent startup result.</summary>
    [Fact]
    public async Task ShouldReportTemporaryGivenClosedOwnedClient()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().AddFitz(new ClientConfig(Endpoint));
        await using var provider = services.BuildServiceProvider();
        var connection = provider.GetRequiredService<FitzApplicationConnection>();

        // Act
        await connection.Client.DisposeAsync();
        var status = connection.Status;

        // Assert
        Assert.Equal(StartupDependencyStatus.TemporarilyUnavailable, status);
    }

    /// <summary>An owned connection opens a separate client for membership, shard leases and owner probes.</summary>
    [Fact]
    public async Task ShouldUseDedicatedCoordinationClientGivenOwnedConnection()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().AddFitz(new ClientConfig(Endpoint));
        await using var provider = services.BuildServiceProvider();

        // Act
        var connection = provider.GetRequiredService<FitzApplicationConnection>();

        // Assert
        Assert.NotSame(connection.Client, connection.Coordination);
    }

    /// <summary>A borrowed connection uses the coordination client the application supplies.</summary>
    [Fact]
    public async Task ShouldUseSuppliedCoordinationClientGivenBorrowedConnection()
    {
        // Arrange
        await using var client = new FitzClient(new ClientConfig(Endpoint));
        await using var coordination = new FitzClient(new ClientConfig(Endpoint));
        var services = new ServiceCollection();
        _ = services.AddPortia().AddFitz(client, fitz => fitz.UseCoordinationClient(coordination));
        await using var provider = services.BuildServiceProvider();

        // Act
        var connection = provider.GetRequiredService<FitzApplicationConnection>();

        // Assert
        Assert.Same(coordination, connection.Coordination);
        Assert.Same(client, connection.Client);
    }

    /// <summary>Without a supplied coordination client, a borrowed connection coordinates on the shared client.</summary>
    [Fact]
    public async Task ShouldShareBorrowedClientGivenNoCoordinationClient()
    {
        // Arrange
        await using var client = new FitzClient(new ClientConfig(Endpoint));
        var services = new ServiceCollection();
        _ = services.AddPortia().AddFitz(client);
        await using var provider = services.BuildServiceProvider();

        // Act
        var connection = provider.GetRequiredService<FitzApplicationConnection>();

        // Assert
        Assert.Same(client, connection.Coordination);
    }
}
