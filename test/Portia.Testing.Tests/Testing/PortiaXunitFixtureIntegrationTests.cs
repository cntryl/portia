using System.Diagnostics;
using Cntryl.Cassie.Connection;
using Cntryl.Portia.Testing.FixtureApp;

namespace Cntryl.Portia;

/// <summary>Exercises provider provisioning and recovery against real containers.</summary>
[Trait("Category", "DurabilityIntegration")]
public sealed class PortiaXunitFixtureIntegrationTests
{
    /// <summary>A test host receives the setting for the broker it opts into.</summary>
    [Fact]
    public async Task ShouldBootProgramGivenTestEndpoints()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new PortiaXunitFixture(1, TimeSpan.FromMinutes(2));
        await using var fitz = new FitzTestFixture();
        var startsBeforeTest = fitz.Starts;

        // Act
        await using var test = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
        var host = await test.StartHostAsync<Program>("api", ct: ct);
        var settings = host.Services.GetRequiredService<TestAppSettings>();
        await test.DisposeAsync();

        // Assert
        Assert.Equal(0, startsBeforeTest);
        Assert.Null(settings.CassieConnectionString);
        Assert.Equal(test.Settings["Fitz:Endpoint"], settings.FitzEndpoint);
        Assert.Equal(1, fitz.Starts);
    }

    /// <summary>Persistent test services retain data through a controlled restart at stable endpoints.</summary>
    [Fact]
    public async Task ShouldRetainDataGivenPersistentServiceRestart()
    {
        // Arrange
        await using var fixture = new PortiaXunitFixture();
        await using var cassie = new CassieTestFixture();
        await using var fitz = new FitzTestFixture();
        await using var test = await fixture.CreateTestAsync(async (resources, ct) =>
        {
            await cassie.AddServerAsync(resources, persistent: true, ct);
            await fitz.AddBrokerAsync(resources, ct);
        }, TestContext.Current.CancellationToken);
        var server = test.GetResource<CassieTestServer>();
        var broker = test.GetResource<FitzTestBroker>();
        var cassieEndpoint = server.ConnectionString;
        var fitzEndpoint = broker.Endpoint;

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
        await server.RestartAsync(TestContext.Current.CancellationToken);
        await broker.RestartAsync(TestContext.Current.CancellationToken);
        // A forced stop can still recover after the storage lease expires. Accept both Docker stop outcomes.
        var brokerExit = await DockerAsync(TestContext.Current.CancellationToken, "events", "--since", "5m", "--until", "0s",
            "--filter", "type=container", "--filter", "event=die", "--filter", "label=cntryl.portia.fixture=" + fitz.InstanceId,
            "--format", "{{.Actor.Attributes.exitCode}}");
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
        var afterReturn = await Record.ExceptionAsync(() => server.RestartAsync(TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.Equal(1L, count);
        var exitCode = brokerExit.Trim();
        Assert.True(exitCode is "0" or "137", $"Unexpected Docker exit code '{exitCode}'.");
        Assert.Equal(new byte[] { 7 }, value switch { KvFound found => found.Value.ToArray(), _ => [] });
        _ = Assert.IsType<ObjectDisposedException>(afterReturn);
    }

    /// <summary>A provider startup failure destroys containers that started earlier.</summary>
    [Fact]
    public async Task ShouldCleanUpContainersGivenPartialProviderStartup()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new PortiaXunitFixture();
        await using var cassie = new CassieTestFixture();
        // Deliberately track latest: a Cassie regression must fail this test.
        var cassieImage = Environment.GetEnvironmentVariable("CASSIE_TEST_IMAGE") is { Length: > 0 } image
            ? image
            : "ghcr.io/cntryl/cassie:latest";
        await using var fitz = new FitzTestFixture(1, TimeSpan.FromSeconds(8), cassieImage);

        // Act
        var error = await Record.ExceptionAsync(() => fixture.CreateTestAsync(async (resources, token) =>
        {
            await cassie.AddServerAsync(resources, ct: token);
            await fitz.AddBrokerAsync(resources, token);
        }, ct).AsTask());

        // Assert
        Assert.NotNull(error);
        Assert.Equal(1, cassie.Starts);
        Assert.True(string.IsNullOrWhiteSpace(await ContainersAsync(cassie.InstanceId, ct)));
        Assert.True(string.IsNullOrWhiteSpace(await ContainersAsync(fitz.InstanceId, ct)));
    }

    /// <summary>Concurrent starts use the first broker's image even if the tag moves.</summary>
    [Fact]
    public async Task ShouldPinImageGivenConcurrentBrokerStarts()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var image = Environment.GetEnvironmentVariable("FITZ_TEST_IMAGE") is { Length: > 0 } configured
            ? configured
            : "ghcr.io/cntryl/fitz:latest";
        await using var fitz = new FitzTestFixture(2, TimeSpan.FromMinutes(2), image);
        await using var first = new TestResources();
        await using var second = new TestResources();

        // Act
        await Task.WhenAll(fitz.AddBrokerAsync(first, ct).AsTask(), fitz.AddBrokerAsync(second, ct).AsTask());
        var containers = (await ContainersAsync(fitz.InstanceId, ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var inspection = await DockerAsync(ct, ["inspect", "--format", "{{.Config.Image}} {{.Image}}", .. containers]);

        // Assert
        var images = inspection.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, images.Length);
        Assert.Equal(2, fitz.Starts);

        if (image.EndsWith(":latest", StringComparison.Ordinal))
        {
            var firstImage = Assert.Single(images, entry => entry.StartsWith(image + " ", StringComparison.Ordinal));
            var id = firstImage[(image.Length + 1)..];
            Assert.StartsWith("sha256:", id, StringComparison.Ordinal);
            Assert.Contains($"{id} {id}", images);
        }
        else
        {
            Assert.All(images, entry => Assert.StartsWith(image + " ", entry, StringComparison.Ordinal));
        }
    }

    /// <summary>Two overlapping environments isolate a fixed global Fitz KV route.</summary>
    [Fact]
    public async Task ShouldIsolateGlobalDataGivenConcurrentTests()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new PortiaXunitFixture(2, TimeSpan.FromMinutes(2));
        await using var fitz = new FitzTestFixture();
        await using var first = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
        await using var second = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
        await using var firstClient = new FitzClient(new ClientConfig(first.GetResource<FitzTestBroker>().Endpoint));
        await firstClient.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(15)), ct);
        await using (var write = await firstClient.Kv.BeginAsync("kv://global/test/probe", ct: ct))
        {
            await write.PutAsync(new byte[] { 1 }, new byte[] { 7 }, ct);
            await write.CommitAsync(KvDurability.Sync, ct);
        }

        await using var secondClient = new FitzClient(new ClientConfig(second.GetResource<FitzTestBroker>().Endpoint));
        await secondClient.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(15)), ct);
        await using var read = await secondClient.Kv.BeginAsync("kv://global/test/probe", ct: ct);

        // Act
        var value = await read.GetAsync(new byte[] { 1 }, ct);

        // Assert
        Assert.Equal(KvNotFound.Instance, value);
        Assert.NotEqual(first.GetResource<FitzTestBroker>().Endpoint, second.GetResource<FitzTestBroker>().Endpoint);
        Assert.Equal(2, fitz.Starts);
    }

    /// <summary>The application fixture supplies one ready connection and isolates a fixed KV route.</summary>
    [Fact]
    public async Task ShouldIsolateDataGivenConcurrentFitzApplications()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        const string route = "kv://global/test/applications";
        await using var fitz = new FitzTestFixture(2, TimeSpan.FromMinutes(2));
        await using var first = await fitz.CreateApplicationAsync(_ => { }, ct);
        await using var second = await fitz.CreateApplicationAsync(_ => { }, ct);
        var firstClient = first.Services.GetRequiredService<IFitzClientAccessor>().Client;
        var firstKv = firstClient.Kv;
        await using (var write = await firstKv.BeginAsync(route, ct: ct))
        {
            await write.PutAsync(new byte[] { 1 }, new byte[] { 7 }, ct);
            await write.CommitAsync(KvDurability.Sync, ct);
        }

        // Act
        KvGetResult secondValue;

        await using (var read = await second.Services.GetRequiredService<IFitzClientAccessor>().Client.Kv.BeginAsync(route, ct: ct))
            secondValue = await read.GetAsync(new byte[] { 1 }, ct);

        await first.DisposeAsync();
        await second.DisposeAsync();

        // Assert
        Assert.Equal(ConnectionState.Closed, firstClient.State);
        Assert.Equal(KvNotFound.Instance, secondValue);
        Assert.Equal(2, fitz.Starts);
        Assert.True(string.IsNullOrWhiteSpace(await ContainersAsync(fitz.InstanceId, ct)));
    }

    /// <summary>A failed application composition releases its ready broker and concurrency slot.</summary>
    [Fact]
    public async Task ShouldReleaseBrokerGivenFitzApplicationCompositionFailure()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fitz = new FitzTestFixture(1, TimeSpan.FromSeconds(30));
        var failure = new InvalidOperationException("Feature registration failed.");

        // Act
        var error = await Record.ExceptionAsync(() => fitz.CreateApplicationAsync(_ => throw failure, ct).AsTask());
        var containers = await ContainersAsync(fitz.InstanceId, ct);
        await using var recovered = await fitz.CreateApplicationAsync(_ => { }, ct);

        // Assert
        Assert.Same(failure, error);
        Assert.True(string.IsNullOrWhiteSpace(containers), $"Fixture-owned containers remain: {containers}");
        Assert.Equal(ConnectionState.Authenticated, recovered.Services.GetRequiredService<IFitzClientAccessor>().Client.State);
        Assert.Equal(2, fitz.Starts);
    }

    static Task<string> ContainersAsync(string fixtureId, CancellationToken ct) =>
        DockerAsync(ct, "ps", "-aq", "--filter", "label=cntryl.portia.fixture=" + fixtureId);

    static async Task<string> DockerAsync(CancellationToken ct, params string[] arguments)
    {
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };

        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start docker.");
        var output = await process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);

        if (process.ExitCode != 0)
            throw new InvalidOperationException(await process.StandardError.ReadToEndAsync(ct));

        return output;
    }

}
