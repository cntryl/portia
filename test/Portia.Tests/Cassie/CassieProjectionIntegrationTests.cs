using System.Data;
using System.Globalization;
using Cntryl.Cassie;
using Cntryl.Cassie.Commands;
using Cntryl.Cassie.Connection;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Qualifies the public projection contract through real Fitz and Cassie servers.</summary>
[Collection(FitzBrokerCollectionDefinition.Name)]
[Trait("Category", "CassieIntegration")]
public sealed partial class CassieProjectionIntegrationTests(FitzBrokerFixture broker)
{
    /// <summary>Each COPY input shares the transaction that publishes the projection checkpoint.</summary>
    /// <param name="input">The shape of the COPY source.</param>
    /// <param name="commit">Whether to publish or discard the projection batch.</param>
    [Theory]
    [InlineData("sequence", true)]
    [InlineData("async", true)]
    [InlineData("table", true)]
    [InlineData("sequence", false)]
    public async Task ShouldShareCheckpointTransactionGivenBulkCopy(string input, bool commit)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        await using var repository = new AccountRepository(database);
        await using var reader = new AccountRepository(database);
        var identity = Identity("bulk-copy");
        var checkpoint = new ProjectionCheckpoint(new EventCursor("1"));
        AccountReadModel[] rows = [new("a", 500), new("b", 600)];
        await using var batch = await repository.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), ct);

        // Act
        var copied = await repository.BulkAddAsync(rows, input, ct);
        var visibleBeforeCommit = await reader.GetAsync(identity, "a", ct);

        if (commit)
            await batch.CommitAsync(checkpoint, ct);

        await batch.DisposeAsync();

        // Assert
        Assert.Equal(rows.Length, copied);
        Assert.Null(visibleBeforeCommit);
        Assert.Equal(commit ? rows[0] : null, await reader.GetAsync(identity, "a", ct));
        Assert.Equal(commit ? rows[1] : null, await reader.GetAsync(identity, "b", ct));
        Assert.Equal(commit ? checkpoint : ProjectionCheckpoint.Start, await reader.LoadCheckpointAsync(identity, ct));
    }

    /// <summary>A rejected checkpoint update rolls back the projection without reporting an uncertain commit.</summary>
    [Fact]
    public async Task ShouldReportRejectedCommitGivenCheckpointUpdateFails()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();

        await using (var connection = await database.Source.OpenConnectionAsync(ct))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                $"ALTER TABLE {database.Checkpoints} ADD CONSTRAINT reject_advance CHECK (revision = 0)";
            _ = await command.ExecuteNonQueryAsync(ct);
        }

        await using var repository = new AccountRepository(database);
        var identity = Identity("checkpoint-rejected");
        var account = Uuid.CreateVersion4();
        var events = new InMemoryEventStore();
        await events.AppendAsync(new EventStreamAddress(identity.Pattern.Realm, "accounts", account.ToString()), 0,
            [DomainEventSeed.Attach(new ValueChanged(500), account, 1)], ct);

        // Act
        var exception = await Record.ExceptionAsync(async () =>
            await new ProjectorRunner(events).RunAsync(Adapt(repository, identity), ProjectionCheckpoint.Start, ct: ct));

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(exception);
        Assert.Equal(ProcessorFailureStage.Committing, failure.Stage);
        Assert.IsType<CassieException>(failure.InnerException);
        Assert.False(failure.CommitOutcomeUnknown);
        Assert.Null(await repository.GetAsync(identity, account.ToString(), ct));
        Assert.Equal(ProjectionCheckpoint.Start, await repository.LoadCheckpointAsync(identity, ct));
    }

    /// <summary>Application data and checkpoint operations satisfy the shared backend contract.</summary>
    [Fact]
    public async Task ShouldSatisfyProjectionConformanceGivenCassieStore()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        var probe = new Probe(database);

        // Act
        var exception = await Record.ExceptionAsync(() => ProjectionStoreConformance.VerifyAsync(probe, TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.Null(exception);
    }

    /// <summary>Real events project to isolated account data and resume without applying increments twice.</summary>
    [Fact]
    public async Task ShouldProjectAndResumeGivenFitzEventsAndNewRepositoryScopes()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        await using var client = await broker.CreateClientAsync();
        var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueChanged>(1, "test.value.changed").Register<ValueIncremented>(1, "test.value.incremented")));
        var realm = "cassie-" + Uuid.CreateVersion4();
        var otherRealm = "cassie-other-" + Uuid.CreateVersion4();
        var account = Uuid.CreateVersion4();
        var identity = Identity(realm);
        DomainEvent[] changes = [new ValueChanged(500), new ValueIncremented(125)];

        for (var i = 0; i < changes.Length; i++)
        {
            changes[i].AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), account, (ulong)i + 1,
                DateTimeOffset.UtcNow));
        }

        await events.AppendAsync(new EventStreamAddress(realm, "accounts", account.ToString()), 0, changes, TestContext.Current.CancellationToken);

        // Act
        var expectedFailure = RequestError.Conflict("temporary projection dependency", isTransient: true);

        // Assert
        await using (var repository = new AccountRepository(database))
        {
            var failure = await Assert.ThrowsAsync<ProcessorFailureException>(() => new ProjectorRunner(events)
                .RunAsync(Adapt(repository, identity, new FailurePlan(expectedFailure)),
                    ProjectionCheckpoint.Start, ct: TestContext.Current.CancellationToken).AsTask());
            Assert.Same(expectedFailure, failure.Error);
            Assert.Equal(ProjectionCheckpoint.Start, await repository.LoadCheckpointAsync(identity, TestContext.Current.CancellationToken));
            Assert.Null(await repository.GetAsync(identity, account.ToString(), TestContext.Current.CancellationToken));
        }

        ProjectionCheckpoint committed;
        await using (var repository = new AccountRepository(database))
        {
            committed = await new ProjectorRunner(events).RunAsync(Adapt(repository, identity),
                await repository.LoadCheckpointAsync(identity, TestContext.Current.CancellationToken), ct: TestContext.Current.CancellationToken);
            Assert.Equal(new AccountReadModel(account.ToString(), 625),
                await repository.GetAsync(identity, account.ToString(), TestContext.Current.CancellationToken));
        }

        await using (var repository = new AccountRepository(database))
        {
            Assert.Equal(committed, await repository.LoadCheckpointAsync(identity, TestContext.Current.CancellationToken));
            var resumed = await new ProjectorRunner(events).RunAsync(Adapt(repository, identity),
                await repository.LoadCheckpointAsync(identity, TestContext.Current.CancellationToken), ct: TestContext.Current.CancellationToken);
            Assert.Equal(committed, resumed);
            Assert.Equal(new AccountReadModel(account.ToString(), 625),
                await repository.GetAsync(identity, account.ToString(), TestContext.Current.CancellationToken));
            Assert.Null(await repository.GetAsync(Identity(otherRealm), account.ToString(), TestContext.Current.CancellationToken));

            var candidate = new CheckpointIdentity(identity.ComponentName, identity.Pattern, "candidate");
            _ = await new ProjectorRunner(events).RunAsync(Adapt(repository, identity),
                await repository.LoadCheckpointAsync(candidate, TestContext.Current.CancellationToken), new ProjectionRunOptions { RebuildId = "candidate" }, TestContext.Current.CancellationToken);
            Assert.Equal(new AccountReadModel(account.ToString(), 625),
                await repository.GetAsync(candidate, account.ToString(), TestContext.Current.CancellationToken));
            Assert.Equal(committed, await repository.LoadCheckpointAsync(identity, TestContext.Current.CancellationToken));
        }
    }

    /// <summary>Hosted retry and permanent-failure decisions preserve real model data and progress.</summary>
    /// <param name="transient">Whether the first returned failure permits a retry.</param>
    /// <param name="batchSize">Source records committed together.</param>
    [Theory]
    [InlineData(true, 512)]
    [InlineData(false, 512)]
    [InlineData(false, 1)]
    public async Task ShouldApplyFrameworkRetryPolicyGivenFitzAndCassieFailures(bool transient, int batchSize)
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        await using var client = await broker.CreateClientAsync();
        var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueChanged>(1, "test.value.changed").Register<ValueIncremented>(1, "test.value.incremented")));
        var identity = Identity("cassie-hosted-" + Uuid.CreateVersion4());
        var account = Uuid.CreateVersion4();
        DomainEvent[] changes = [new ValueChanged(500), new ValueIncremented(125)];

        for (var i = 0; i < changes.Length; i++)
        {
            changes[i].AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), account, (ulong)i + 1,
                DateTimeOffset.UtcNow));
        }

        await events.AppendAsync(new EventStreamAddress(identity.Pattern.Realm, "accounts", account.ToString()), 0,
            changes, TestContext.Current.CancellationToken);
        var error = RequestError.Conflict("injected handler failure", transient);
        var failures = new FailurePlan(error);
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddSingleton<IDomainEventReader>(events);
        services.AddScoped(sp => new AccountRepository(sp.GetRequiredService<CassieProjectionDatabase>(),
            database.Accounts,
            () => committed.TrySetResult()));
        services.AddScoped<IProjectionStore>(_ => throw new InvalidOperationException("Unexpected store resolution."));
        services.AddSingleton(failures);
        services.AddPortia().AddCassie(database.Source.ConnectionString, database.Checkpoints)
            .AddProjectionStore<IProjectionStore, AccountRepository>(identity.ComponentName)
            .AddProjector<AccountProjector>(identity.ComponentName, identity.Pattern,
                configure: options =>
                {
                    options.Processing = new ProjectionRunOptions { MaxBatchSize = batchSize };
                    options.PollInterval = TimeSpan.FromHours(1);
                    options.MaximumFailureDelay = TimeSpan.FromMilliseconds(20);
                    options.FailureAttemptLimit = 3;
                }).AddWorkers().UseSingleProcessWorkloads();

        // Act
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        // Assert
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());

        try
        {
            await provider.GetRequiredService<PortiaDependencyStartup>().RunOrJoinAsync(TestContext.Current.CancellationToken);
            await worker.StartAsync(TestContext.Current.CancellationToken);

            if (transient)
            {
                await committed.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
                await worker.StopAsync(TestContext.Current.CancellationToken);
                Assert.Equal(2, failures.Attempts);
            }
            else
            {
                var terminal = await Assert.ThrowsAsync<WorkloadFailureException>(() =>
                    worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken));
                Assert.Equal(1, terminal.Attempts);
                var diagnostic = Assert.IsType<ProcessorFailureException>(terminal.InnerException);
                Assert.Same(error, diagnostic.Error);
                Assert.Equal(ProcessorFailureStage.Handling, diagnostic.Stage);
                Assert.Equal(1, failures.Attempts);
            }


            await using var queryScope = provider.CreateAsyncScope();
            var repository = queryScope.ServiceProvider.GetRequiredService<AccountRepository>();
            var checkpoint = await repository.LoadCheckpointAsync(identity, TestContext.Current.CancellationToken);

            if (transient)
            {
                Assert.NotEqual(ProjectionCheckpoint.Start, checkpoint);
                Assert.Equal(new AccountReadModel(account.ToString(), 625),
                    await repository.GetAsync(identity, account.ToString(), TestContext.Current.CancellationToken));
            }
            else if (batchSize == 1)
            {
                Assert.NotEqual(ProjectionCheckpoint.Start, checkpoint);
                Assert.Equal(new AccountReadModel(account.ToString(), 500),
                    await repository.GetAsync(identity, account.ToString(), TestContext.Current.CancellationToken));
            }
            else
            {
                Assert.Equal(ProjectionCheckpoint.Start, checkpoint);
                Assert.Null(await repository.GetAsync(identity, account.ToString(), TestContext.Current.CancellationToken));
            }
        }
        finally
        {
            if (worker.ExecuteTask is { IsCompleted: false })
                await worker.StopAsync(TestContext.Current.CancellationToken);

            worker.Dispose();
        }
    }

    /// <summary>A checkpoint table that cannot hold Portia's metadata stops the host before any workload starts.</summary>
    /// <param name="schema">A pre-existing table definition the adapter cannot use.</param>
    [Theory]
    [InlineData("(identity TEXT PRIMARY KEY, cursor TEXT NOT NULL, source_event TEXT)")]
    [InlineData("(identity TEXT NOT NULL, cursor TEXT NOT NULL, revision BIGINT NOT NULL, source_event TEXT)")]
    [InlineData("(identity TEXT PRIMARY KEY, cursor TEXT NOT NULL, revision TEXT NOT NULL, source_event TEXT)")]
    [InlineData("(identity TEXT PRIMARY KEY, cursor TEXT NOT NULL, revision BIGINT NOT NULL)")]
    [InlineData("(identity TEXT PRIMARY KEY, cursor TEXT NOT NULL, revision BIGINT NOT NULL, source_event BIGINT)")]
    public async Task ShouldRejectStartupGivenIncompatibleCheckpointTable(string schema)
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        var table = "portia_" + Guid.NewGuid().ToString("N") + "_legacy";

        // Act
        await using (var connection = await database.Source.OpenConnectionAsync(TestContext.Current.CancellationToken))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = $"CREATE TABLE {table} {schema}";
            _ = await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        // Assert
        try
        {
            var services = new ServiceCollection();
            _ = services.AddPortia().AddCassie(database.Source.ConnectionString, table);
            await using var provider = services.BuildServiceProvider();

            var startup = provider.GetRequiredService<PortiaDependencyStartup>();
            var error = await Record.ExceptionAsync(() => startup.RunOrJoinAsync(TestContext.Current.CancellationToken));

            var failure = Assert.IsType<InvalidOperationException>(error);
            Assert.Contains("cassie", failure.Message, StringComparison.Ordinal);
            Assert.Contains(nameof(NotSupportedException), failure.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("drop", failure.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await using var connection = await database.Source.OpenConnectionAsync(TestContext.Current.CancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = $"DROP TABLE {table}";
            _ = await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
    }

    /// <summary>A query read holds off batches until the read itself is disposed, even if its connection is reopened.</summary>
    [Fact]
    public async Task ShouldHoldBatchesUntilTheReadIsDisposedGivenItsConnectionIsReopened()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        await using var repository = new AccountRepository(database);
        var identity = Identity("cassie-reopen-" + Uuid.CreateVersion4());
        var read = await repository.OpenReopenedReadAsync();

        var begin = repository.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken).AsTask();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var startedEarly = await Task.WhenAny(begin, Task.Delay(Timeout.InfiniteTimeSpan, timeout.Token)) == begin;
        await timeout.CancelAsync();
        await read.DisposeAsync();

        // Act
        await using var batch = await begin.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        // Assert
        Assert.False(startedEarly, "A batch began while a query read was still open.");
    }

    internal sealed class FailurePlan(RequestError error)
    {
        int _attempts;
        public int Attempts => Volatile.Read(ref _attempts);
        public RequestError? TakeError() => Interlocked.Increment(ref _attempts) == 1 ? error : null;
    }

    static CheckpointIdentity Identity(string realm) =>
        new("AccountProjector", EventStreamPattern.ForPattern(realm, "accounts"));

    internal sealed record AccountReadModel(string AccountId, long BalanceCents);

    static Projector Adapt(AccountRepository repository, CheckpointIdentity identity, FailurePlan? failures = null) =>
        ProjectorDispatch<AccountProjector>.Create(new AccountProjector(repository, failures), repository, identity.ComponentName,
            identity.Pattern);

    internal sealed class AccountProjector(
        AccountRepository accounts,
        FailurePlan? failures = null)
        : IProjectorHandler<ValueChanged>,
            IProjectorHandler<ValueIncremented>
    {
        public async ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct)
        {
            await accounts.AddAsync(context.Trigger.Metadata.AggregateId.ToString(), context.Trigger.Value, ct);
            return Result.Success;
        }

        public async ValueTask<Result> HandleAsync(IProjectorContext<ValueIncremented> context, CancellationToken ct)
        {
            await accounts.AddAsync(context.Trigger.Metadata.AggregateId.ToString(), context.Trigger.Amount, ct);
            var failure = failures?.TakeError();
            return failure is null ? Result.Success : Result.Failure(failure);
        }
    }

    internal sealed class Database(CassieDataSource source, string prefix) : IAsyncDisposable
    {
        public CassieDataSource Source { get; } = source;
        public string Checkpoints { get; } = prefix + "_checkpoints";
        public string Accounts { get; } = prefix + "_accounts";
        public string VersionedAccounts { get; } = prefix + "_versioned_accounts";
        public CassieProjectionDatabase Persistence { get; } = new(source, prefix + "_checkpoints");

        public static async Task<Database> OpenAsync()
        {
            var connectionString = Environment.GetEnvironmentVariable("CASSIE_TEST_CONNECTION_STRING")
                                   ?? throw new InvalidOperationException(
                                       "Start Compose's cassie and fitz services and set CASSIE_TEST_CONNECTION_STRING.");
            var database = new Database(new CassieDataSource(connectionString),
                "portia_" + Guid.NewGuid().ToString("N"));
            await using var connection = await database.Source.OpenConnectionAsync();
            await using var command = connection.CreateCommand();
            await database.Persistence.InitializeAsync();
            command.CommandText =
                $"CREATE TABLE {database.Accounts} (identity TEXT PRIMARY KEY, balance BIGINT NOT NULL, label TEXT NOT NULL)";
            _ = await command.ExecuteNonQueryAsync();
            return database;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var connection = await Source.OpenConnectionAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = $"DROP TABLE {Accounts}";
                _ = await command.ExecuteNonQueryAsync();
                command.CommandText = $"DROP TABLE IF EXISTS {VersionedAccounts}";
                _ = await command.ExecuteNonQueryAsync();
                command.CommandText = $"DROP TABLE IF EXISTS {Persistence.VersionTable}";
                _ = await command.ExecuteNonQueryAsync();
                command.CommandText = $"DROP TABLE {Checkpoints}";
                _ = await command.ExecuteNonQueryAsync();
            }
            finally
            {
                Persistence.Dispose();
                await Source.DisposeAsync();
            }
        }
    }

    // Native application schema and operations; the library owns transaction and checkpoint plumbing.
    internal sealed class AccountRepository(
        CassieProjectionDatabase persistence,
        string accountsTable,
        Action? onCommitted = null)
        : CassieProjectionRepository(persistence, "AccountProjector"),
            IProjectionStoreConformanceSession, IProjectionStore
    {
        public AccountRepository(Database database, Action? onCommitted = null)
            : this(database.Persistence, database.Accounts, onCommitted)
        {
        }

        bool _failCommit;
        readonly Action? _onCommitted = onCommitted;
        public IProjectionStore Store => this;

        async ValueTask<IProjectionBatch> IProjectionStore.BeginAsync(
            ProjectionBatchContext context,
            CancellationToken ct
        )
            => new ObservedBatch(await base.BeginAsync(context, ct), this);

        public async ValueTask AddAsync(string accountId, long amount, CancellationToken ct)
        {
            await using var command =
                CreateCommand(
                    $"INSERT INTO {accountsTable} (identity, balance, label) VALUES (@identity, @amount, '') ON CONFLICT (identity) DO UPDATE SET balance = {accountsTable}.balance + EXCLUDED.balance");
            Bind(command, ("identity", CurrentProjectionKey + accountId), ("amount", amount));
            _ = await command.ExecuteNonQueryAsync(ct);
        }

        public async Task<int> BulkAddAsync(AccountReadModel[] rows, string input, CancellationToken ct)
        {
            var key = CurrentProjectionKey;
            (string, Func<AccountReadModel, object?>)[] columns =
            [
                ("identity", row => key + row.AccountId),
                ("balance", row => row.BalanceCents),
                ("label", _ => "")
            ];

            if (input == "table")
            {
                using var table = new DataTable();
                _ = table.Columns.Add("identity", typeof(string));
                _ = table.Columns.Add("balance", typeof(long));
                _ = table.Columns.Add("label", typeof(string));

                foreach (var row in rows)
                    _ = table.Rows.Add(key + row.AccountId, row.BalanceCents, "");

                return await BulkCopyAsync(accountsTable, table, ct);
            }

            return input == "async"
                ? await BulkCopyAsync(accountsTable, rows.ToAsyncEnumerable(), columns, ct)
                : await BulkCopyAsync(accountsTable, rows, columns, ct);
        }

        public async ValueTask<AccountReadModel?> GetAsync(
            CheckpointIdentity identity,
            string accountId,
            CancellationToken ct = default
        )
        {
            await using var read = await OpenReadAsync(ct);
            await using var command =
                read.CreateCommand($"SELECT balance FROM {accountsTable} WHERE identity = @identity");
            Bind(command, ("identity", GetProjectionKey(identity) + accountId));
            var value = await command.ExecuteScalarAsync(ct);
            return value is null or DBNull
                ? null
                : new AccountReadModel(accountId, Convert.ToInt64(value, CultureInfo.InvariantCulture));
        }

        public async ValueTask StageValueAsync(string value, CancellationToken ct = default)
        {
            await using var command =
                CreateCommand(
                    $"INSERT INTO {accountsTable} (identity, balance, label) VALUES (@identity, 0, @label) ON CONFLICT (identity) DO UPDATE SET label = EXCLUDED.label");
            Bind(command, ("identity", CurrentProjectionKey + "probe"), ("label", value));
            _ = await command.ExecuteNonQueryAsync(ct);
        }

        public async ValueTask<string?> ReadWriteModeAsync(CancellationToken ct = default)
        {
            await using var command = CreateCommand("SELECT current_setting('cassie.projection_write_mode')");
            return await command.ExecuteScalarAsync(ct) as string;
        }

        public async ValueTask<long> ReadBackendIdAsync(CancellationToken ct = default)
        {
            await using var command = CreateCommand("SELECT pg_backend_pid()");
            return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }

        public async ValueTask<string?> ReadValueAsync(CheckpointIdentity identity, CancellationToken ct = default)
        {
            await using var read = await OpenReadAsync(ct);
            await using var command =
                read.CreateCommand($"SELECT label FROM {accountsTable} WHERE identity = @identity");
            Bind(command, ("identity", GetProjectionKey(identity) + "probe"));
            return await command.ExecuteScalarAsync(ct) as string;
        }

        public async ValueTask<IAsyncDisposable> OpenReopenedReadAsync()
        {
            var read = await OpenReadAsync();
            await using var command = read.CreateCommand("SELECT 1");
            await command.Connection!.CloseAsync();
            await command.Connection.OpenAsync();
            return read;
        }

        public ValueTask FailNextCommitAsync(CancellationToken ct = default)
        {
            _failCommit = true;
            return ValueTask.CompletedTask;
        }

        static void Bind(System.Data.Common.DbCommand command, params (string Name, object Value)[] parameters)
        {
            foreach (var parameter in parameters)
            {
                _ = command.Parameters.Add(new CassieParameter
                { ParameterName = parameter.Name, Value = parameter.Value });
            }
        }

        sealed class ObservedBatch(IProjectionBatch batch, AccountRepository repository)
            : IProjectionBatch, IProjectionCommitEvidence
        {
            public ProjectionCommitOutcome CommitOutcome =>
                ((IProjectionCommitEvidence)batch).CommitOutcome;

            public async ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
            {
                if (repository._failCommit)
                    throw new IOException("Injected before commit.");

                await batch.CommitAsync(checkpoint, ct);
                repository._onCommitted?.Invoke();
            }

            public ValueTask DisposeAsync() => batch.DisposeAsync();
        }
    }

    sealed class Probe(Database database) : IProjectionStoreConformanceProbe
    {
        public CheckpointIdentity LiveIdentity { get; } = Identity("conformance");

        public CheckpointIdentity RebuildIdentity { get; } = new("AccountProjector",
            EventStreamPattern.ForPattern("conformance", "accounts"), "candidate");

        public ValueTask ResetAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

        public ValueTask<IProjectionStoreConformanceSession> OpenSessionAsync(CancellationToken ct = default) =>
            ValueTask.FromResult<IProjectionStoreConformanceSession>(new AccountRepository(database));
    }
}
