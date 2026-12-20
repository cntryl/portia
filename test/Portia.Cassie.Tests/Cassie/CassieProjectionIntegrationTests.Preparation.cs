// This fixture binds concrete stores to exercise native preparation and checkpoint commits.
#pragma warning disable PORTIA112
using System.Diagnostics;
using Cntryl.Cassie;
using Cntryl.Cassie.Commands;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.Data;
using Cntryl.Cassie.Diagnostics;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

public sealed partial class CassieProjectionIntegrationTests
{
    const string CompetingDefinitionsSql = "SELECT COUNT(*) FROM information_schema.columns "
        + "WHERE table_schema = 'public' AND column_name = 'competing_value'";

    /// <summary>One database serializes local schema work and reuses each durable receipt.</summary>
    [Fact]
    public async Task ShouldPrepareOnlyOnceGivenSharedDatabase()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var cassie = new CassieTestFixture();
        await using var database = new TestResources();
        await cassie.AddDatabaseAsync(database, ct);
        await using var source = new CassieDataSource(database.Settings["ConnectionStrings:Cassie"]);
        using var persistence = new CassieProjectionDatabase(source);
        await using var client = await broker.CreateClientAsync();
        var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueIncremented>(1, "test.value.incremented")));
        var pattern = EventStreamPattern.ForPattern("shared-" + Uuid.CreateVersion4(), "accounts");
        var calls = 0;
        var active = 0;
        var overlap = 0;

        async Task PrepareAsync(int index)
        {
            var table = $"balance_{index}";
            var identity = CheckpointIdentity.ForVersion(table, pattern, 1);
            await using var repository = new ConcurrentPreparationRepository(persistence, identity, table, async (schema, token) =>
            {
                _ = Interlocked.Increment(ref calls);

                if (Interlocked.Increment(ref active) > 1)
                    _ = Interlocked.Increment(ref overlap);

                await Task.Delay(30, token);
                _ = Interlocked.Decrement(ref active);
            });
            var versioned = (IVersionedProjectionStore)repository;
            var owner = new ProjectionVersionOwner();
            await versioned.PrepareVersionAsync(identity, 1, owner, events, ct);
            await versioned.PrepareVersionAsync(identity, 1, owner, events, ct);
        }

        // Act
        await Task.WhenAll(Enumerable.Range(0, 3).Select(PrepareAsync));

        // Assert
        Assert.Equal(0, overlap);
        Assert.Equal(3, calls);
    }

    /// <summary>Independent workers activate overlapping preparations and preserve their committed progress.</summary>
    [Fact]
    public async Task ShouldActivateAndResumeGivenThreeConcurrentSchemaPreparations()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var cassie = new CassieTestFixture();
        await using var database = new TestResources();
        await cassie.AddDatabaseAsync(database, ct);
        var connectionString = database.Settings["ConnectionStrings:Cassie"];
        await using var client = await broker.CreateClientAsync();
        var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueIncremented>(1, "test.value.incremented")));
        var stream = new EventStreamAddress("preparation-" + Uuid.CreateVersion4(), "accounts", "one");
        var pattern = EventStreamPattern.ForPattern(stream.Realm, stream.Area);
        var account = Uuid.CreateVersion4();
        await events.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueIncremented(7), account, 1)], ct);
        var firstCursor = await events.GetTailCursorAsync(pattern, ct);
        string[] tables = ["first_balance", "second_balance", "third_balance"];
        var identities = tables.Select(table => CheckpointIdentity.ForVersion(table, pattern, 1)).ToArray();
        var preparations = new int[tables.Length];
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remaining = tables.Length;
        await using var first = CreateWorker(0);
        await using var second = CreateWorker(1);
        await using var third = CreateWorker(2);
        ServiceProvider[] providers = [first, second, third];
        var workers = providers.Select(static provider => provider.GetServices<IHostedService>()
            .OfType<BackgroundService>().Single()).ToArray();

        // Provision shared metadata before synchronizing the workers' projection DDL.
        foreach (var provider in providers)
        {
            await provider.GetRequiredService<CassieProjectionDatabase>().InitializeVersionsAsync(ct);
            await provider.GetRequiredService<PortiaDependencyStartup>().RunOrJoinAsync(ct);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        var metadata = first.GetRequiredService<CassieProjectionDatabase>();
        await using var inspection = await metadata.DataSource.OpenConnectionAsync(ct);

        // Act
        foreach (var worker in workers)
            await worker.StartAsync(token);

        try
        {
            var stopped = Task.WhenAny(workers.Select(static worker => worker.ExecuteTask!));

            if (await Task.WhenAny(staged.Task, stopped).WaitAsync(token) == stopped)
                await await stopped;

            await staged.Task.WaitAsync(token);
            var pending = await Task.WhenAll(providers.Select(ReadPendingAsync));
            release.SetResult();
            var activated = await Task.WhenAll(providers.Select((provider, index) => WaitForCursorAsync(provider, index, firstCursor)));
            var owners = await ReadOwnershipAsync();
            var initialAttempts = preparations.ToArray();
            await events.AppendAsync(stream, 1, [DomainEventSeed.Attach(new ValueIncremented(11), account, 2)], token);
            var secondCursor = await events.GetTailCursorAsync(pattern, token);
            var resumed = await Task.WhenAll(providers.Select((provider, index) => WaitForCursorAsync(provider, index, secondCursor)));
            var ownersAfterResume = await ReadOwnershipAsync();

            // Assert
            Assert.All(pending, result =>
            {
                var error = Assert.IsType<RequestError>(result.Error);
                Assert.Equal(RequestErrorKind.Unavailable, error.Kind);
                Assert.True(error.IsTransient);
            });
            Assert.Equal([7L, 7L, 7L], activated);
            Assert.Equal([18L, 18L, 18L], resumed);
            Assert.Equal(tables.Select(static table => $"\"{table}\""), owners.Select(static row => row.Binding));
            Assert.Equal(tables.Length, owners.Select(static row => row.Owner).Distinct(StringComparer.Ordinal).Count());
            Assert.All(owners, row =>
            {
                Assert.Equal(1, row.Fence);
                Assert.Equal($"{metadata.CheckpointTable}:{row.Identity}", row.TableOwner);
            });
            Assert.Equal(owners, ownersAfterResume);
            Assert.All(initialAttempts, attempts => Assert.InRange(attempts, 1, 4));
            Assert.Equal(initialAttempts, preparations);
        }
        finally
        {
            using var stopping = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await Task.WhenAll(workers.Select(worker => worker.StopAsync(stopping.Token)));
        }

        ServiceProvider CreateWorker(int index)
        {
            var services = new ServiceCollection();
            services.AddSingleton<IDomainEventReader>(events);
            services.AddScoped(provider => new ConcurrentPreparationRepository(
                provider.GetRequiredService<CassieProjectionDatabase>(), identities[index], tables[index], async (_, cancellation) =>
                {
                    if (Interlocked.Increment(ref preparations[index]) != 1)
                        return;

                    if (Interlocked.Decrement(ref remaining) == 0)
                        staged.SetResult();

                    await release.Task.WaitAsync(cancellation);
                }));
            services.AddPortia().AddCassie(connectionString)
                .AddTestProjector<ConcurrentPreparationProjector, ConcurrentPreparationRepository>(new ProjectorIdentity(identities[index], ProjectionRebuildStrategy.InPlace), configure: options =>
                {
                    options.FailureAttemptLimit = 1;
                    options.PollInterval = TimeSpan.FromMilliseconds(25);
                })
                .AddWorkers(options => options.MaxConcurrentPasses = 1).UseSingleProcessWorkloads();
            return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        }

        async Task<Result<long>> ReadPendingAsync(ServiceProvider provider)
        {
            await using var scope = provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<ConcurrentPreparationRepository>().ReadAsync(token);
        }

        async Task<long> WaitForCursorAsync(ServiceProvider provider, int index, EventCursor cursor)
        {
            await using var scope = provider.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<ConcurrentPreparationRepository>();

            while (true)
            {
                if (workers[index].ExecuteTask is { IsCompleted: true } finished)
                    await finished;

                var checkpoint = await repository.LoadCheckpointAsync(identities[index], token);

                if (checkpoint.Cursor == cursor)
                {
                    var value = await repository.ReadAsync(token);

                    if (value.IsSuccess)
                        return value.Value;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(25), token);
            }
        }

        async Task<(string Binding, string Identity, string Owner, long Fence, string TableOwner)[]> ReadOwnershipAsync()
        {
            await using var command = inspection.CreateCommand();
            command.CommandText = $"SELECT v.binding, v.identity, v.owner, v.fence, t.owner FROM {metadata.VersionTable} v "
                + $"JOIN {CassieProjectionDatabase.OwnedTables} t ON t.table_name = v.binding ORDER BY v.binding";
            await using var rows = await command.ExecuteReaderAsync(token);
            var ownership = new List<(string, string, string, long, string)>();

            while (await rows.ReadAsync(token))
                ownership.Add((rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetInt64(3), rows.GetString(4)));

            return ownership.ToArray();
        }
    }

    /// <summary>Cancellation and retry exhaustion both leave schema preparation uncommitted.</summary>
    /// <param name="duringStatement">Whether Cassie rejects staging instead of commit.</param>
    /// <param name="cancelAfterConflict">The rollback that cancels preparation, or zero to exhaust retries.</param>
    /// <param name="expectedAttempts">The number of schema attempts allowed before preparation stops.</param>
    [Theory]
    [InlineData(false, 0, 4)]
    [InlineData(false, 1, 1)]
    [InlineData(false, 4, 4)]
    [InlineData(true, 0, 4)]
    [InlineData(true, 1, 1)]
    [InlineData(true, 4, 4)]
    public async Task ShouldRemainUnavailableGivenSchemaPreparationStopsAfterConflict(
        bool duringStatement,
        int cancelAfterConflict,
        int expectedAttempts
    )
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var cassie = new CassieTestFixture();
        await using var database = new TestResources();
        await cassie.AddDatabaseAsync(database, ct);
        var connectionString = database.Settings["ConnectionStrings:Cassie"];
        await using var source = new CassieDataSource(connectionString);
        using var persistence = new CassieProjectionDatabase(source);
        await using var client = await broker.CreateClientAsync();
        var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueIncremented>(1, "test.value.incremented")));
        var pattern = EventStreamPattern.ForPattern("contention-" + Uuid.CreateVersion4(), "accounts");
        var identity = CheckpointIdentity.ForVersion("AccountBalance", pattern, 1);
        var attempts = 0;
        var conflicts = 0;
        var commitConflicts = 0;
        var databaseName = new CassieConnectionStringBuilder(connectionString).Database;
        using var listener = ObserveCatalogConflicts(databaseName, () => Interlocked.Increment(ref commitConflicts));
        ActivitySource.AddActivityListener(listener);
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        preparation.CancelAfter(TimeSpan.FromSeconds(15));
        var owner = new ProjectionVersionOwner
        {
            ReportSchemaConflict = () =>
            {
                conflicts++;

                if (conflicts == cancelAfterConflict)
                    preparation.Cancel();
            },
        };
        await using var competing = await source.OpenConnectionAsync(ct);
        await using var blocker = duringStatement ? await BlockSchemaStatementAsync(competing, ct) : null;
        await using var command = competing.CreateCommand();
        await using var repository = new ConcurrentPreparationRepository(persistence, identity, "balance", async (schema, token) =>
        {
            attempts++;

            if (duringStatement)
                await StageContestedStatementAsync(schema, token);
            else
                await CommitCompetingDefinitionAsync(schema, competing, attempts, token);
        });
        IVersionedProjectionStore versioned = repository;

        // Act
        var failure = await Record.ExceptionAsync(() =>
            versioned.PrepareVersionAsync(identity, 1, owner, events, preparation.Token).AsTask());

        // Assert
        if (cancelAfterConflict > 0)
            Assert.Equal(preparation.Token, Assert.IsAssignableFrom<OperationCanceledException>(failure).CancellationToken);
        else
            Assert.Equal("40001", Assert.IsType<CassieException>(failure).SqlState);

        Assert.Equal(expectedAttempts, attempts);
        Assert.Equal(expectedAttempts, conflicts);
        Assert.Equal(duringStatement ? 0 : expectedAttempts, commitConflicts);
        Assert.Equal(ProjectionCheckpoint.Start, await repository.LoadCheckpointAsync(identity, ct));
        Assert.Equal(RequestErrorKind.Unavailable, Assert.IsType<RequestError>((await repository.ReadAsync(ct)).Error).Kind);
        command.CommandText = $"SELECT prepared FROM {persistence.VersionTable}";
        Assert.Equal(0L, await command.ExecuteScalarAsync(ct));
        command.CommandText = $"SELECT COUNT(*) FROM {CassieProjectionDatabase.OwnedTables}";
        Assert.Equal(0L, await command.ExecuteScalarAsync(ct));
        command.CommandText = "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'balance'";
        Assert.Equal(0L, await command.ExecuteScalarAsync(ct));
        command.CommandText = CompetingDefinitionsSql;
        Assert.Equal(duringStatement ? 0L : expectedAttempts, await command.ExecuteScalarAsync(ct));
    }

    /// <summary>A rolled-back preparation retries the entire schema transaction and reuses the committed receipt.</summary>
    /// <param name="duringStatement">Whether Cassie rejects staging instead of commit.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldPrepareAndReuseReceiptGivenSchemaConflict(bool duringStatement)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var cassie = new CassieTestFixture();
        await using var database = new TestResources();
        await cassie.AddDatabaseAsync(database, ct);
        var connectionString = database.Settings["ConnectionStrings:Cassie"];
        await using var source = new CassieDataSource(connectionString);
        using var persistence = new CassieProjectionDatabase(source);
        var events = new InMemoryEventStore();
        var identity = CheckpointIdentity.ForVersion("AccountBalance",
            EventStreamPattern.ForPattern("schema-conflict", "accounts"), 1);

        await using var competing = await source.OpenConnectionAsync(ct);
        await using var blocker = duringStatement ? await BlockSchemaStatementAsync(competing, ct) : null;

        var attempts = 0;
        var conflicts = 0;
        var commitConflicts = 0;
        var databaseName = new CassieConnectionStringBuilder(connectionString).Database;
        using var listener = ObserveCatalogConflicts(databaseName, () => Interlocked.Increment(ref commitConflicts));
        ActivitySource.AddActivityListener(listener);
        var owner = new ProjectionVersionOwner
        {
            ReportSchemaConflict = () =>
            {
                conflicts++;
                blocker?.Rollback();
            },
        };
        await using var repository = new ConcurrentPreparationRepository(persistence, identity, "balance", async (schema, token) =>
        {
            attempts++;

            if (duringStatement)
                await StageContestedStatementAsync(schema, token);
            else if (attempts == 1)
                await CommitCompetingDefinitionAsync(schema, competing, attempts, token);
        });
        IVersionedProjectionStore versioned = repository;

        // Act
        await versioned.PrepareVersionAsync(identity, 1, owner, events, ct);
        await versioned.PrepareVersionAsync(identity, 1, owner, events, ct);

        // Assert
        Assert.Equal(2, attempts);
        Assert.Equal(1, conflicts);
        Assert.Equal(duringStatement ? 0 : 1, commitConflicts);
        Assert.Equal(ProjectionCheckpoint.Start, await repository.LoadCheckpointAsync(identity, ct));
        Assert.Equal(RequestErrorKind.Unavailable, Assert.IsType<RequestError>((await repository.ReadAsync(ct)).Error).Kind);
        await using var command = competing.CreateCommand();
        command.CommandText = $"SELECT prepared FROM {persistence.VersionTable}";
        Assert.Equal(1L, await command.ExecuteScalarAsync(ct));
        command.CommandText = $"SELECT COUNT(*) FROM {CassieProjectionDatabase.OwnedTables}";
        Assert.Equal(1L, await command.ExecuteScalarAsync(ct));
        command.CommandText = "SELECT COUNT(*) FROM balance WHERE id = 1 AND balance = 0";
        Assert.Equal(1L, await command.ExecuteScalarAsync(ct));
        command.CommandText = CompetingDefinitionsSql;
        Assert.Equal(duringStatement ? 0L : 1L, await command.ExecuteScalarAsync(ct));
    }

    /// <summary>A retry starts by verifying that the original owner still holds the preparation fence.</summary>
    [Fact]
    public async Task ShouldRejectStaleOwnerGivenFenceMovesAfterStatementConflict()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var cassie = new CassieTestFixture();
        await using var database = new TestResources();
        await cassie.AddDatabaseAsync(database, ct);
        await using var source = new CassieDataSource(database.Settings["ConnectionStrings:Cassie"]);
        using var persistence = new CassieProjectionDatabase(source);
        var events = new InMemoryEventStore();
        var identity = CheckpointIdentity.ForVersion("AccountBalance",
            EventStreamPattern.ForPattern("statement-fence", "accounts"), 1);
        await using var competing = await source.OpenConnectionAsync(ct);
        await using var blocker = await BlockSchemaStatementAsync(competing, ct);
        var owner = new ProjectionVersionOwner();
        var replacement = new ProjectionVersionOwner();
        var attempts = 0;
        var claims = 0;
        owner.ReportSchemaConflict = () =>
        {
            blocker.Rollback();
            using var claim = competing.CreateCommand();
            claim.CommandText = $"UPDATE {persistence.VersionTable} SET owner = @replacement, fence = fence + 1 "
                + "WHERE owner = @previous AND fence = 1 AND prepared = 0";
            _ = claim.Parameters.Add(new CassieParameter { ParameterName = "replacement", Value = replacement.Id });
            _ = claim.Parameters.Add(new CassieParameter { ParameterName = "previous", Value = owner.Id });
            claims = claim.ExecuteNonQuery();
        };
        await using var repository = new ConcurrentPreparationRepository(persistence, identity, "balance", async (schema, token) =>
        {
            attempts++;
            await StageContestedStatementAsync(schema, token);
        });
        IVersionedProjectionStore versioned = repository;

        // Act
        var failure = await Record.ExceptionAsync(() => versioned.PrepareVersionAsync(identity, 1, owner, events, ct).AsTask());

        // Assert
        Assert.IsType<ProjectionConcurrencyException>(failure);
        Assert.Equal(1, attempts);
        Assert.Equal(1, claims);
        Assert.Equal(ProjectionCheckpoint.Start, await repository.LoadCheckpointAsync(identity, ct));
        await using var command = competing.CreateCommand();
        command.CommandText = $"SELECT prepared FROM {persistence.VersionTable} WHERE fence = 2";
        Assert.Equal(0L, await command.ExecuteScalarAsync(ct));
        command.CommandText = $"SELECT COUNT(*) FROM {CassieProjectionDatabase.OwnedTables}";
        Assert.Equal(0L, await command.ExecuteScalarAsync(ct));
        command.CommandText = "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'balance'";
        Assert.Equal(0L, await command.ExecuteScalarAsync(ct));
    }

    static async ValueTask<CassieTransaction> BlockSchemaStatementAsync(CassieConnection competing, CancellationToken ct)
    {
        await using var command = competing.CreateCommand();
        // Distinct rows contending for one unique value fail at UPDATE without waiting for COMMIT.
        command.CommandText = "CREATE TABLE contested (id INT PRIMARY KEY, value INT UNIQUE)";
        _ = await command.ExecuteNonQueryAsync(ct);
        command.CommandText = "INSERT INTO contested VALUES (1, 1), (2, 2)";
        _ = await command.ExecuteNonQueryAsync(ct);
        var blocker = await competing.BeginTransactionAsync(ct);

        try
        {
            command.Transaction = blocker;
            command.CommandText = "UPDATE contested SET value = 99 WHERE id = 1";
            _ = await command.ExecuteNonQueryAsync(ct);
            return blocker;
        }
        catch
        {
            await blocker.DisposeAsync();
            throw;
        }
    }

    static async ValueTask StageContestedStatementAsync(CassieProjectionSchema schema, CancellationToken ct)
    {
        await using var command = schema.CreateCommand("UPDATE contested SET value = 99 WHERE id = 2");
        _ = await command.ExecuteNonQueryAsync(ct);
    }

    static async ValueTask CommitCompetingDefinitionAsync(
        CassieProjectionSchema schema,
        CassieConnection competing,
        int attempt,
        CancellationToken ct
    )
    {
        // A rival definition of this attempt's table conflicts at commit, even when Cassie merges independent DDL.
        var table = $"competitor_{attempt}";
        await using var staged = schema.CreateCommand($"CREATE TABLE {table} (id INT PRIMARY KEY, staged_value INT NOT NULL)");
        _ = await staged.ExecuteNonQueryAsync(ct);
        await using var winner = competing.CreateCommand();
        winner.CommandText = $"CREATE TABLE {table} (id INT PRIMARY KEY, competing_value INT NOT NULL)";
        _ = await winner.ExecuteNonQueryAsync(ct);
    }

    static ActivityListener ObserveCatalogConflicts(string databaseName, Action conflict) => new()
    {
        ShouldListenTo = static source => source == CassieDiagnostics.ActivitySource,
        Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        ActivityStopped = activity =>
        {
            if (activity.OperationName == "cassie.transaction.commit" &&
                Equals(activity.GetTagItem("db.namespace"), databaseName) &&
                activity.GetTagItem("db.response.status_code") is "40001")
            {
                conflict();
            }
        }
    };

    internal class ConcurrentPreparationProjector(ConcurrentPreparationRepository repository) : IProjectorHandler<ValueIncremented>
    {
        public async ValueTask<Result> HandleAsync(IProjectorContext<ValueIncremented> context, CancellationToken ct)
        {
            await repository.AddAsync(context.Batch, context.Trigger.Amount, ct);
            return Result.Success;
        }
    }

    internal sealed class ConcurrentPreparationRepository(
        CassieProjectionDatabase database,
        CheckpointIdentity identity,
        string table,
        Func<CassieProjectionSchema, CancellationToken, ValueTask> staged
    ) : CassieProjectionStore(database, new ProjectorIdentity(identity, ProjectionRebuildStrategy.InPlace), [table], (schema, ct) => PrepareAsync(schema, table, staged, ct))
    {
        public async ValueTask AddAsync(ProjectionWriteBatch batch, int amount, CancellationToken ct)
        {
            await using var command = CreateCommand(batch, $"UPDATE {table} SET balance = balance + @amount WHERE id = 1");
            _ = command.Parameters.Add(new CassieParameter { ParameterName = "amount", Value = (long)amount });
            _ = await command.ExecuteNonQueryAsync(ct);
        }

        public ValueTask<Result<long>> ReadAsync(CancellationToken ct) => ReadVersionedAsync(async (read, token) =>
        {
            await using var command = read.CreateCommand($"SELECT balance FROM {table} WHERE id = 1");
            return (long)(await command.ExecuteScalarAsync(token))!;
        }, ct);

        static async ValueTask PrepareAsync(
            CassieProjectionSchema schema,
            string table,
            Func<CassieProjectionSchema, CancellationToken, ValueTask> staged,
            CancellationToken ct
        )
        {
            await using var create = schema.CreateCommand($"CREATE TABLE {table} (id INT PRIMARY KEY, balance BIGINT NOT NULL)");
            _ = await create.ExecuteNonQueryAsync(ct);
            await using var seed = schema.CreateCommand($"INSERT INTO {table} (id, balance) VALUES (1, 0)");
            _ = await seed.ExecuteNonQueryAsync(ct);
            await staged(schema, ct);
        }
    }
}
