using System.Diagnostics;
using System.Net;

namespace Cntryl.Portia;

/// <summary>Tests real process termination and broker recreation using an isolated persistent volume.</summary>
[Trait("Category", "DurabilityIntegration")]
public sealed partial class OperationalDurabilityIntegrationTests : IAsyncLifetime
{
    // Deliberately track latest: a Fitz regression must fail durability tests.
    static readonly string Image = Environment.GetEnvironmentVariable("FITZ_TEST_IMAGE") is { Length: > 0 } image
        ? image
        : "ghcr.io/cntryl/fitz:latest";
    const string Route = "kv://qualification/portia/checkpoints";
    const int StorageLeaseSeconds = 30;
    const string BaselineRevision = "20fdeebe9b9bf840a77e83830ac9c4c8236e650d";

    static readonly OperationalTarget Target = new("durability-reactor", "stream://portia-durability/source/*",
        OperationalScope.Global);

    readonly string _name = "portia-operations-test-" + Guid.NewGuid().ToString("N");

    readonly string _directory =
        Path.Combine(Path.GetTempPath(), "portia-operations-test-" + Guid.NewGuid().ToString("N"));

    readonly List<Process> _children = [];
    Uri _endpoint = null!;

    /// <summary>Creates only this test's volume and broker.</summary>
    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_directory);

        if (Image.EndsWith(":latest", StringComparison.Ordinal))
            _ = await DockerAsync("pull", Image);

        _ = await DockerAsync("volume", "create", _name);
        await StartBrokerAsync();
    }

    /// <summary>Releases this test's processes, broker, and volume even after an assertion fails.</summary>
    public async ValueTask DisposeAsync()
    {
        foreach (var child in _children)
        {
            if (!child.HasExited)
                child.Kill(entireProcessTree: true);

            await child.WaitForExitAsync();
            child.Dispose();
        }

        _ = await DockerAsync("rm", "--force", "--volumes", _name);
        _ = await DockerAsync("volume", "rm", _name);
        Directory.Delete(_directory, recursive: true);
    }

    /// <summary>Failure and interrupted-attempt evidence survive hard termination; replay does not duplicate an earlier effect.</summary>
    [Fact]
    public async Task ShouldRecoverWithoutDuplicatingEffectsGivenWorkerKillAndBrokerRecreation()
    {
        // Arrange
        await using (var client = await ConnectAsync())
            await AppendSourceAsync(Events(client), TestContext.Current.CancellationToken);

        var failed = await StartWorkerAsync("blocked");
        Guid failedAttempt;

        // Act
        Guid failedOwner;

        // Assert
        await using (var client = await ConnectAsync())
        {
            var state = (await new FitzOperationalStore(client.Kv, Route).ReadAsync(Target, TestContext.Current.CancellationToken))!;
            failedAttempt = Assert.Single(state.Attempts).Id;
            failedOwner = state.OwnerSession;
            Assert.NotNull(state.Block);
            Assert.Equal(2, state.Attempts[0].Sources.Count);
            Assert.Single(await ReadAsync(Events(client), "effects"));
        }

        await KillAsync(failed);
        await RecreateBrokerAsync();
        await using (var client = await ConnectAsync())
        {
            var journal = new FitzOperationalStore(client.Kv, Route);
            var persisted = (await journal.ReadAsync(Target, TestContext.Current.CancellationToken))!;
            Assert.NotNull(persisted.Block);
            Assert.Equal(failedOwner, persisted.OwnerSession);
            Assert.Equal(failedAttempt, Assert.Single(persisted.Attempts).Id);
            Assert.Equal(ProjectionCheckpoint.Start, await journal.LoadAsync(Target.Identity, TestContext.Current.CancellationToken));
            Assert.Single(await ReadAsync(Events(client), "effects"));
        }

        // This process approves and queues the exact persisted plan. It is killed inside the
        // first replayed handler after the durable start and after observing the earlier effect.
        var interrupted = await StartWorkerAsync("crash", arguments: [failedOwner.ToString()]);
        await KillAsync(interrupted);
        await RecreateBrokerAsync();
        _ = await StartWorkerAsync("recover");
        await using (var client = await ConnectAsync())
        {
            var journal = new FitzOperationalStore(client.Kv, Route);
            var state = (await journal.ReadAsync(Target, TestContext.Current.CancellationToken))!;
            Assert.Null(state.Block);
            Assert.Equal(3, state.Attempts.Count);
            Assert.Equal("failed", state.Attempts.Single(a => a.Id == failedAttempt).Outcome);
            Assert.Single(state.Attempts, a => a.Outcome == "interrupted");
            var committed = Assert.Single(state.Attempts, a => a.Outcome == "committed");
            Assert.Equal(3, state.Attempts.Select(a => a.OwnerSession).Distinct().Count());
            Assert.Equal(state.Attempts[0].Sources, committed.Sources);
            var source = await ReadAsync(Events(client), "source");
            var checkpoint = await journal.LoadAsync(Target.Identity, TestContext.Current.CancellationToken);
            Assert.Equal(source[^1].NextCursor, checkpoint.Cursor);
            var effects = await ReadAsync(Events(client), "effects");
            Assert.Equal(2, effects.Count);
            Assert.Equal(2, effects.Select(e => e.Event.Metadata.EventId).Distinct().Count());
            Assert.Equal([1, 2], effects.Select(e => ((ValueChanged)e.Event).Value));
            var repair = Assert.Single(state.Repairs);
            var api = new PortiaOperations(TestOperationalAuthorizer.Configuration(), journal, new OperationalOptions(),
                new EmptyApplicationTopology(), new TestOperationalAuthorizer(), null);
            Assert.Equal("indeterminate",
                (await api.VerifyRepairAsync(TestOperationalAuthorizer.AdministratorActor(), Target, repair.PlanId, TestContext.Current.CancellationToken))
                .Status);
            Assert.Empty(await api.ListIssuesAsync(TestOperationalAuthorizer.AdministratorActor(),
                OperationalScope.Global, TestContext.Current.CancellationToken));
        }
    }

    /// <summary>A new owner replays an interrupted ordinary attempt using its original sources and effect identities.</summary>
    [Fact]
    public async Task ShouldReplayWithoutRepairGivenAnUncleanStopDuringAnOrdinaryAttempt()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync();
        var events = Events(client);
        var journal = new FitzOperationalStore(client.Kv, Route);
        await AppendSourceAsync(events, ct);
        var owner = await StartWorkerAsync("interrupt");
        var before = await journal.ReadAsync(Target, ct);
        var checkpointBefore = await journal.LoadAsync(Target.Identity, ct);
        var effectsBefore = await ReadAsync(events, "effects");

        // Act
        owner.Kill(entireProcessTree: true);
        await owner.WaitForExitAsync(ct);
        _ = await StartWorkerAsync("recover");
        var after = await journal.ReadAsync(Target, ct);
        var checkpointAfter = await journal.LoadAsync(Target.Identity, ct);
        var sources = await ReadAsync(events, "source");
        var effectsAfter = await ReadAsync(events, "effects");

        // Assert
        Assert.NotEqual(0, owner.ExitCode);
        var original = Assert.IsType<OperationalProcessorState>(before);
        Assert.Null(original.Block);
        var started = Assert.Single(original.Attempts);
        Assert.Equal(OperationalAttemptOutcomes.Running, started.Outcome);
        Assert.Equal(ProjectionCheckpoint.Start, checkpointBefore);
        var effect = Assert.Single(effectsBefore);

        var recovered = Assert.IsType<OperationalProcessorState>(after);
        Assert.NotEqual(original.OwnerSession, recovered.OwnerSession);
        Assert.Null(recovered.Block);
        Assert.Empty(recovered.Repairs);
        Assert.Equal(2, recovered.Attempts.Count);
        Assert.Equal(OperationalAttemptOutcomes.Interrupted, recovered.Attempts.Single(attempt => attempt.Id == started.Id).Outcome);
        var committed = Assert.Single(recovered.Attempts, attempt => attempt.Outcome == OperationalAttemptOutcomes.Committed);
        Assert.Equal(started.Sources, committed.Sources);
        Assert.Equal(recovered.OwnerSession, committed.OwnerSession);
        Assert.Equal(sources.Select(source => source.Event.Metadata.EventId.ToString()),
            committed.Trace.Where(entry => entry.Kind == "handler-source").Select(entry => entry.Identity));
        Assert.Equal(sources[^1].NextCursor, checkpointAfter.Cursor);
        Assert.Equal([1, 2], effectsAfter.Select(record => ((ValueChanged)record.Event).Value));
        Assert.Equal(effect.Event.Metadata.EventId, effectsAfter[0].Event.Metadata.EventId);
    }

    /// <summary>Whether an instrumented v0.24.10 worker is available for the mixed-version test.</summary>
    public static bool HasBaselineWorker => Environment.GetEnvironmentVariable("PORTIA_MIXED_BASELINE_WORKER") is not null;

    /// <summary>A peer from either version resumes the committed cursor when its predecessor never received the reply.</summary>
    [Theory(Skip = "Build the v0.24.10 worker fixture and set PORTIA_MIXED_BASELINE_WORKER.", SkipUnless = nameof(HasBaselineWorker))]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task ShouldResumeCommittedProgressGivenLostAcknowledgementAcrossWorkerVersions(
        bool journaled,
        bool baselineFirst
    )
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var baselineWorker = Path.GetFullPath(Environment.GetEnvironmentVariable("PORTIA_MIXED_BASELINE_WORKER")!);
        var currentWorker = LocalWorkerAssembly();
        var currentVersion = typeof(PortiaBuilder).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        Assert.True(File.Exists(baselineWorker), $"The baseline worker does not exist: {baselineWorker}");
        Assert.NotEqual(currentWorker, baselineWorker);
        var checkpointMode = journaled ? "journal" : "standalone";
        var originalWorker = baselineFirst ? baselineWorker : currentWorker;
        var successorWorker = baselineFirst ? currentWorker : baselineWorker;
        await using var client = await ConnectAsync();
        var events = Events(client);
        var aggregate = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("portia-durability", "source", aggregate.ToString());
        var first = DomainEventSeed.Attach(new ValueChanged(1), aggregate, 1);
        var second = DomainEventSeed.Attach(new ValueChanged(2), aggregate, 2);
        await events.AppendAsync(stream, 0, [first], ct);
        var initialTail = new ProjectionCheckpoint(await events.GetTailCursorAsync(Target.Identity.Pattern, ct));
        var journal = new FitzOperationalStore(client.Kv, Route);
        var standalone = new FitzKvCheckpointStore(client.Kv, Route, KvDurability.Sync);
        IProjectionCheckpointStore checkpoints = journaled ? journal : standalone;
        var original = await StartWorkerAsync("hold-completion", originalWorker, checkpointMode);
        var originalEvidence = await File.ReadAllLinesAsync(Path.Combine(_directory, "hold-completion"), ct);
        var committedBeforeLoss = await checkpoints.LoadAsync(Target.Identity, ct);
        var originalJournal = journaled ? await journal.ReadAsync(Target, ct) : null;
        var originalEffects = await ReadAsync(events, "effects");

        // Act
        await KillAsync(original);
        await events.AppendAsync(stream, 1, [second], ct);
        _ = await StartWorkerAsync("resume-completion", successorWorker, checkpointMode);
        var recovery = await File.ReadAllLinesAsync(Path.Combine(_directory, "resume-completion"), ct);
        var committedAfterLoss = await checkpoints.LoadAsync(Target.Identity, ct);
        var finalTail = new ProjectionCheckpoint(await events.GetTailCursorAsync(Target.Identity.Pattern, ct));
        var successorJournal = journaled ? await journal.ReadAsync(Target, ct) : null;
        var effects = await ReadAsync(events, "effects");
        bool? staleJournalWrite = null;
        Exception? staleCheckpointError = null;

        if (originalJournal is { } priorOwner && successorJournal is { } current)
        {
            staleJournalWrite = await journal.CompareExchangeAsync(current with { Revision = current.Revision + 1 },
                current.Revision, priorOwner.OwnerSession, ct);
        }
        else if (!journaled)
        {
            var conditional = (IConditionalProjectionCheckpointStore)standalone;
            staleCheckpointError = await Record.ExceptionAsync(() =>
                conditional.SaveAsync(Target.Identity, initialTail, initialTail, ct).AsTask());
        }

        var checkpointAfterFence = await checkpoints.LoadAsync(Target.Identity, ct);
        var journalAfterFence = journaled ? await journal.ReadAsync(Target, ct) : null;

        // Assert
        Assert.Equal("completion committed", originalEvidence[0]);
        Assert.Equal(initialTail, committedBeforeLoss);
        Assert.Equal("ready", recovery[0]);
        Assert.EndsWith("+" + BaselineRevision, baselineFirst ? originalEvidence[1] : recovery[1], StringComparison.Ordinal);
        Assert.Equal(currentVersion, baselineFirst ? recovery[1] : originalEvidence[1]);
        Assert.Equal(finalTail, committedAfterLoss);
        Assert.Equal(committedAfterLoss, checkpointAfterFence);
        var identity = new ReactionEffectIdentity(Target.Processor, new WorkloadIdentity(Target.Processor));
        var expectedFirstEffect = identity.Create(first.Metadata.EventId, "effect");
        var expectedSecondEffect = identity.Create(second.Metadata.EventId, "effect");
        Assert.Equal(expectedFirstEffect, Assert.Single(originalEffects).Event.Metadata.EventId);
        Assert.Equal([expectedFirstEffect, expectedSecondEffect], effects.Select(record => record.Event.Metadata.EventId));
        Assert.Equal([1, 2], effects.Select(record => ((ValueChanged)record.Event).Value));

        if (journaled)
        {
            var prior = Assert.IsType<OperationalProcessorState>(originalJournal);
            var resumed = Assert.IsType<OperationalProcessorState>(successorJournal);
            Assert.False(staleJournalWrite);
            Assert.Equivalent(resumed, journalAfterFence, strict: true);
            Assert.NotEqual(prior.OwnerSession, resumed.OwnerSession);
            Assert.Null(resumed.Block);
            var firstAttempt = Assert.Single(prior.Attempts);
            Assert.Equal(OperationalAttemptOutcomes.Committed, firstAttempt.Outcome);
            Assert.Collection(resumed.Attempts,
                attempt => Assert.Equivalent(firstAttempt, attempt, strict: true),
                attempt =>
                {
                    Assert.Equal(resumed.OwnerSession, attempt.OwnerSession);
                    Assert.Equal(OperationalAttemptOutcomes.Committed, attempt.Outcome);
                    Assert.Equal(second.Metadata.EventId.ToString(), Assert.Single(attempt.Sources).EventId);
                });
        }
        else
        {
            Assert.IsType<ProjectionConcurrencyException>(staleCheckpointError);
        }
    }

    static async Task AppendSourceAsync(FitzEventStore events, CancellationToken ct)
    {
        var aggregate = Uuid.CreateVersion4();
        DomainEvent[] source = [new ValueChanged(1), new ValueChanged(2)];

        for (var i = 0; i < source.Length; i++)
        {
            source[i].AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), aggregate, (ulong)i + 1,
                DateTimeOffset.UtcNow));
        }

        await events.AppendAsync(new EventStreamAddress("portia-durability", "source", aggregate.ToString()), 0, source, ct);
    }

    static string LocalWorkerAssembly()
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        return Path.GetFullPath(
            $"../../../../../test/Portia.Operations.TestWorker/bin/{configuration}/net11.0/Portia.Operations.TestWorker.dll",
            AppContext.BaseDirectory);
    }

    async Task<Process> StartWorkerAsync(string mode, string? assembly = null, params string[] arguments)
    {
        var signal = Path.Combine(_directory, mode);
        var start = new ProcessStartInfo("dotnet")
        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(assembly ?? LocalWorkerAssembly());
        start.ArgumentList.Add(mode);
        start.ArgumentList.Add(signal);

        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        start.Environment["FITZ_TEST_ENDPOINT"] = _endpoint.ToString();
        var child = Process.Start(start)!;
        _children.Add(child);
        var output = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));

        while (!File.Exists(signal))
        {
            if (child.HasExited)
                Assert.Fail($"Worker exited before {mode}: {await output}\n{await error}");

            await Task.Delay(20, deadline.Token);
        }


        return child;
    }

    static async Task KillAsync(Process child)
    {
        Assert.False(child.HasExited);
        child.Kill(entireProcessTree: true);
        await child.WaitForExitAsync();
        Assert.NotEqual(0, child.ExitCode);
    }

    async Task RecreateBrokerAsync()
    {
        _ = await DockerAsync("kill", "--signal", "KILL", _name);
        _ = await DockerAsync("rm", "--volumes", _name);
        await StartBrokerAsync();
    }

    async Task StartBrokerAsync()
    {
        _ = await DockerAsync("run", "--detach", "--name", _name, "--init", "--publish", "127.0.0.1::4090",
            "--mount", $"source={_name},target=/data", "--env", "OTEL_ENABLED=false",
            "--env", "FITZ_ADMIN_AUTH_MODE=open",
            "--env", "FITZ_AUTH_REQUIRED=false", "--env", "FITZ_HTTP_PORT=4090", "--env", "FITZ_STORAGE_MODE=local",
            "--env", "FITZ_STORAGE_PATH=/data", "--env", $"FITZ_STORAGE_LEASE_TTL_SECS={StorageLeaseSeconds}",
            "--env", "FITZ_TCP_ENABLED=false", Image);
        var binding = (await DockerAsync("port", _name, "4090/tcp")).Trim();
        _endpoint = new Uri($"ws://{IPEndPoint.Parse(binding)}/ws");
        // A killed broker cannot release its persistent writer lease. Observe the real readiness
        // boundary after that configured lease expires; the ordinary client connect budget stays 20s.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(StorageLeaseSeconds + 20));
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var ready = new UriBuilder(_endpoint) { Scheme = "http", Port = _endpoint.Port, Path = "/readyz" }.Uri;

        try
        {
            while (true)
            {
                try
                {
                    using var response = await http.GetAsync(ready, deadline.Token);

                    if (response.IsSuccessStatusCode)
                        return;
                }
                catch (HttpRequestException)
                {
                }
                catch (TaskCanceledException) when (!deadline.IsCancellationRequested)
                {
                }

                await Task.Delay(100, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new InvalidOperationException("Qualification broker did not become ready: "
                                                + await DockerAsync("inspect", "--format", "{{json .State}}", _name)
                                                + await DockerAsync("logs", _name));
        }
    }

    async Task<FitzClient> ConnectAsync()
    {
        var client = new FitzClient(new ClientConfig(_endpoint));

        try
        {
            await client.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(20)));
            return client;
        }
        catch (Exception ex)
        {
            await client.DisposeAsync();
            throw new InvalidOperationException("Qualification broker failed to become ready: "
                                                + await DockerAsync("inspect", "--format", "{{json .State}}", _name)
                                                + await DockerAsync("logs", _name), ex);
        }
    }

    static FitzEventStore Events(FitzClient client) => new(client.Stream, TestJson.DomainSerializer(
        new DomainEventTypeCatalog()
            .Register<ValueChanged>(1, "portia.durability.changed")));

    static async Task<List<DomainEventRecord>> ReadAsync(FitzEventStore events, string area)
    {
        var records = new List<DomainEventRecord>();

        await foreach (var record in events.ReadAsync(EventStreamPattern.ForPattern("portia-durability", area),
                           EventCursor.Start, default))
        {
            records.Add(record);
        }

        return records;
    }

    internal static async Task<string> DockerAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo("docker")
        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };

        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(process.ExitCode == 0, $"Docker {arguments[0]} failed: {await error}");
        var stdout = await output;
        return arguments[0] == "logs" ? stdout + await error : stdout;
    }
}
