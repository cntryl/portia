using System.Diagnostics;
using Cntryl.Cassie.Connection;
using Cntryl.Fitz;
using Cntryl.Fitz.Domains.Kv;
using Cntryl.Portia.Testing.FixtureApp;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Exercises managed whole-server isolation through the xUnit adapter.</summary>
[Trait("Category", "DurabilityIntegration")]
public sealed class PortiaXunitFixtureIntegrationTests
{
    /// <summary>Graph definitions and data do not survive returning a managed environment.</summary>
    [Fact]
    public async Task ShouldRemoveGraphGivenReturnedTest()
    {
        // Arrange
        await using var fixture = new SingleFixture();
        await fixture.InitializeAsync();
        await using var first = await fixture.CreateTestAsync(TestContext.Current.CancellationToken);
        var original = await CreateGraphAndCountAsync(first.Endpoints.CassieConnectionString, true,
            TestContext.Current.CancellationToken);

        // Act
        await first.DisposeAsync();
        await using var next = await fixture.CreateTestAsync(TestContext.Current.CancellationToken);
        var afterReturn = await CreateGraphAndCountAsync(next.Endpoints.CassieConnectionString, false,
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1L, original);
        Assert.Equal(0L, afterReturn);
    }

    /// <summary>Missing host dependencies fail setup before a test receives the environment.</summary>
    [Fact]
    public async Task ShouldRejectHostGivenMissingServiceRegistration()
    {
        // Arrange
        await using var fixture = new MissingDependencyFixture();
        await fixture.InitializeAsync();

        // Act
        var error = await Record.ExceptionAsync(() => fixture.CreateTestAsync(TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.NotNull(error);
        Assert.Contains(nameof(IMissingDependency), error.ToString(), StringComparison.Ordinal);
    }

    /// <summary>Persistent test services retain data through a controlled restart at stable endpoints.</summary>
    [Fact]
    public async Task ShouldRetainDataGivenPersistentServiceRestart()
    {
        // Arrange
        await using var fixture = new PersistentFixture();
        await fixture.InitializeAsync();
        await using var test = await fixture.CreateTestAsync(TestContext.Current.CancellationToken);
        var cassieEndpoint = test.Endpoints.CassieConnectionString;
        var fitzEndpoint = test.Endpoints.FitzEndpoint;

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

    /// <summary>A returned pair is replaced before the next test can observe it.</summary>
    [Fact]
    public async Task ShouldReplaceServicesGivenReturnedTest()
    {
        // Arrange
        await using var fixture = new SingleFixture();
        await fixture.InitializeAsync();
        await using var first = await fixture.CreateTestAsync(TestContext.Current.CancellationToken);

        await using (var source = new CassieDataSource(first.Endpoints.CassieConnectionString))
        await using (var connection = await source.OpenConnectionAsync(TestContext.Current.CancellationToken))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "CREATE TABLE fixture_reuse (id BIGINT PRIMARY KEY)";
            _ = await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            command.CommandText = "INSERT INTO fixture_reuse (id) VALUES (1)";
            _ = await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        await using (var client = new FitzClient(new ClientConfig(first.Endpoints.FitzEndpoint)))
        {
            await client.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(15)), TestContext.Current.CancellationToken);
            await using var write = await client.Kv.BeginAsync("kv://global/test/reuse", ct: TestContext.Current.CancellationToken);
            await write.PutAsync(new byte[] { 1 }, new byte[] { 7 }, TestContext.Current.CancellationToken);
            await write.CommitAsync(KvDurability.Sync, TestContext.Current.CancellationToken);
        }

        // Act
        await first.DisposeAsync();
        await using var next = await fixture.CreateTestAsync(TestContext.Current.CancellationToken);
        await using var nextSource = new CassieDataSource(next.Endpoints.CassieConnectionString);
        await using var nextConnection = await nextSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var nextCommand = nextConnection.CreateCommand();
        nextCommand.CommandText = "CREATE TABLE fixture_reuse (id BIGINT PRIMARY KEY)";
        _ = await nextCommand.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        nextCommand.CommandText = "SELECT COUNT(*) FROM fixture_reuse";
        var count = await nextCommand.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        await using var nextClient = new FitzClient(new ClientConfig(next.Endpoints.FitzEndpoint));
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
        await using var first = await fixture.CreateTestAsync(TestContext.Current.CancellationToken);
        await using var second = await fixture.CreateTestAsync(TestContext.Current.CancellationToken);
        await using var cassie = new CassieDataSource(first.Endpoints.CassieConnectionString);
        await using var connection = await cassie.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1";
        var value = await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        command.CommandText = "CREATE TABLE fixture_probe (id BIGINT PRIMARY KEY)";
        _ = await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        command.CommandText = "INSERT INTO fixture_probe (id) VALUES (1)";
        _ = await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await using var fitz = new FitzClient(new ClientConfig(first.Endpoints.FitzEndpoint));
        await fitz.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(15)), TestContext.Current.CancellationToken);
        await using (var write = await fitz.Kv.BeginAsync("kv://global/test/probe", ct: TestContext.Current.CancellationToken))
        {
            await write.PutAsync(new byte[] { 1 }, new byte[] { 7 }, TestContext.Current.CancellationToken);
            await write.CommitAsync(KvDurability.Sync, TestContext.Current.CancellationToken);
        }

