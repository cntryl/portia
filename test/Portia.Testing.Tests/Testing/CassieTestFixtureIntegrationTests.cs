using System.Net.NetworkInformation;
using Cntryl.Cassie.Connection;
using AccountProjector = Cntryl.Portia.CassieAccountFixtures.AccountProjector;
using AccountRepository = Cntryl.Portia.CassieAccountFixtures.AccountRepository;

[assembly: AssemblyFixture(typeof(CassieTestFixture))]

namespace Cntryl.Portia;

/// <summary>Exercises per-test Cassie databases through the Cassie fixture.</summary>
[Trait("Category", "DurabilityIntegration")]
public sealed class CassieTestFixtureIntegrationTests(CassieTestFixture cassie)
{
    const string AccountsTable = "account_balances";
    const string CreatePeople = "CREATE TABLE people (id TEXT PRIMARY KEY)";
    const string CreateLinks = "CREATE TABLE links (id TEXT PRIMARY KEY, source_id TEXT, target_id TEXT)";
    const string CreatePeopleGraph =
        "CREATE PROPERTY GRAPH people_graph VERTEX TABLES (people AS person KEY (id) LABEL person PROPERTIES (id)) " +
        "EDGE TABLES (links AS link KEY (id) SOURCE KEY (source_id) REFERENCES person (id) " +
        "DESTINATION KEY (target_id) REFERENCES person (id) LABEL knows PROPERTIES (id))";

    /// <summary>Disposable databases release their sessions even in a suite larger than the server's session limit.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRecoverSessionCapacityGivenRepeatedDatabaseDisposal(bool composeApplication)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new TestResources();
        await cassie.AddServerAsync(server, ct: ct);
        var connectionString = server.Settings["ConnectionStrings:Cassie"];
        var port = new CassieConnectionStringBuilder(connectionString).Port;
        await using var attached = new CassieTestFixture(TimeSpan.FromSeconds(30), connectionString);
        await using var sibling = await attached.CreateDatabaseAsync(ConfigureSchema, ct: ct);
        await using var siblingSource = new CassieDataSource(sibling.ConnectionString);
        await using var siblingConnection = await siblingSource.OpenConnectionAsync(ct);
        await using var siblingCommand = siblingConnection.CreateCommand();
        siblingCommand.CommandText = "SELECT COUNT(*) FROM orders";
        await CreateAndDisposeAsync();
        var baseline = EstablishedSessions(port);

        // Act
        for (var i = 0; i < 260; i++)
            await CreateAndDisposeAsync();

        // Assert
        Assert.Equal(baseline, EstablishedSessions(port));
        Assert.Equal(0L, await siblingCommand.ExecuteScalarAsync(ct));

