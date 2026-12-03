using Cntryl.Cassie;
using Cntryl.Cassie.Connection;

[assembly: AssemblyFixture(typeof(PortiaXunitFixture))]

namespace Cntryl.Portia;

/// <summary>Exercises per-test Cassie databases through the xUnit adapter.</summary>
[Trait("Category", "DurabilityIntegration")]
public sealed class CassieXunitFixtureIntegrationTests(PortiaXunitFixture cassie)
{
    /// <summary>Rows written in one test database are not visible in another.</summary>
    [Fact]
    public async Task ShouldIsolateRowsGivenTwoDatabases()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var first = await cassie.CreateDatabaseAsync(ConfigureSchema, ct: ct);
        await using var second = await cassie.CreateDatabaseAsync(ConfigureSchema, ct: ct);
        await ExecuteAsync(first.ConnectionString, "INSERT INTO orders (id) VALUES ('a')", ct);

        // Act
        var count = await CountAsync(second.ConnectionString, "SELECT COUNT(*) FROM orders", ct);

        // Assert
        Assert.Equal(0L, count);
    }

    /// <summary>A new database already has the application's registered schema.</summary>
    [Fact]
    public async Task ShouldInitializeRegisteredSchemaGivenNewDatabase()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await cassie.CreateDatabaseAsync(ConfigureSchema, ct: ct);
        var source = database.Services.GetRequiredService<CassieDataSource>();

        // Act
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO orders (id) VALUES ('a')";
        var inserted = await command.ExecuteNonQueryAsync(ct);

        // Assert
        Assert.Equal(1, inserted);
    }

    /// <summary>Disposing a test database drops it, including its graphs.</summary>
    [Fact]
    public async Task ShouldDropDatabaseGivenDisposedDatabase()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var database = await cassie.CreateDatabaseAsync(ConfigureSchema, ct: ct);
        var name = new CassieConnectionStringBuilder(database.ConnectionString).Database;
        await ExecuteAsync(database.ConnectionString, "CREATE TABLE people (id TEXT PRIMARY KEY)", ct);
        await ExecuteAsync(database.ConnectionString, "CREATE TABLE links (id TEXT PRIMARY KEY, source_id TEXT, target_id TEXT)", ct);
        await ExecuteAsync(database.ConnectionString,
            "CREATE PROPERTY GRAPH people_graph VERTEX TABLES (people AS person KEY (id) LABEL person PROPERTIES (id)) " +
            "EDGE TABLES (links AS link KEY (id) SOURCE KEY (source_id) REFERENCES person (id) " +
            "DESTINATION KEY (target_id) REFERENCES person (id) LABEL knows PROPERTIES (id))", ct);

        // Act
        await database.DisposeAsync();

        // Assert
        var admin = new CassieConnectionStringBuilder(database.ConnectionString) { Database = "postgres" }.ConnectionString;
        Assert.Equal(0L, await CountAsync(admin, $"SELECT COUNT(*) FROM pg_database WHERE datname = '{name}'", ct));
    }

    /// <summary>Missing registrations fail database creation instead of failing later inside the test.</summary>
    [Fact]
    public async Task ShouldRejectServicesGivenMissingRegistration()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;

        // Act
        var error = await Record.ExceptionAsync(() => cassie.CreateDatabaseAsync(builder => builder.Services.AddSingleton<RequiresMissingDependency>(), ct: ct).AsTask());

        // Assert
        Assert.NotNull(error);
        Assert.Contains(nameof(IMissingDependency), error.ToString(), StringComparison.Ordinal);
    }

    /// <summary>A cleanup error is observable when the attached catalog becomes unavailable.</summary>
    [Fact]
    public async Task ShouldReportUncertainDropGivenUnavailableCatalog()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var serverOwner = new PortiaXunitFixture();
        await using var server = await serverOwner.CreateTestAsync(
            new PortiaTestOptions { UseFitz = false, Cassie = PortiaTestCassie.DedicatedMemory }, ct);
        await using var attached = new PortiaXunitFixture(1, TimeSpan.FromSeconds(10),
            attachedCassie: server.Endpoints.CassieConnectionString);
        var database = await attached.CreateDatabaseAsync(ConfigureSchema, ct: ct);
        var name = new CassieConnectionStringBuilder(database.ConnectionString).Database;
        await server.DisposeAsync();

        // Act
        var error = await Record.ExceptionAsync(() => database.DisposeAsync().AsTask());

        // Assert
        Assert.Equal(0, attached.CassieStarts);
        Assert.Contains(name!, Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
        Assert.Contains("did not confirm cleanup", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Schema setup receives cancellation and releases its database before setup returns.</summary>
    [Fact]
    public async Task ShouldDropDatabaseGivenCanceledSchemaInitialization()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var opened = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var creation = cassie.CreateDatabaseAsync(builder => builder.AddCassieSchema("cancel", async (services, token) =>
        {
            var source = services.GetRequiredService<CassieDataSource>();
            await using var connection = await source.OpenConnectionAsync(token);
            opened.TrySetResult(connection.ConnectionString);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }), ct: cancellation.Token).AsTask();
        var connectionString = await opened.Task.WaitAsync(ct);
        var admin = new CassieConnectionStringBuilder(connectionString);
        var name = admin.Database;
        admin.Database = "postgres";

        // Act
        await cancellation.CancelAsync();
        var error = await Record.ExceptionAsync(() => creation);

        // Assert
        _ = Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Equal(0L, await CountAsync(admin.ConnectionString, $"SELECT COUNT(*) FROM pg_database WHERE datname = '{name}'", ct));
    }

    /// <summary>Uses scoped repository services and keeps the server policy by default.</summary>
    [Fact]
    public async Task ShouldUseConfiguredPolicyGivenDatabaseOptions()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var first = await cassie.CreateDatabaseAsync(
            builder => builder.Services.AddScoped<RepositoryScope>(), ct: ct);
        await using var replayable = await cassie.CreateDatabaseAsync(
            builder => builder.Services.AddScoped<RepositoryScope>(), CassieProjectionWritePolicy.Replayable, ct);

        // Act
        var policy = first.Services.GetRequiredService<CassieProjectionDatabase>().WritePolicy;
        var explicitPolicy = replayable.Services.GetRequiredService<CassieProjectionDatabase>().WritePolicy;

        // Assert
        Assert.Equal(CassieProjectionWritePolicy.CassieDefault, policy);
        Assert.Equal(CassieProjectionWritePolicy.Replayable, explicitPolicy);
        Assert.NotSame(first.Services.GetRequiredService<RepositoryScope>(), replayable.Services.GetRequiredService<RepositoryScope>());
    }

    sealed class RepositoryScope;

    static async Task ExecuteAsync(string connectionString, string sql, CancellationToken ct)
    {
        await using var source = new CassieDataSource(connectionString);
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        _ = await command.ExecuteNonQueryAsync(ct);
    }

    static async Task<long> CountAsync(string connectionString, string sql, CancellationToken ct)
    {
        await using var source = new CassieDataSource(connectionString);
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    static void ConfigureSchema(PortiaBuilder builder) =>
        builder.AddCassieSchema("orders", async (scope, ct) =>
        {
            await using var connection = await scope.GetRequiredService<CassieDataSource>().OpenConnectionAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE orders (id TEXT PRIMARY KEY)";
            _ = await command.ExecuteNonQueryAsync(ct);
        });

    interface IMissingDependency;

    sealed class RequiresMissingDependency(IMissingDependency dependency)
    {
        public IMissingDependency Dependency { get; } = dependency;
    }
}
