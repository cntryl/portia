// The fault gate wraps a concrete Cassie store so the native write and commit still run.
#pragma warning disable PORTIA112
using System.Data.Common;
using System.Diagnostics;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using Cntryl.Cassie;
using Cntryl.Cassie.Connection;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Images;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

public sealed partial class CassieProjectionIntegrationTests
{
    /// <summary>Recovers native rows, checkpoint, and source proof together after a Cassie process crash.</summary>
    /// <param name="commitBeforeCrash">Whether the batch has committed before the worker loses the result.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRecoverProjectionGivenCassieProcessCrash(bool commitBeforeCrash)
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        const int cassiePort = 5432;
        const string checkpoints = "restart_checkpoints";
        var password = Guid.NewGuid().ToString("N");
        var image = Environment.GetEnvironmentVariable("CASSIE_TEST_IMAGE") ?? "ghcr.io/cntryl/cassie:latest";
        await using var volume = new VolumeBuilder().Build();
        await volume.CreateAsync(ct);
        await using var database = new ContainerBuilder(image)
            .WithImagePullPolicy(image.EndsWith(":latest", StringComparison.Ordinal) ? PullPolicy.Always : PullPolicy.Missing)
            .WithVolumeMount(volume, "/data/cassie")
            .WithEnvironment("CASSIE_STORAGE_MODE", "local")
            .WithEnvironment("CASSIE_STORAGE_PATH", "/data/cassie")
            .WithEnvironment("CASSIE_ROOT_PASSWORD", password)
            .WithEnvironment("CASSIE_ALLOW_INSECURE_NON_LOOPBACK_LISTEN", "1")
            .WithPortBinding(cassiePort, true)
            .WithCreateParameterModifier(parameters =>
            {
                parameters.HostConfig ??= new HostConfig();
                parameters.HostConfig.PortBindings ??= new Dictionary<string, IList<PortBinding>>(StringComparer.Ordinal);
                parameters.HostConfig.PortBindings[$"{cassiePort}/tcp"] = [new PortBinding { HostIP = "127.0.0.1", HostPort = "" }];
            })
            .WithWaitStrategy(Wait.ForUnixContainer().UntilExternalTcpPortIsAvailable(cassiePort))
            .Build();
        await StartDatabaseAsync();
        await using var fitz = await broker.CreateClientAsync();
        var events = new FitzEventStore(fitz.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueIncremented>(1, "test.value.incremented")));
        var stream = new EventStreamAddress("cassie-crash-" + Uuid.CreateVersion4(), "accounts", "one");
        var pattern = EventStreamPattern.ForPattern(stream.Realm, stream.Area);
        var serving = CheckpointIdentity.ForVersion("ServingAccounts", pattern, 1);
        var candidate = CheckpointIdentity.ForVersion("CandidateAccounts", pattern, 2);
        const string servingTable = "serving_accounts";
        const string candidateTable = "candidate_accounts";
        var account = Uuid.CreateVersion4();
        await events.AppendAsync(stream, 0,
            [DomainEventSeed.Attach(new ValueIncremented(500), account, 1)], ct);
        var opening = (await events.ReadRecordAsync(stream, 0, ct))!;
        var servingCheckpoint = new ProjectionCheckpoint(await events.GetTailCursorAsync(pattern, ct));
        var expectedServing = new RestartSnapshot(new RestartBalance(500, 1), servingCheckpoint, DomainEventPosition.FromRecord(opening));

        using (var servingHost = BuildWorker(serving, servingTable))
        {
            await servingHost.StartAsync(ct);
            Assert.Equal(expectedServing.Model, await WaitForVisibleAsync(serving, servingTable));
            await servingHost.StopAsync(ct);
        }

        // Publish a known durable serving baseline before injecting a crash into the separate candidate.
        await database.StopAsync(ct);
        await StartDatabaseAsync();
        var servingBaseline = await ReadVisibleAsync(serving, servingTable);
        Assert.True(servingBaseline.IsSuccess, "The serving model must survive the baseline database restart.");
        Assert.Equal(expectedServing.Model, servingBaseline.Value);
        await events.AppendAsync(stream, 1,
            [DomainEventSeed.Attach(new ValueIncremented(125), account, 2)], ct);
        var last = (await events.ReadRecordAsync(stream, 1, ct))!;
        var target = new ProjectionCheckpoint(await events.GetTailCursorAsync(pattern, ct));
        var expectedCandidate = new RestartSnapshot(new RestartBalance(625, 2), target, DomainEventPosition.FromRecord(last));
        var empty = new RestartSnapshot(null, ProjectionCheckpoint.Start, null);
        var gate = new RestartCommitGate(commitBeforeCrash);

        // Act
        var (attempted, beforeCrash, visibleBeforeCrash, candidateBeforeCrash, error) = await CrashCandidateAsync();
        await StartDatabaseAsync();

        var recovered = await ReadCommittedAsync(candidate, candidateTable);
        var visibleAfterCrash = await ReadVisibleAsync(serving, servingTable);
        var candidateAfterCrash = await ReadVisibleAsync(candidate, candidateTable);
        var recoveryWrites = 0;
        using var replacementHost = BuildWorker(candidate, candidateTable, onWrite: () => Interlocked.Increment(ref recoveryWrites));
        await replacementHost.StartAsync(ct);
        var activated = await WaitForVisibleAsync(candidate, candidateTable);
        await replacementHost.StopAsync(ct);

        // Assert
        Assert.Equal(target, attempted);
        Assert.Equal(commitBeforeCrash ? expectedCandidate : empty, beforeCrash);
        Assert.Equal(expectedServing.Model, visibleBeforeCrash.Value);
        Assert.Equal(expectedServing.Model, visibleAfterCrash.Value);
        Assert.Equal(RequestErrorKind.Unavailable, candidateBeforeCrash.Error?.Kind);
        Assert.True(candidateBeforeCrash.Error?.IsTransient);
        Assert.Equal(RequestErrorKind.Unavailable, candidateAfterCrash.Error?.Kind);
        Assert.True(candidateAfterCrash.Error?.IsTransient);
        var failure = Assert.IsType<ProcessorFailureException>(Assert.IsType<WorkloadFailureException>(error).InnerException);
        Assert.Equal(ProcessorFailureStage.Committing, failure.Stage);
        Assert.Equal(commitBeforeCrash, failure.CommitOutcomeUnknown);
        // Cassie acknowledges buffered WAL. A crash can lose an acknowledged batch, but all three parts recover together.
        Assert.Equal(recovered.Checkpoint == target && commitBeforeCrash ? expectedCandidate : empty, recovered);
        Assert.Equal(recovered.Checkpoint == target ? 0 : 2, Volatile.Read(ref recoveryWrites));
        Assert.Equal(expectedCandidate.Model, activated);
        Assert.Equal(expectedCandidate, await ReadCommittedAsync(candidate, candidateTable));
        Assert.Equal(expectedServing, await ReadCommittedAsync(serving, servingTable));
        Assert.Equal(expectedServing.Model, (await ReadVisibleAsync(serving, servingTable)).Value);
        var imageId = (await DockerAsync(ct, "inspect", "--format", "{{.Image}}", database.Id)).Trim();
        var imageEvidence = (await DockerAsync(ct, "image", "inspect", "--format",
            "{{json .RepoDigests}} {{index .Config.Labels \"org.opencontainers.image.revision\"}}", imageId)).Trim();
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"Commit reached Cassie before crash={commitBeforeCrash}, candidate survived={recovered.Checkpoint == target}, "
            + $"recovery writes={recoveryWrites}. Cassie image {imageId} {imageEvidence}. "
            + $"Portia {Revision<CassieProjectionStore>()}, Cassie client {Revision<CassieDataSource>()}, {RuntimeInformation.FrameworkDescription}.");

        string ConnectionString() => $"Host={database.Hostname};Port={database.GetMappedPublicPort(cassiePort)};"
            + $"Database=postgres;Username=root;Password={password};SSL Mode=Disable;Pooling=false";

        async ValueTask<(ProjectionCheckpoint, RestartSnapshot, Result<RestartBalance?>, Result<RestartBalance?>, Exception?)> CrashCandidateAsync()
        {
            using var interruptedHost = BuildWorker(candidate, candidateTable, gate);
            var worker = interruptedHost.Services.GetServices<IHostedService>().OfType<BackgroundService>().Single();
            await interruptedHost.StartAsync(ct);
            var checkpoint = await gate.Reached.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            var committed = await ReadCommittedAsync(candidate, candidateTable);
            var servingResult = await ReadVisibleAsync(serving, servingTable);
            var candidateResult = await ReadVisibleAsync(candidate, candidateTable);
            _ = await DockerAsync(ct, "kill", "--signal", "KILL", database.Id);
            gate.ReportFailure.SetResult();
            var failure = await Record.ExceptionAsync(() => worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(15), ct));
            return (checkpoint, committed, servingResult, candidateResult, failure);
        }

        async ValueTask StartDatabaseAsync()
        {
            await database.StartAsync(ct);
            await using var source = new CassieDataSource(ConnectionString());

            while (true)
            {
                try
                {
                    await using var connection = await source.OpenConnectionAsync(ct);
                    await using var command = connection.CreateCommand();
                    command.CommandText = "SELECT 1";
                    _ = await command.ExecuteScalarAsync(ct);
                    return;
                }
                catch (Exception failure) when (failure is IOException or SocketException or TimeoutException or CassieException { IsTransient: true })
                {
                    await Task.Delay(50, ct);
                }
            }
        }

        IHost BuildWorker(CheckpointIdentity identity, string table, RestartCommitGate? interruption = null, Action? onWrite = null)
        {
            var builder = Host.CreateApplicationBuilder();
            _ = builder.Services.AddSingleton<IDomainEventReader>(events);
            _ = builder.Services.AddScoped(scope => new RestartRepository(scope.GetRequiredService<CassieProjectionDatabase>(),
                identity, table, interruption));

            if (onWrite is not null)
                _ = builder.Services.AddSingleton(onWrite);

            _ = builder.Services.AddPortia().AddCassie(ConnectionString(), checkpoints)
                .AddProjector<RestartProjector, RestartRepository>(identity, options =>
                {
                    options.FailureAttemptLimit = 1;
                    options.PollInterval = TimeSpan.FromMilliseconds(50);
                })
                .AddWorkers().UseSingleProcessWorkloads();
            return builder.Build();
        }

        async ValueTask<RestartBalance?> WaitForVisibleAsync(CheckpointIdentity identity, string table)
        {
            while (true)
            {
                var result = await ReadVisibleAsync(identity, table);

                if (result.IsSuccess)
                    return result.Value;

                await Task.Delay(25, ct);
            }
        }

        async ValueTask<Result<RestartBalance?>> ReadVisibleAsync(CheckpointIdentity identity, string table)
        {
            await using var source = new CassieDataSource(ConnectionString());
            using var persistence = new CassieProjectionDatabase(source, checkpoints);
            await using var repository = new RestartRepository(persistence, identity, table);
            return await repository.ReadAsync(ct);
        }

        async ValueTask<RestartSnapshot> ReadCommittedAsync(CheckpointIdentity identity, string table)
        {
            await using var source = new CassieDataSource(ConnectionString());
            using var persistence = new CassieProjectionDatabase(source, checkpoints);
            await using var repository = new RestartRepository(persistence, identity, table);
            var checkpoint = await repository.LoadCheckpointAsync(identity, ct);
            var proof = await ((IProjectionSourceStore)repository).ReadCheckpointSourceAsync(new ProjectionBatchContext(identity, checkpoint), ct);
            var model = await repository.ReadCommittedAsync(ct);
            return new RestartSnapshot(model, checkpoint, proof);
        }
    }

    static string Revision<T>() => typeof(T).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(T).Assembly.GetName().Version?.ToString() ?? "unknown";

    static async Task<string> DockerAsync(CancellationToken ct, params string[] arguments)
    {
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };

        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Docker did not start.");
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var errors = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Docker {arguments[0]} failed: {await errors}");

        return await output;
    }

    internal sealed record RestartBalance(long Cents, long Applied);

    sealed record RestartSnapshot(RestartBalance? Model, ProjectionCheckpoint Checkpoint, DomainEventPosition? Source);

    internal sealed class RestartCommitGate(bool commitBeforeCrash)
    {
        internal TaskCompletionSource<ProjectionCheckpoint> Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReportFailure { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal IProjectionBatch Observe(IProjectionBatch batch) => new InterruptedBatch(batch, this, commitBeforeCrash);

        sealed class InterruptedBatch(IProjectionBatch native, RestartCommitGate gate, bool commitBeforeCrash)
            : IProjectionBatch, IProjectionCommitEvidence
        {
            public ProjectionCommitOutcome CommitOutcome => commitBeforeCrash
                ? ProjectionCommitOutcome.Unconfirmed : ProjectionCommitOutcome.NotCommitted;

            public async ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
            {
                if (commitBeforeCrash)
                    await native.CommitAsync(checkpoint, ct);

                gate.Reached.SetResult(checkpoint);
                await gate.ReportFailure.Task.WaitAsync(ct);
                throw new IOException("The projection process lost the Cassie batch result.");
            }

            public ValueTask DisposeAsync() => native.DisposeAsync();
        }
    }

    internal sealed class RestartProjector(RestartRepository repository, Action? onWrite = null) : IProjectorHandler<ValueIncremented>
    {
        public async ValueTask<Result> HandleAsync(IProjectorContext<ValueIncremented> context, CancellationToken ct)
        {
            await repository.IncrementAsync(context.Trigger.Amount, ct);
            onWrite?.Invoke();
            return Result.Success;
        }
    }

    internal sealed class RestartRepository(
        CassieProjectionDatabase persistence,
        CheckpointIdentity identity,
        string table,
        RestartCommitGate? interruption = null
    ) : CassieProjectionStore(persistence, identity, identity.Version!.Value, [table],
            (schema, ct) => InitializeAsync(schema, table, ct)), IProjectionStore
    {
        readonly CassieDataSource _source = persistence.DataSource;
        string Select => $"SELECT balance, applied FROM {table} WHERE identity = @identity";

        async ValueTask<IProjectionBatch> IProjectionStore.BeginAsync(ProjectionBatchContext context, CancellationToken ct)
        {
            var batch = await base.BeginAsync(context, ct);
            return interruption?.Observe(batch) ?? batch;
        }

        internal async ValueTask IncrementAsync(long amount, CancellationToken ct)
        {
            await using var command = CreateCommand(
                $"INSERT INTO {table} (identity, balance, applied) VALUES (@identity, @amount, 1) ON CONFLICT (identity) "
                + $"DO UPDATE SET balance = {table}.balance + EXCLUDED.balance, applied = {table}.applied + EXCLUDED.applied");
            BindParameter(command, "identity", CurrentProjectionKey);
            BindParameter(command, "amount", amount);
            _ = await command.ExecuteNonQueryAsync(ct);
        }

        internal ValueTask<Result<RestartBalance?>> ReadAsync(CancellationToken ct) =>
            ReadVersionedAsync((read, token) => ReadBalanceAsync(read.CreateCommand(Select), token), ct);

        internal async ValueTask<RestartBalance?> ReadCommittedAsync(CancellationToken ct)
        {
            await using var connection = await _source.OpenConnectionAsync(ct);
            var command = connection.CreateCommand();
            command.CommandText = Select;

            try
            {
                return await ReadBalanceAsync(command, ct);
            }
            catch (CassieException error) when (error.SqlState == "42P01")
            {
                return null;
            }
        }

        async ValueTask<RestartBalance?> ReadBalanceAsync(DbCommand command, CancellationToken ct)
        {
            await using var owned = command;
            BindParameter(command, "identity", GetProjectionKey(VersionedIdentity));
            await using var rows = await command.ExecuteReaderAsync(ct);
            return await rows.ReadAsync(ct) ? new RestartBalance(rows.GetInt64(0), rows.GetInt64(1)) : null;
        }

        static async ValueTask InitializeAsync(CassieProjectionSchema schema, string table, CancellationToken ct)
        {
            await using var command = schema.CreateCommand($"CREATE TABLE {table} (identity TEXT PRIMARY KEY, balance BIGINT NOT NULL, applied BIGINT NOT NULL)");
            _ = await command.ExecuteNonQueryAsync(ct);
        }

        static void BindParameter(DbCommand command, string name, object value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            _ = command.Parameters.Add(parameter);
        }
    }
}
