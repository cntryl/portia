using System.Diagnostics;
using Cntryl.Cassie.Connection;
using Cntryl.Fitz;
using Cntryl.Fitz.Domains.Kv;
using Cntryl.Portia.Testing.FixtureApp;

namespace Cntryl.Portia;

/// <summary>Exercises provider provisioning and recovery against real containers.</summary>
[Trait("Category", "DurabilityIntegration")]
public sealed class PortiaXunitFixtureIntegrationTests
{
    /// <summary>The default starts exactly one Fitz broker at concurrency one, including disposal.</summary>
    [Fact]
    public async Task ShouldBootProgramGivenTestEndpoints()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new PortiaXunitFixture(1, TimeSpan.FromMinutes(2));
        var startsBeforeTest = (fixture.CassieStarts, fixture.FitzStarts);

        // Act
        var test = await fixture.CreateTestAsync(ct: ct);
        var host = await test.StartHostAsync<Program>("api", ct: ct);
        var settings = host.Services.GetRequiredService<TestAppSettings>();
        await test.DisposeAsync();

        // Assert
        Assert.Equal((0, 0), startsBeforeTest);
        Assert.Null(settings.CassieConnectionString);
        Assert.Equal(test.Endpoints.FitzEndpoint!.AbsoluteUri, settings.FitzEndpoint);
        Assert.Equal((0, 1), (fixture.CassieStarts, fixture.FitzStarts));
    }

    /// <summary>Persistent test services retain data through a controlled restart at stable endpoints.</summary>
    [Fact]
    public async Task ShouldRetainDataGivenPersistentServiceRestart()
    {
        // Arrange
        await using var fixture = new PortiaXunitFixture();
        await using var test = await fixture.CreateTestAsync(
            new PortiaTestOptions { Cassie = PortiaTestCassie.DedicatedPersistent }, TestContext.Current.CancellationToken);
        var cassieEndpoint = test.Endpoints.CassieConnectionString!;
        var fitzEndpoint = test.Endpoints.FitzEndpoint!;

        await using (var source = new CassieDataSource(cassieEndpoint))
        await using (var connection = await source.OpenConnectionAsync(TestContext.Current.CancellationToken))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "CREATE TABLE fixture_recovery (id BIGINT PRIMARY KEY)";
            _ = await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            command.CommandText = "INSERT INTO fixture_recovery (id) VALUES (1)";
            _ = await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        await using (var client = new FitzClient(new ClientConfig(fitzEndpoint)))
        {
            await client.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(15)), TestContext.Current.CancellationToken);
            await using var write = await client.Kv.BeginAsync("kv://global/test/recovery", ct: TestContext.Current.CancellationToken);
            await write.PutAsync(new byte[] { 1 }, new byte[] { 7 }, TestContext.Current.CancellationToken);
            await write.CommitAsync(KvDurability.Sync, TestContext.Current.CancellationToken);
        }

        // Act
        await test.RestartCassieAsync(TestContext.Current.CancellationToken);
        await test.RestartFitzAsync(TestContext.Current.CancellationToken);
        long count;

        await using (var source = new CassieDataSource(cassieEndpoint))
        await using (var connection = await source.OpenConnectionAsync(TestContext.Current.CancellationToken))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM fixture_recovery";
            count = Convert.ToInt64(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken),
                System.Globalization.CultureInfo.InvariantCulture);
        }

        KvGetResult value;
        await using (var client = new FitzClient(new ClientConfig(fitzEndpoint)))
        {
            await client.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(15)), TestContext.Current.CancellationToken);
            await using var read = await client.Kv.BeginAsync("kv://global/test/recovery", ct: TestContext.Current.CancellationToken);
            value = await read.GetAsync(new byte[] { 1 }, TestContext.Current.CancellationToken);
        }

        await test.DisposeAsync();
        var afterReturn = await Record.ExceptionAsync(() => test.RestartCassieAsync(TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.Equal(1L, count);
        Assert.Equal(new byte[] { 7 }, value switch { KvFound found => found.Value.ToArray(), _ => [] });
        _ = Assert.IsType<ObjectDisposedException>(afterReturn);
    }

    /// <summary>A provider startup failure destroys containers that started earlier.</summary>
    [Fact]
    public async Task ShouldCleanUpContainersGivenPartialProviderStartup()
    {
        // Arrange
        await using var fixture = new PortiaXunitFixture(1, TimeSpan.FromSeconds(8),
            "ghcr.io/cntryl/cassie@sha256:b1c45d2d5d24f8362281f8880f4f20756ccd66debe5117973bf5c90e0f6b8eb9");
        var options = new PortiaTestOptions { Cassie = PortiaTestCassie.DedicatedMemory };

        // Act
        var error = await Record.ExceptionAsync(() => fixture.CreateTestAsync(options, TestContext.Current.CancellationToken).AsTask());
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
        Assert.Equal(1, fixture.CassieStarts);
        Assert.Equal(0, process.ExitCode);
        Assert.True(string.IsNullOrWhiteSpace(output), $"Fixture-owned containers remain: {output}");
    }

    /// <summary>Two overlapping environments isolate a fixed global Fitz KV route.</summary>
    [Fact]
    public async Task ShouldIsolateGlobalDataGivenConcurrentTests()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new PortiaXunitFixture(2, TimeSpan.FromMinutes(2));
        await using var first = await fixture.CreateTestAsync(ct: ct);
        await using var second = await fixture.CreateTestAsync(ct: ct);
        await using var firstClient = new FitzClient(new ClientConfig(first.Endpoints.FitzEndpoint!));
        await firstClient.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(15)), ct);
        await using (var write = await firstClient.Kv.BeginAsync("kv://global/test/probe", ct: ct))
        {
            await write.PutAsync(new byte[] { 1 }, new byte[] { 7 }, ct);
            await write.CommitAsync(KvDurability.Sync, ct);
        }

        await using var secondClient = new FitzClient(new ClientConfig(second.Endpoints.FitzEndpoint!));
        await secondClient.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(15)), ct);
        await using var read = await secondClient.Kv.BeginAsync("kv://global/test/probe", ct: ct);

        // Act
        var value = await read.GetAsync(new byte[] { 1 }, ct);

        // Assert
        Assert.Equal(KvNotFound.Instance, value);
        Assert.NotEqual(first.Endpoints.FitzEndpoint, second.Endpoints.FitzEndpoint);
        Assert.Equal((0, 2), (fixture.CassieStarts, fixture.FitzStarts));
    }
}