        async Task CreateAndDisposeAsync()
        {
            if (composeApplication)
            {
                await using var database = await attached.CreateDatabaseAsync(builder =>
                {
                    ConfigureSchema(builder);
                    builder.Services.AddSingleton<TimeProvider>(new DatabaseClock());
                }, ct: ct);
                return;
            }

            await using var resources = new TestResources();
            await attached.AddDatabaseAsync(resources, ct);
            await ExecuteAsync(resources.Settings["ConnectionStrings:Cassie"], "SELECT 1", ct);
        }
    }

    static int EstablishedSessions(int port) => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections()
        .Count(connection => connection.RemoteEndPoint.Port == port && connection.State == TcpState.Established);

    sealed class DatabaseClock : TimeProvider;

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

    /// <summary>Concurrent transactional schema creation in separate databases preserves both schemas.</summary>
    [Fact]
    public async Task ShouldInitializeBothSchemasGivenOverlappingDatabaseSetup()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var firstReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStaged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<long> CreateAndReadAsync(bool first)
        {
            await using var database = await cassie.CreateDatabaseAsync(builder =>
                builder.AddCassieSchema("people", async (services, token) =>
                {
                    (first ? firstReady : secondReady).SetResult();
                    await (first ? secondReady : firstReady).Task.WaitAsync(TimeSpan.FromSeconds(20), token);
                    var source = services.GetRequiredService<CassieDataSource>();
                    await using var connection = await source.OpenConnectionAsync(token);
                    await using var transaction = await connection.BeginTransactionAsync(token);
                    await using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = CreatePeople;
                    _ = await command.ExecuteNonQueryAsync(token);
                    command.CommandText = CreateLinks;
                    _ = await command.ExecuteNonQueryAsync(token);
                    command.CommandText = CreatePeopleGraph;
                    _ = await command.ExecuteNonQueryAsync(token);

                    if (first)
                    {
                        await secondStaged.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
                        await transaction.CommitAsync(token);
                        firstCommitted.SetResult();
                    }
                    else
                    {
                        secondStaged.SetResult();
                        await firstCommitted.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
                        await transaction.CommitAsync(token);
                    }
                }), ct: ct);

            return await CountAsync(database.ConnectionString, "SELECT COUNT(*) FROM information_schema.property_graphs " +
                                                               "WHERE property_graph_name = 'people_graph'", ct);
        }

        // Act
        var graphs = await Task.WhenAll(CreateAndReadAsync(first: true), CreateAndReadAsync(first: false));

        // Assert
        Assert.Equal([1L, 1L], graphs);
    }

    /// <summary>A new database already has the application's registered schema.</summary>
    [Fact]
    public async Task ShouldInitializeRegisteredSchemaGivenNewDatabase()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await cassie.CreateDatabaseAsync(ConfigureSchema, ct: ct);
        var source = database.Application.Services.GetRequiredService<CassieDataSource>();

        // Act
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO orders (id) VALUES ('a')";
        var inserted = await command.ExecuteNonQueryAsync(ct);

        // Assert
        Assert.Equal(1, inserted);
    }

    /// <summary>Processes an in-memory stream into real Cassie without starting an application host.</summary>
    [Fact]
    public async Task ShouldCommitAccountProjectionGivenInMemoryEventsAndCassie()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var pattern = EventStreamPattern.ForPattern("test", "accounts");
        var identity = new CheckpointIdentity("AccountProjector", pattern);
        await using var database = await cassie.CreateDatabaseAsync(builder =>
        {
            ConfigureAccounts(builder);
            _ = builder.AddTestProjector<AccountProjector, AccountRepository>(new ProjectorIdentity(identity));
        }, ct: ct);
        var writer = database.Application.Services.GetRequiredService<IEventStore>();
        await writer.AppendAsync(new EventStreamAddress("test", "accounts", account.ToString()), 0,
            [DomainEventSeed.Attach(new ValueChanged(42), account, 1)], ct);
        var expected = new ProjectionCheckpoint(await writer.GetTailCursorAsync(pattern, ct));

        // Act
        await database.Application.RunUntilIdleAsync([], ct);

        // Assert
        var repository = database.Application.Services.GetRequiredService<AccountRepository>();
        Assert.Equal(42, (await repository.GetAsync(identity, account.ToString(), ct))?.BalanceCents);
        Assert.Equal(expected, await repository.LoadCheckpointAsync(identity, ct));
    }

    /// <summary>A test can seed a read model while retaining the projector's source progress.</summary>
    [Fact]
    public async Task ShouldKeepSourceProgressGivenSeededProjectionRows()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var identity = new CheckpointIdentity("AccountProjector", EventStreamPattern.ForPattern("test", "accounts"));
        var checkpoint = new ProjectionCheckpoint(new EventCursor("previous"));
        await using var database = await cassie.CreateDatabaseAsync(ConfigureAccounts, ct: ct);
        var repository = database.Application.Services.GetRequiredService<AccountRepository>();
        await using (var batch = await repository.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), ct))
            await batch.CommitAsync(checkpoint, ct);

        // Act
        await database.WriteProjectionAsync<AccountRepository>(identity,
            (store, batch, token) => store.AddAsync(batch, "account", 42, token), ct);

        // Assert
        Assert.Equal(42, (await repository.GetAsync(identity, "account", ct))?.BalanceCents);
        Assert.Equal(checkpoint, await repository.LoadCheckpointAsync(identity, ct));
    }

    /// <summary>A failed seeding callback rolls back its writes and leaves the checkpoint at start.</summary>
    [Fact]
    public async Task ShouldRollBackSeedRowsGivenWriteCallbackFailure()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var identity = new CheckpointIdentity("AccountProjector", EventStreamPattern.ForPattern("test", "accounts"));
        var failure = new InvalidOperationException("Test setup failed.");
        await using var database = await cassie.CreateDatabaseAsync(ConfigureAccounts, ct: ct);
        var repository = database.Application.Services.GetRequiredService<AccountRepository>();

        // Act
        var error = await Record.ExceptionAsync(() => database.WriteProjectionAsync<AccountRepository>(identity,
            async (store, batch, token) =>
            {
                await store.AddAsync(batch, "account", 42, token);
                throw failure;
            }, ct).AsTask());

        // Assert
        Assert.Same(failure, error);
        Assert.Null(await repository.GetAsync(identity, "account", ct));
        Assert.Equal(ProjectionCheckpoint.Start, await repository.LoadCheckpointAsync(identity, ct));
    }

    /// <summary>Disposing a test database drops it, including its graphs.</summary>
    [Fact]
    public async Task ShouldDropDatabaseGivenDisposedDatabase()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var database = await cassie.CreateDatabaseAsync(ConfigureSchema, ct: ct);
        var name = new CassieConnectionStringBuilder(database.ConnectionString).Database;
        await ExecuteAsync(database.ConnectionString, CreatePeople, ct);
        await ExecuteAsync(database.ConnectionString, CreateLinks, ct);
        await ExecuteAsync(database.ConnectionString, CreatePeopleGraph, ct);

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
        await using var server = await serverOwner.CreateTestAsync((resources, token) => cassie.AddServerAsync(resources, ct: token), ct);
        await using var attached = new CassieTestFixture(TimeSpan.FromSeconds(10),
            server.GetResource<CassieTestServer>().ConnectionString);
        var database = await attached.CreateDatabaseAsync(ConfigureSchema, ct: ct);
        var name = new CassieConnectionStringBuilder(database.ConnectionString).Database;
        await server.DisposeAsync();

        // Act
        var error = await Record.ExceptionAsync(() => database.DisposeAsync().AsTask());

        // Assert
        Assert.Equal(0, attached.Starts);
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
        var policy = first.Application.Services.GetRequiredService<CassieProjectionDatabase>().WritePolicy;
        var explicitPolicy = replayable.Application.Services.GetRequiredService<CassieProjectionDatabase>().WritePolicy;

        // Assert
        Assert.Equal(CassieProjectionWritePolicy.CassieDefault, policy);
        Assert.Equal(CassieProjectionWritePolicy.Replayable, explicitPolicy);
        Assert.NotSame(first.Application.Services.GetRequiredService<RepositoryScope>(), replayable.Application.Services.GetRequiredService<RepositoryScope>());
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

    static void ConfigureAccounts(PortiaBuilder builder)
    {
        builder.Services.AddScoped(provider => new AccountRepository(
            provider.GetRequiredService<CassieProjectionDatabase>(), AccountsTable));
        builder.AddCassieSchema(AccountsTable, async (services, ct) =>
        {
            await using var connection = await services.GetRequiredService<CassieDataSource>().OpenConnectionAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE TABLE {AccountsTable} (identity TEXT PRIMARY KEY, balance BIGINT NOT NULL, label TEXT NOT NULL)";
            _ = await command.ExecuteNonQueryAsync(ct);
        });
    }

    interface IMissingDependency;

    sealed class RequiresMissingDependency(IMissingDependency dependency)
    {
        public IMissingDependency Dependency { get; } = dependency;
    }
}
