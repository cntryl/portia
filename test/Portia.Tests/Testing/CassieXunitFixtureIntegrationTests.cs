using Cntryl.Cassie;
using Cntryl.Cassie.Connection;
using Cntryl.Portia.Testing.Xunit;

namespace Cntryl.Portia;

/// <summary>Exercises per-test Cassie databases through the xUnit adapter.</summary>
[Trait("Category", "DurabilityIntegration")]
public sealed class CassieXunitFixtureIntegrationTests(CassieXunitFixtureIntegrationTests.ShopDatabase cassie)
    : IClassFixture<CassieXunitFixtureIntegrationTests.ShopDatabase>
{
    /// <summary>Rows written in one test database are not visible in another.</summary>
    [Fact]
    public async Task ShouldIsolateRowsGivenTwoDatabases()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var first = await cassie.CreateDatabaseAsync(ct);
        await using var second = await cassie.CreateDatabaseAsync(ct);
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
        await using var database = await cassie.CreateDatabaseAsync(ct);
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
        var database = await cassie.CreateDatabaseAsync(ct);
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
        await using var fixture = new MissingDependencyDatabase();
        await fixture.InitializeAsync();

        // Act
        var error = await Record.ExceptionAsync(() => fixture.CreateDatabaseAsync(TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.NotNull(error);
        Assert.Contains(nameof(IMissingDependency), error.ToString(), StringComparison.Ordinal);
    }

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

    /// <summary>A database fixture with one application schema.</summary>
    public sealed class ShopDatabase : CassieXunitFixture
    {
        /// <inheritdoc />
        protected override void ConfigureServices(IServiceCollection services, string connectionString) =>
            services.AddPortia()
                .AddCassie(connectionString)
                .AddCassieSchema("orders", async (scope, ct) =>
                {
                    await using var connection = await scope.GetRequiredService<CassieDataSource>().OpenConnectionAsync(ct);
                    await using var command = connection.CreateCommand();
                    command.CommandText = "CREATE TABLE orders (id TEXT PRIMARY KEY)";
                    _ = await command.ExecuteNonQueryAsync(ct);
                });
    }

    sealed class MissingDependencyDatabase : CassieXunitFixture
    {
        protected override void ConfigureServices(IServiceCollection services, string connectionString) =>
            services.AddSingleton<RequiresMissingDependency>();
    }

    interface IMissingDependency;

    sealed class RequiresMissingDependency(IMissingDependency dependency)
    {
        public IMissingDependency Dependency { get; } = dependency;
    }
}
