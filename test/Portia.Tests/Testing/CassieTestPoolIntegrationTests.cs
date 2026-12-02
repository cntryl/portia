using System.Globalization;
using Cntryl.Cassie.Connection;
using Cntryl.Portia.Cassie.Testing;

namespace Cntryl.Portia;

/// <summary>Exercises parallel isolated Cassie schemas against a real server.</summary>
[Trait("Category", "CassieIntegration")]
[Collection(FitzBrokerCollectionDefinition.Name)]
public sealed class CassieTestPoolIntegrationTests
{
    /// <summary>Each lease has its own schema and returned data is reset before reuse.</summary>
    [Fact]
    public async Task ShouldIsolateAndResetSchemasGivenConcurrentLeases()
    {
        // Arrange
        var connectionString = Environment.GetEnvironmentVariable("PORTIA_CASSIE_TEST_CONNECTION_STRING")!;
        await using var pool = await CassieTestPool.CreateAsync(connectionString, 2,
            static (source, ct) => ExecuteAsync(source, "CREATE TABLE items (id TEXT PRIMARY KEY)", ct),
            static (source, ct) => ExecuteAsync(source, "DELETE FROM items", ct), TestContext.Current.CancellationToken);
        await using var first = await pool.RentAsync(TestContext.Current.CancellationToken);
        await using var second = await pool.RentAsync(TestContext.Current.CancellationToken);
        await ExecuteAsync(first.Resource.DataSource, "INSERT INTO items (id) VALUES ('first')", TestContext.Current.CancellationToken);

        // Act
        var otherCount = await CountAsync(second.Resource.DataSource, TestContext.Current.CancellationToken);
        await first.DisposeAsync();
        await using var again = await pool.RentAsync(TestContext.Current.CancellationToken);
        var reusedCount = await CountAsync(again.Resource.DataSource, TestContext.Current.CancellationToken);

        // Assert
        Assert.NotEqual(first.Resource.Schema, second.Resource.Schema);
        Assert.Equal(0, otherCount);
        Assert.Equal(first.Resource.Schema, again.Resource.Schema);
        Assert.Equal(0, reusedCount);
    }

    /// <summary>Two tests can write the same key concurrently in different schemas.</summary>
    [Fact]
    public async Task ShouldAllowConcurrentWritesGivenDistinctLeases()
    {
        // Arrange
        var connectionString = Environment.GetEnvironmentVariable("PORTIA_CASSIE_TEST_CONNECTION_STRING")!;
        await using var pool = await CassieTestPool.CreateAsync(connectionString, 2,
            static (source, ct) => ExecuteAsync(source, "CREATE TABLE items (id TEXT PRIMARY KEY)", ct),
            static (source, ct) => ExecuteAsync(source, "DELETE FROM items", ct), TestContext.Current.CancellationToken);
        await using var first = await pool.RentAsync(TestContext.Current.CancellationToken);
        await using var second = await pool.RentAsync(TestContext.Current.CancellationToken);

        // Act
        await Task.WhenAll(
            ExecuteAsync(first.Resource.DataSource, "INSERT INTO items (id) VALUES ('same')", TestContext.Current.CancellationToken).AsTask(),
            ExecuteAsync(second.Resource.DataSource, "INSERT INTO items (id) VALUES ('same')", TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.Equal(1, await CountAsync(first.Resource.DataSource, TestContext.Current.CancellationToken));
        Assert.Equal(1, await CountAsync(second.Resource.DataSource, TestContext.Current.CancellationToken));
    }

    /// <summary>A leased schema supports Portia's real Cassie projection checkpoint contract.</summary>
    [Fact]
    public async Task ShouldRunProjectionConformanceGivenLeasedSchema()
    {
        // Arrange
        var connectionString = Environment.GetEnvironmentVariable("PORTIA_CASSIE_TEST_CONNECTION_STRING")!;
        await using var pool = await CassieTestPool.CreateAsync(connectionString, 1,
            InitializeProjectionAsync, ResetProjectionAsync, TestContext.Current.CancellationToken);
        await using var lease = await pool.RentAsync(TestContext.Current.CancellationToken);
        using var database = new CassieProjectionDatabase(lease.Resource.DataSource);
        var probe = new ProjectionProbe(database);

        // Act
        var failure = await Record.ExceptionAsync(() => ProjectionStoreConformance.VerifyAsync(probe,
            TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.Null(failure);
    }

    static async ValueTask InitializeProjectionAsync(CassieDataSource source, CancellationToken ct)
    {
        using var database = new CassieProjectionDatabase(source);
        await database.InitializeAsync(ct);
        await ExecuteAsync(source, "CREATE TABLE accounts (identity TEXT PRIMARY KEY, balance BIGINT NOT NULL, label TEXT NOT NULL)", ct);
    }

    static async ValueTask ResetProjectionAsync(CassieDataSource source, CancellationToken ct)
    {
        await ExecuteAsync(source, "DELETE FROM accounts", ct);
        await ExecuteAsync(source, "DELETE FROM portia_projection_checkpoints", ct);
    }

    sealed class ProjectionProbe(CassieProjectionDatabase database) : IProjectionStoreConformanceProbe
    {
        public CheckpointIdentity LiveIdentity { get; } = new("AccountProjector",
            EventStreamPattern.ForPattern("conformance", "accounts"));

        public CheckpointIdentity RebuildIdentity { get; } = new("AccountProjector",
            EventStreamPattern.ForPattern("conformance", "accounts"), "candidate");

        public ValueTask ResetAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

        public ValueTask<IProjectionStoreConformanceSession> OpenSessionAsync(CancellationToken ct = default) =>
            ValueTask.FromResult<IProjectionStoreConformanceSession>(
                new CassieProjectionIntegrationTests.AccountRepository(database, "accounts"));
    }

    static async ValueTask ExecuteAsync(CassieDataSource source, string sql, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        _ = await command.ExecuteNonQueryAsync(ct);
    }

    static async Task<long> CountAsync(CassieDataSource source, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM items";
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }
}