        await using var otherCassie = new CassieDataSource(second.Endpoints.CassieConnectionString);
        await using var otherConnection = await otherCassie.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var otherCommand = otherConnection.CreateCommand();
        otherCommand.CommandText = "CREATE TABLE fixture_probe (id BIGINT PRIMARY KEY)";
        _ = await otherCommand.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        otherCommand.CommandText = "SELECT COUNT(*) FROM fixture_probe";
        var otherCount = await otherCommand.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        await using var otherFitz = new FitzClient(new ClientConfig(second.Endpoints.FitzEndpoint));
        await otherFitz.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(15)), TestContext.Current.CancellationToken);
        await using var read = await otherFitz.Kv.BeginAsync("kv://global/test/probe", ct: TestContext.Current.CancellationToken);
        var otherValue = await read.GetAsync(new byte[] { 1 }, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture));
        Assert.NotEqual(first.Endpoints.CassieConnectionString, second.Endpoints.CassieConnectionString);
        Assert.NotEqual(first.Endpoints.FitzEndpoint, second.Endpoints.FitzEndpoint);
        Assert.Equal(0L, Convert.ToInt64(otherCount, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(KvNotFound.Instance, otherValue);
    }

    /// <summary>The application's real entry point runs against the test's own endpoints.</summary>
    [Fact]
    public async Task ShouldBootProgramGivenTestEndpoints()
    {
        // Arrange
        await using var fixture = new SingleFixture();
        await fixture.InitializeAsync();

        // Act
        await using var test = await fixture.CreateTestAsync(TestContext.Current.CancellationToken);
        var settings = test.Services.GetRequiredService<TestAppSettings>();

        // Assert
        Assert.Equal(test.Endpoints.CassieConnectionString, settings.CassieConnectionString);
        Assert.Equal(test.Endpoints.FitzEndpoint.ToString(), settings.FitzEndpoint);
    }

    /// <summary>A worker-only program starts its hosted services and stops them when the test ends.</summary>
    [Fact]
    public async Task ShouldStopWorkerGivenDisposedTest()
    {
        // Arrange
        await using var fixture = new WorkerFixture();
        await fixture.InitializeAsync();
        await using var test = await fixture.CreateTestAsync(TestContext.Current.CancellationToken);
        var state = test.Services.GetRequiredService<Cntryl.Portia.Testing.FixtureWorker.WorkerState>();
        await state.Started.Task.WaitAsync(TestContext.Current.CancellationToken);

        // Act
        await test.DisposeAsync();

        // Assert
        Assert.Equal(test.Endpoints.CassieConnectionString, state.CassieConnectionString);
        Assert.True(state.Stopped.Task.IsCompletedSuccessfully);
    }

    /// <summary>An application that stops on its own during a test fails the test's disposal, after its services are released.</summary>
    [Fact]
    public async Task ShouldReportApplicationExitGivenCrashAfterStart()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new WorkerFixture("TestWorker:FailAfterStart=true");
        await fixture.InitializeAsync();
        var test = await fixture.CreateTestAsync(ct);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = test.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopped
            .Register(() => stopped.TrySetResult());
        Cntryl.Portia.Testing.FixtureWorker.FailureTrigger.Fail.TrySetResult();
        await stopped.Task.WaitAsync(ct);

        // Act
        var error = await Record.ExceptionAsync(() => test.DisposeAsync().AsTask());

        // Assert
        var exit = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("stopped before the test ended", exit.Message, StringComparison.Ordinal);
    }

    /// <summary>An application that builds its host only after startup timed out is never started.</summary>
    [Fact]
    public async Task ShouldNotStartApplicationGivenBuildAfterStartupTimeout()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new WorkerFixture("TestWorker:BuildDelaySeconds=15", TimeSpan.FromSeconds(10));
        await fixture.InitializeAsync();

        // Act
        var startup = await Record.ExceptionAsync(() => fixture.CreateTestAsync(ct).AsTask());
        var exit = await Record.ExceptionAsync(() => Cntryl.Portia.Testing.FixtureWorker.DelayedBuild.Exited.Task.WaitAsync(TimeSpan.FromSeconds(30), ct));

        // Assert
        Assert.NotNull(startup);
        Assert.Null(exit);
        Assert.Equal(0, Cntryl.Portia.Testing.FixtureWorker.DelayedBuild.Starts);
    }

    /// <summary>Fixture service overrides replace the application's own registrations.</summary>
    [Fact]
    public async Task ShouldOverrideServiceGivenConfigureHost()
    {
        // Arrange
        await using var fixture = new OverridingFixture();
        await fixture.InitializeAsync();

        // Act
        await using var test = await fixture.CreateTestAsync(TestContext.Current.CancellationToken);
        var time = test.Services.GetRequiredService<TimeProvider>();

        // Assert
        Assert.Same(OverridingFixture.Time, time);
    }

    /// <summary>Application logs appear in the xUnit output of the test that booted it.</summary>
    [Fact]
    public async Task ShouldWriteApplicationLogsGivenTestOutput()
    {
        // Arrange
        await using var fixture = new SingleFixture();
        await fixture.InitializeAsync();

        // Act
        await using var test = await fixture.CreateTestAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Contains(Program.StartedMessage, TestContext.Current.TestOutputHelper!.Output, StringComparison.Ordinal);
    }

    /// <summary>Naming a type from the running test assembly fails clearly instead of re-running the tests' own entry point.</summary>
    [Fact]
    public async Task ShouldRejectProgramGivenTestAssemblyType()
    {
        // Arrange
        await using var fixture = new TestAssemblyFixture();

        // Act
        var error = await Record.ExceptionAsync(() => fixture.InitializeAsync().AsTask());

        // Assert
        var rejection = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("test assembly", rejection.Message, StringComparison.Ordinal);
    }

    sealed class TestAssemblyFixture : PortiaXunitFixture<PortiaXunitFixtureIntegrationTests>
    {
        protected override int Capacity => 1;

        protected override IReadOnlyDictionary<string, string> GetSettings(ManagedTestEndpoints endpoints) =>
            new Dictionary<string, string>(StringComparer.Ordinal);
    }

    class AppFixture : PortiaXunitFixture<Cntryl.Portia.Testing.FixtureApp.Program>
    {
        protected override int Capacity => 1;

        protected override IReadOnlyDictionary<string, string> GetSettings(ManagedTestEndpoints endpoints) =>
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["ConnectionStrings:Cassie"] = endpoints.CassieConnectionString,
                ["Fitz:Endpoint"] = endpoints.FitzEndpoint.ToString()
            };
    }

    sealed class SampleFixture : AppFixture
    {
        protected override int Capacity => 2;
    }

    sealed class FailingFixture : AppFixture
    {
        protected override TimeSpan Timeout => TimeSpan.FromSeconds(5);

        protected override string FitzImage => CassieImage;
    }

    sealed class SingleFixture : AppFixture;

    sealed class PersistentFixture : AppFixture
    {
        protected override bool PersistentCassie => true;
    }

    sealed class MissingDependencyFixture : AppFixture
    {
        protected override IReadOnlyDictionary<string, string> GetSettings(ManagedTestEndpoints endpoints) =>
            new Dictionary<string, string>(base.GetSettings(endpoints), StringComparer.Ordinal)
            {
                ["TestApp:RequireMissingDependency"] = "true"
            };
    }

    sealed class OverridingFixture : AppFixture
    {
        internal static readonly TimeProvider Time = new FixedTime();

        protected override void ConfigureHost(IHostBuilder builder) =>
            builder.ConfigureServices(services => services.AddSingleton(Time));
    }

    sealed class FixedTime : TimeProvider;

    sealed class WorkerFixture(string? setting = null, TimeSpan? timeout = null)
        : PortiaXunitFixture<Cntryl.Portia.Testing.FixtureWorker.Program>
    {
        protected override int Capacity => 1;

        protected override TimeSpan Timeout => timeout ?? base.Timeout;

        protected override IReadOnlyDictionary<string, string> GetSettings(ManagedTestEndpoints endpoints)
        {
            var settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["ConnectionStrings:Cassie"] = endpoints.CassieConnectionString };

            if (setting?.Split('=') is [var key, var value])
                settings[key] = value;

            return settings;
        }
    }

    static async Task<long> CreateGraphAndCountAsync(string connectionString, bool seed, CancellationToken ct)
    {
        await using var source = new CassieDataSource(connectionString);
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        string[] definitions =
        [
            "CREATE TABLE graph_people (id BIGINT PRIMARY KEY, name TEXT NOT NULL)",
            "CREATE TABLE graph_links (id BIGINT PRIMARY KEY, source_id BIGINT NOT NULL, target_id BIGINT NOT NULL)",
            "CREATE PROPERTY GRAPH fixture_graph VERTEX TABLES (graph_people AS person KEY (id) LABEL person PROPERTIES (id, name)) " +
            "EDGE TABLES (graph_links AS link KEY (id) SOURCE KEY (source_id) REFERENCES person (id) " +
            "DESTINATION KEY (target_id) REFERENCES person (id) LABEL knows PROPERTIES (id))"
        ];

        foreach (var definition in definitions)
        {
            command.CommandText = definition;
            _ = await command.ExecuteNonQueryAsync(ct);
        }

        if (seed)
        {
            command.CommandText = "INSERT INTO graph_people (id, name) VALUES (1, 'a'), (2, 'b')";
            _ = await command.ExecuteNonQueryAsync(ct);
            command.CommandText = "INSERT INTO graph_links (id, source_id, target_id) VALUES (1, 1, 2)";
            _ = await command.ExecuteNonQueryAsync(ct);
        }

        command.CommandText = "SELECT COUNT(*) FROM GRAPH_TABLE (fixture_graph MATCH (a IS person) -[IS knows]-> (b IS person) " +
                              "COLUMNS (a.id AS source_id, b.id AS target_id)) AS g";
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
    }
}
