using System.Diagnostics;
using Cntryl.Cassie;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.Diagnostics;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Exercises the application schema plan against Cassie.</summary>
public sealed partial class CassieProjectionIntegrationTests
{
    /// <summary>A fresh database can publish a schema receipt without waiting for a competing writer.</summary>
    [Fact]
    public async Task ShouldPrepareWithoutPollingGivenAnEmptyDatabase()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var cassie = new CassieTestFixture();
        await using var resources = new TestResources();
        await cassie.AddDatabaseAsync(resources, ct);
        await using var source = new CassieDataSource(resources.Settings["ConnectionStrings:Cassie"]);
        using var database = new CassieProjectionDatabase(source);
        var clock = new PreparationClock();
        var schema = new CassieManagedSchema(1, async (session, token) =>
        {
            await using var create = session.CreateCommand("CREATE TABLE orders (id TEXT PRIMARY KEY)");
            _ = await create.ExecuteNonQueryAsync(token);
        });

        // Act
        await CassieManagedSchemaPreparation.PrepareAsync(database, "orders", schema, clock, ct);

        // Assert
        Assert.Equal(0, clock.Polls);
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var query = connection.CreateCommand();
        query.CommandText = $"SELECT prepared FROM {CassieProjectionDatabase.SchemaPreparations} WHERE name = 'orders'";
        Assert.Equal(1L, await query.ExecuteScalarAsync(ct));
        query.CommandText = "SELECT COUNT(*) FROM orders";
        Assert.Equal(0L, await query.ExecuteScalarAsync(ct));
    }

    sealed class PreparationClock : TimeProvider
    {
        public int Polls { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Polls++;
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    /// <summary>A read-only startup can observe metadata created by a writable peer without rebuilding its host.</summary>
    [Fact]
    public async Task ShouldWaitForMetadataGivenReadOnlyHostStartsBeforeWriter()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var checkpointTable = database.Checkpoints + "_late";
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddPortia().AddCassie(database.Source.ConnectionString, checkpointTable, readOnly: true);
        var host = builder.Build();
        await using var ownedHost = (IAsyncDisposable)host;
        using var writer = new CassieProjectionDatabase(database.Source, checkpointTable);

        // Act
        var checkedBefore = await CassieStartupDependency.PrepareAsync(host.Services, ct);
        var starting = host.StartAsync(ct);
        await writer.InitializeAsync(ct);
        await starting.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var checkedAfter = await CassieStartupDependency.PrepareAsync(host.Services, ct);

        // Assert
        Assert.Equal(StartupDependencyStatus.TemporarilyUnavailable, checkedBefore);
        Assert.Equal(StartupDependencyStatus.Ready, checkedAfter);
        Assert.False(host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);
    }

    /// <summary>Writers restore missing framework metadata even if the prior preparation receipt survives.</summary>
    [Fact]
    public async Task ShouldRecreateCheckpointTableGivenStalePreparationReceipt()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var table = database.Checkpoints + "_recreated";
        using var original = new CassieProjectionDatabase(database.Source, table);
        await original.InitializeAsync(ct);
        await using var connection = await database.Source.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"DROP TABLE {table}";
        _ = await command.ExecuteNonQueryAsync(ct);
        using var first = new CassieProjectionDatabase(database.Source, table);
        using var second = new CassieProjectionDatabase(database.Source, table);

        try
        {
            // Act
            var error = await Record.ExceptionAsync(() => Task.WhenAll(
                first.InitializeAsync(ct).AsTask(), second.InitializeAsync(ct).AsTask()));

            // Assert
            Assert.Null(error);
            command.CommandText = $"SELECT cursor FROM {table}";
            Assert.Null(await command.ExecuteScalarAsync(ct));
        }
        finally
        {
            command.CommandText = $"DROP TABLE IF EXISTS {table}";
            _ = await command.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    /// <summary>The first writer's preparation receipt keeps a second host from running the same DDL.</summary>
    [Fact]
    public async Task ShouldPrepareOnceGivenTwoCassieHostsShareTheManagedSchema()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var table = database.Accounts + "_shared";
        var independentTable = database.Accounts + "_other";
        var independent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var competing = 0;
        var first = new ServiceCollection();
        _ = first.AddPortia().AddCassie(database.Source.ConnectionString, database.Checkpoints)
            .AddCassieSchema(table, 1, async (schema, token) =>
            {
                entered.TrySetResult();
                await proceed.Task.WaitAsync(token);
                await using var command = schema.CreateCommand($"CREATE TABLE {table} (id TEXT PRIMARY KEY)");
                _ = await command.ExecuteNonQueryAsync(token);
            });
        var second = new ServiceCollection();
        _ = second.AddPortia().AddCassie(database.Source.ConnectionString, database.Checkpoints)
            .AddCassieSchema(independentTable, 1, async (schema, token) =>
            {
                await using var command = schema.CreateCommand($"CREATE TABLE {independentTable} (id TEXT PRIMARY KEY)");
                _ = await command.ExecuteNonQueryAsync(token);
                independent.TrySetResult();
            })
            .AddCassieSchema(table, 1, (_, _) =>
            {
                Interlocked.Increment(ref competing);
                return ValueTask.CompletedTask;
            }, independentTable);
        await using var firstHost = first.BuildServiceProvider();
        await using var secondHost = second.BuildServiceProvider();
        var preparing = firstHost.InitializeCassieSchemasAsync(ct).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        // Act
        var follower = secondHost.InitializeCassieSchemasAsync(ct).AsTask();
        await independent.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        proceed.SetResult();
        await Task.WhenAll(preparing, follower).WaitAsync(TimeSpan.FromSeconds(10), ct);

        // Assert
        Assert.Equal(0, competing);
        await using var connection = await database.Source.OpenConnectionAsync(ct);
        await using var query = connection.CreateCommand();
        query.CommandText = $"SELECT 1 FROM {table} WHERE 1 = 0";
        Assert.Null(await query.ExecuteScalarAsync(ct));
    }

    /// <summary>A replacement commits the receipt after expiry and the superseded transaction cannot publish its DDL.</summary>
    [Fact]
    public async Task ShouldDiscardStaleDdlGivenCompatibleOwnerTakesOver()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var table = database.Accounts + "_owned";
        var staleTable = database.Accounts + "_stale";
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new ServiceCollection();
        _ = first.AddPortia().AddCassie(database.Source.ConnectionString, database.Checkpoints)
            .AddCassieSchema(table, 1, async (schema, token) =>
            {
                await using var command = schema.CreateCommand($"CREATE TABLE {staleTable} (id TEXT PRIMARY KEY)");
                _ = await command.ExecuteNonQueryAsync(token);
                held.TrySetResult();
                await release.Task.WaitAsync(token);
            });
        var second = new ServiceCollection();
        _ = second.AddSingleton<TimeProvider>(new OffsetClock());
        _ = second.AddPortia().AddCassie(database.Source.ConnectionString, database.Checkpoints)
            .AddCassieSchema(table, 1, async (schema, token) =>
            {
                await using var command = schema.CreateCommand($"CREATE TABLE {table} (id TEXT PRIMARY KEY)");
                _ = await command.ExecuteNonQueryAsync(token);
            });
        var readOnly = new ServiceCollection();
        var readerWrites = 0;
        _ = readOnly.AddPortia().AddCassie(database.Source.ConnectionString, database.Checkpoints, readOnly: true)
            .AddCassieSchema(table, 1, (_, _) =>
            {
                Interlocked.Increment(ref readerWrites);
                return ValueTask.CompletedTask;
            });
        await using var firstHost = first.BuildServiceProvider();
        await using var secondHost = second.BuildServiceProvider();
        await using var readHost = readOnly.BuildServiceProvider();
        var old = firstHost.InitializeCassieSchemasAsync(ct).AsTask();
        await held.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var observing = readHost.InitializeCassieSchemasAsync(ct).AsTask();

        // Act
        try
        {
            await secondHost.InitializeCassieSchemasAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
        finally
        {
            release.TrySetResult();
        }

        await Task.WhenAll(old, observing).WaitAsync(TimeSpan.FromSeconds(10), ct);
        await using var connection = await database.Source.OpenConnectionAsync(ct);
        await using var query = connection.CreateCommand();
        query.CommandText = $"SELECT 1 FROM {staleTable} WHERE 1 = 0";
        var missing = await Record.ExceptionAsync(() => query.ExecuteScalarAsync(ct));

        // Assert
        Assert.Equal("42P01", Assert.IsType<CassieException>(missing).SqlState);
        Assert.Equal(0, readerWrites);
    }

    /// <summary>A read-only host running version two waits while only version one is prepared.</summary>
    [Fact]
    public async Task ShouldWaitForExactReceiptGivenReadOnlyHostRequiresANewerSchema()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var group = database.Accounts + "_versions";
        var databaseName = new CassieConnectionStringBuilder(database.Source.ConnectionString).Database;
        var first = new ServiceCollection();
        _ = first.AddPortia().AddCassie(database.Source.ConnectionString, database.Checkpoints)
            .AddCassieSchema(group, 1, async (schema, token) =>
            {
                await using var command = schema.CreateCommand($"CREATE TABLE {group} (id TEXT PRIMARY KEY)");
                _ = await command.ExecuteNonQueryAsync(token);
            });
        await using var firstHost = first.BuildServiceProvider();
        await firstHost.InitializeCassieSchemasAsync(ct);
        var observedVersionOne = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiptReads = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source == CassieDiagnostics.ActivitySource,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (Equals(activity.GetTagItem("db.namespace"), databaseName) &&
                    Equals(activity.GetTagItem("db.collection.name"), "portia-schema-preparations") &&
                    Equals(activity.GetTagItem("db.operation.name"), "SELECT") &&
                    Interlocked.Increment(ref receiptReads) == 2)
                {
                    observedVersionOne.TrySetResult();
                }
            }
        };
        ActivitySource.AddActivityListener(listener);
        var reader = new ServiceCollection();
        var readerWrites = 0;
        _ = reader.AddPortia().AddCassie(database.Source.ConnectionString, database.Checkpoints, readOnly: true)
            .AddCassieSchema(group, 2, (_, _) =>
            {
                Interlocked.Increment(ref readerWrites);
                return ValueTask.CompletedTask;
            });
        var upgraded = new ServiceCollection();
        _ = upgraded.AddPortia().AddCassie(database.Source.ConnectionString, database.Checkpoints)
            .AddCassieSchema(group, 2, async (schema, token) =>
            {
                await using var command = schema.CreateCommand($"CREATE TABLE {group}_extra (id TEXT PRIMARY KEY)");
                _ = await command.ExecuteNonQueryAsync(token);
            });
        await using var readerHost = reader.BuildServiceProvider();
        await using var upgradedHost = upgraded.BuildServiceProvider();

        // Act
        var observing = readerHost.InitializeCassieSchemasAsync(ct).AsTask();
        await observedVersionOne.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var readyBeforeUpgrade = observing.IsCompleted;
        await upgradedHost.InitializeCassieSchemasAsync(ct);
        await observing.WaitAsync(TimeSpan.FromSeconds(10), ct);

        // Assert
        Assert.False(readyBeforeUpgrade);
        Assert.Equal(0, readerWrites);
    }

    /// <summary>A slow preparation can finish after claim expiry if no one has replaced its fence.</summary>
    [Fact]
    public async Task ShouldCommitWithoutTakeoverGivenClaimExpiresDuringPreparation()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var table = database.Accounts + "_slow";
        var clock = new OffsetClock();
        var calls = 0;
        var services = new ServiceCollection();
        _ = services.AddSingleton<TimeProvider>(clock);
        _ = services.AddPortia().AddCassie(database.Source.ConnectionString, database.Checkpoints)
            .AddCassieSchema(table, 1, async (schema, token) =>
            {
                if (++calls != 1)
                    throw new InvalidOperationException("Schema preparation repeated without a takeover.");

                await using var command = schema.CreateCommand($"CREATE TABLE {table} (id TEXT PRIMARY KEY)");
                _ = await command.ExecuteNonQueryAsync(token);
                clock.Offset += TimeSpan.FromMinutes(1);
            });
        await using var host = services.BuildServiceProvider();

        // Act
        var failure = await Record.ExceptionAsync(() =>
            host.InitializeCassieSchemasAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct));

        // Assert
        Assert.Null(failure);
        Assert.Equal(1, calls);
    }

    /// <summary>A successor uses the committed receipt after the caller loses the commit result.</summary>
    [Fact]
    public async Task ShouldRecognizePreparedSchemaGivenLostCommitResult()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var table = database.Accounts + "_committed";
        var databaseName = new CassieConnectionStringBuilder(database.Source.ConnectionString).Database;
        var lost = new IOException("Lost the schema commit result.");
        var loseNextCommit = 0;
        var repeated = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source == CassieDiagnostics.ActivitySource,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "cassie.transaction.commit" &&
                    Equals(activity.GetTagItem("db.namespace"), databaseName) &&
                    Interlocked.Exchange(ref loseNextCommit, 0) == 1)
                {
                    throw lost;
                }
            }
        };
        ActivitySource.AddActivityListener(listener);
        var first = new ServiceCollection();
        _ = first.AddPortia().AddCassie(database.Source.ConnectionString, database.Checkpoints)
            .AddCassieSchema(table, 1, async (schema, token) =>
            {
                await using var create = schema.CreateCommand($"CREATE TABLE {table} (id TEXT PRIMARY KEY)");
                _ = await create.ExecuteNonQueryAsync(token);
                Interlocked.Exchange(ref loseNextCommit, 1);
            });
        var second = new ServiceCollection();
        _ = second.AddPortia().AddCassie(database.Source.ConnectionString, database.Checkpoints)
            .AddCassieSchema(table, 1, (_, _) =>
            {
                Interlocked.Increment(ref repeated);
                return ValueTask.CompletedTask;
            });
        await using var firstHost = first.BuildServiceProvider();
        await using var secondHost = second.BuildServiceProvider();

        // Act
        var failure = await Record.ExceptionAsync(() => firstHost.InitializeCassieSchemasAsync(ct).AsTask());
        await secondHost.InitializeCassieSchemasAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);

        // Assert
        Assert.Same(lost, failure);
        Assert.Equal(0, repeated);
        await using var connection = await database.Source.OpenConnectionAsync(ct);
        await using var query = connection.CreateCommand();
        query.CommandText = $"SELECT 1 FROM {table} WHERE 1 = 0";
        Assert.Null(await query.ExecuteScalarAsync(ct));
    }

    /// <summary>Metadata ownership and verification work with one pooled connection.</summary>
    [Fact]
    public async Task ShouldPrepareMetadataGivenOneConnectionInPool()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var settings = new CassieConnectionStringBuilder(database.Source.ConnectionString) { MaxPoolSize = 1 };
        await using var source = new CassieDataSource(settings.ConnectionString);
        using var metadata = new CassieProjectionDatabase(source, database.Checkpoints + "_single");

        // Act
        var failure = await Record.ExceptionAsync(() =>
            metadata.InitializeVersionsAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct));

        // Assert
        Assert.Null(failure);
    }

    sealed class OffsetClock : TimeProvider
    {
        public TimeSpan Offset { get; set; } = TimeSpan.FromMinutes(1);

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Offset;
    }

    /// <summary>Provider disposal waits until an active schema callback has stopped using its scope.</summary>
    [Fact]
    public async Task ShouldWaitForCallbackGivenProviderDisposal()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        _ = services.AddPortia().AddCassie(database.Source.ConnectionString, database.Checkpoints)
            .AddCassieSchema("accounts", async (_, _) =>
            {
                entered.TrySetResult();
                await proceed.Task;
            });
        var provider = services.BuildServiceProvider();
        var initialization = provider.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken).AsTask();
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var waiting = provider.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken).AsTask();

        // Act
        var disposal = provider.DisposeAsync().AsTask();
        var disposedWhileActive = disposal.IsCompleted;
        Exception? waitingFailure;

        try
        {
            waitingFailure = await Record.ExceptionAsync(() => waiting);
        }
        finally
        {
            proceed.TrySetResult();
            await initialization;
            await disposal;
        }

        // Assert
        Assert.False(disposedWhileActive);
        Assert.IsType<ObjectDisposedException>(waitingFailure);
    }

    /// <summary>Canceling one waiter does not cancel initialization owned by another caller.</summary>
    [Fact]
    public async Task ShouldPreserveInitializerGivenCanceledWaiter()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var services = new ServiceCollection();
        _ = services.AddPortia().AddCassie(database.Source.ConnectionString, database.Checkpoints)
            .AddCassieSchema("accounts", async (_, ct) =>
            {
                Interlocked.Increment(ref calls);
                entered.TrySetResult();
                await proceed.Task.WaitAsync(ct);
            });
        await using var provider = services.BuildServiceProvider();
        var first = provider.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken).AsTask();
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        // Act
        var failure = await Record.ExceptionAsync(() => provider.InitializeCassieSchemasAsync(canceled.Token).AsTask());

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        proceed.TrySetResult();
        await first;
        await provider.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, calls);
    }

    /// <summary>Concurrent initialization requests run application schema callbacks only once.</summary>
    [Fact]
    public async Task ShouldInitializeOnceGivenConcurrentRequests()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var services = new ServiceCollection();
        _ = services.AddPortia().AddCassie(database.Source.ConnectionString, database.Checkpoints)
            .AddCassieSchema("accounts", async (_, ct) =>
            {
                Interlocked.Increment(ref calls);
                entered.TrySetResult();
                await proceed.Task.WaitAsync(ct);
            });
        await using var provider = services.BuildServiceProvider();
        var first = provider.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken).AsTask();
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var second = provider.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken).AsTask();

        // Act
        proceed.TrySetResult();
        await Task.WhenAll(first, second);

        // Assert
        Assert.Equal(1, calls);
    }

    /// <summary>A failed initialization can be retried rather than marking the schema ready.</summary>
    [Fact]
    public async Task ShouldRetrySchemaGivenInitializationFailure()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        var calls = 0;
        var expected = new InvalidOperationException("schema setup failed");
        var services = new ServiceCollection();
        _ = services.AddPortia().AddCassie(database.Source.ConnectionString, database.Checkpoints)
            .AddCassieSchema("accounts", (_, _) =>
            {
                calls++;
                return calls == 1 ? ValueTask.FromException(expected) : ValueTask.CompletedTask;
            });
        await using var provider = services.BuildServiceProvider();

        // Act
        var firstFailure = await Record.ExceptionAsync(() => provider.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken).AsTask());
        await provider.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Same(expected, firstFailure);
        Assert.Equal(2, calls);
    }

    /// <summary>Hosted startup invokes the application schema registrations.</summary>
    [Fact]
    public async Task ShouldInitializeRegisteredSchemaGivenHostedStartup()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        var calls = 0;
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddPortia().AddCassie(database.Source.ConnectionString, database.Checkpoints)
            .AddCassieSchema("accounts", (_, _) =>
            {
                calls++;
                return ValueTask.CompletedTask;
            });
        var host = builder.Build();
        await using var ownedHost = (IAsyncDisposable)host;

        // Act
        await host.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, calls);
    }

    /// <summary>Application schema callbacks use the real provider in dependency order.</summary>
    [Fact]
    public async Task ShouldInitializeRegisteredSchemasGivenRealCassie()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        var order = new List<string>();
        var services = new ServiceCollection();
        _ = services.AddPortia()
            .AddCassie(database.Source.ConnectionString, database.Checkpoints)
            .AddCassieSchema("accounts", async (scope, ct) =>
            {
                await using var connection = await scope.GetRequiredService<CassieDataSource>().OpenConnectionAsync(ct);
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT 1";
                _ = await command.ExecuteScalarAsync(ct);
                order.Add("accounts");
            }, "shared")
            .AddCassieSchema("shared", (_, _) =>
            {
                order.Add("shared");
                return ValueTask.CompletedTask;
            });
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        // Act
        await provider.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(["shared", "accounts"], order);
    }
}
