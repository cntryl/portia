using System.Diagnostics;
using Cntryl.Cassie.Connection;
using Cntryl.Fitz;
using Cntryl.Fitz.Domains.Kv;
using Cntryl.Portia.Testing.Xunit;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Exercises managed whole-server isolation through the xUnit adapter.</summary>
[Trait("Category", "DurabilityIntegration")]
public sealed class PortiaXunitFixtureIntegrationTests
{
    /// <summary>A returned pair is replaced before the next test can observe it.</summary>
    [Fact]
    public async Task ShouldReplaceServicesGivenReturnedTest()
    {
        // Arrange
        await using var fixture = new SingleFixture();
        await fixture.InitializeAsync();
        await using var first = await fixture.CreateTestAsync("first", TestContext.Current.CancellationToken);

        await using (var source = new CassieDataSource(first.Endpoints[ManagedTestEndpoints.Cassie]))
        await using (var connection = await source.OpenConnectionAsync(TestContext.Current.CancellationToken))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "CREATE TABLE fixture_reuse (id BIGINT PRIMARY KEY)";
            _ = await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            command.CommandText = "INSERT INTO fixture_reuse (id) VALUES (1)";
            _ = await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        await using (var client = new FitzClient(new ClientConfig(new Uri(first.Endpoints[ManagedTestEndpoints.Fitz]))))
        {
            await client.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(15)), TestContext.Current.CancellationToken);
            await using var write = await client.Kv.BeginAsync("kv://global/test/reuse", ct: TestContext.Current.CancellationToken);
            await write.PutAsync(new byte[] { 1 }, new byte[] { 7 }, TestContext.Current.CancellationToken);
            await write.CommitAsync(KvDurability.Sync, TestContext.Current.CancellationToken);
        }

        // Act
        await first.DisposeAsync();
        await using var next = await fixture.CreateTestAsync("next", TestContext.Current.CancellationToken);
        await using var nextSource = new CassieDataSource(next.Endpoints[ManagedTestEndpoints.Cassie]);
        await using var nextConnection = await nextSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var nextCommand = nextConnection.CreateCommand();
        nextCommand.CommandText = "CREATE TABLE fixture_reuse (id BIGINT PRIMARY KEY)";
        _ = await nextCommand.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        nextCommand.CommandText = "SELECT COUNT(*) FROM fixture_reuse";
        var count = await nextCommand.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        await using var nextClient = new FitzClient(new ClientConfig(new Uri(next.Endpoints[ManagedTestEndpoints.Fitz])));
        await nextClient.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(15)), TestContext.Current.CancellationToken);
        await using var read = await nextClient.Kv.BeginAsync("kv://global/test/reuse", ct: TestContext.Current.CancellationToken);
        var value = await read.GetAsync(new byte[] { 1 }, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(0L, Convert.ToInt64(count, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(KvNotFound.Instance, value);
    }

    /// <summary>Initialization failure destroys containers even when xUnit will not call DisposeAsync.</summary>
    [Fact]
    public async Task ShouldCleanUpContainersGivenInitializationFailure()
    {
        // Arrange
        var fixture = new FailingFixture();

        // Act
        var error = await Record.ExceptionAsync(() => fixture.InitializeAsync().AsTask());
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("ps");
        start.ArgumentList.Add("-aq");
        start.ArgumentList.Add("--filter");
        start.ArgumentList.Add("label=cntryl.portia.fixture=" + fixture.InstanceId);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start docker.");
        var output = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(error);
        Assert.Equal(0, process.ExitCode);
        Assert.True(string.IsNullOrWhiteSpace(output), $"Fixture-owned containers remain: {output}");
    }

    /// <summary>Concurrent contexts connect to distinct ready Cassie and Fitz services.</summary>
    [Fact]
    public async Task ShouldProvisionDistinctReadyServicesGivenConcurrentTests()
    {
        // Arrange
        await using var fixture = new SampleFixture();
        await fixture.InitializeAsync();

        // Act
        await using var first = await fixture.CreateTestAsync("first", TestContext.Current.CancellationToken);
        await using var second = await fixture.CreateTestAsync("second", TestContext.Current.CancellationToken);
        await using var cassie = new CassieDataSource(first.Endpoints[ManagedTestEndpoints.Cassie]);
        await using var connection = await cassie.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1";
        var value = await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        command.CommandText = "CREATE TABLE fixture_probe (id BIGINT PRIMARY KEY)";
        _ = await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        command.CommandText = "INSERT INTO fixture_probe (id) VALUES (1)";
        _ = await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await using var fitz = new FitzClient(new ClientConfig(new Uri(first.Endpoints[ManagedTestEndpoints.Fitz])));
        await fitz.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(15)), TestContext.Current.CancellationToken);
        await using (var write = await fitz.Kv.BeginAsync("kv://global/test/probe", ct: TestContext.Current.CancellationToken))
        {
            await write.PutAsync(new byte[] { 1 }, new byte[] { 7 }, TestContext.Current.CancellationToken);
            await write.CommitAsync(KvDurability.Sync, TestContext.Current.CancellationToken);
        }

        await using var otherCassie = new CassieDataSource(second.Endpoints[ManagedTestEndpoints.Cassie]);
        await using var otherConnection = await otherCassie.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var otherCommand = otherConnection.CreateCommand();
        otherCommand.CommandText = "CREATE TABLE fixture_probe (id BIGINT PRIMARY KEY)";
        _ = await otherCommand.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        otherCommand.CommandText = "SELECT COUNT(*) FROM fixture_probe";
        var otherCount = await otherCommand.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        await using var otherFitz = new FitzClient(new ClientConfig(new Uri(second.Endpoints[ManagedTestEndpoints.Fitz])));
        await otherFitz.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(15)), TestContext.Current.CancellationToken);
        await using var read = await otherFitz.Kv.BeginAsync("kv://global/test/probe", ct: TestContext.Current.CancellationToken);
        var otherValue = await read.GetAsync(new byte[] { 1 }, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture));
        Assert.NotEqual(first.Endpoints[ManagedTestEndpoints.Cassie], second.Endpoints[ManagedTestEndpoints.Cassie]);
        Assert.NotEqual(first.Endpoints[ManagedTestEndpoints.Fitz], second.Endpoints[ManagedTestEndpoints.Fitz]);
        Assert.Equal(0L, Convert.ToInt64(otherCount, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(KvNotFound.Instance, otherValue);
    }

    sealed class SampleFixture : PortiaXunitFixture
    {
        protected override int Capacity => 2;

        protected override IHost CreateHost(ManagedTestEndpoints endpoints) => new HostBuilder().Build();
    }

    sealed class FailingFixture : PortiaXunitFixture
    {
        protected override TimeSpan Timeout => TimeSpan.FromSeconds(5);

        protected override string FitzImage => CassieImage;

        protected override IHost CreateHost(ManagedTestEndpoints endpoints) => new HostBuilder().Build();
    }

    sealed class SingleFixture : PortiaXunitFixture
    {
        protected override IHost CreateHost(ManagedTestEndpoints endpoints) => new HostBuilder().Build();
    }
}
