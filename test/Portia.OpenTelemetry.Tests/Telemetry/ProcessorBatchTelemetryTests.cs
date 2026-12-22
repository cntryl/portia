using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>One span describes each processor batch that does work, and nothing describes an idle pass.</summary>
[Collection(TelemetryTestGroup.Name)]
public sealed class ProcessorBatchTelemetryTests
{
    static readonly EventStreamPattern Source = EventStreamPattern.ForPattern("test", "batches");
    static readonly ActivitySource Database = new("Shop.Database");

    readonly InMemoryEventStore _events = new();
    readonly Uuid _aggregate = Uuid.CreateVersion4();

    /// <summary>A committed batch carries its size, limits, stage times, lag, and outcome.</summary>
    /// <param name="runner">The processor-runner kind.</param>
    [Theory]
    [InlineData("projector")]
    [InlineData("reactor")]
    public async Task ShouldDescribeBatchGivenCommittedEvents(string runner)
    {
        // Arrange
        using var listener = Listen(out var activities);
        await AppendAsync(3);
        var options = new ProjectionRunOptions
        {
            MaxBatchSize = 8,
            ConfiguredBatchSize = 32,
            AdmissionWait = TimeSpan.FromSeconds(2)
        };

        // Act
        _ = await RunAsync(runner, Succeed, ProjectionCheckpoint.Start, options);

        // Assert
        var batch = Assert.Single(Batches(activities));
        Assert.Equal($"portia.processor.batch described-{runner}", batch.DisplayName);
        Assert.Equal(ActivityKind.Consumer, batch.Kind);
        Assert.Equal(ActivityStatusCode.Unset, batch.Status);
        string[] stages = runner == "projector" ? ["store_begin", "handler", "commit"] : ["handler", "commit"];
        Assert.Equal(
            [
                "portia.component.name", "portia.runner.name", "portia.processor.event.count",
                "portia.processor.batch.limit", "portia.processor.batch.configured_limit",
                "portia.processor.admission.duration", "portia.processor.source_read.duration",
                .. stages.Select(stage => $"portia.processor.{stage}.duration"),
                "portia.processor.lag", "portia.outcome"
            ],
            batch.TagObjects.Select(tag => tag.Key));
        Assert.Equal($"described-{runner}", batch.GetTagItem("portia.component.name"));
        Assert.Equal(runner, batch.GetTagItem("portia.runner.name"));
        Assert.Equal(3, batch.GetTagItem("portia.processor.event.count"));
        Assert.Equal(8, batch.GetTagItem("portia.processor.batch.limit"));
        Assert.Equal(32, batch.GetTagItem("portia.processor.batch.configured_limit"));
        Assert.Equal(2d, batch.GetTagItem("portia.processor.admission.duration"));
        Assert.InRange(Assert.IsType<double>(batch.GetTagItem("portia.processor.lag")), 0, 60);
        Assert.Equal("success", batch.GetTagItem("portia.outcome"));
    }

    /// <summary>Only the pass's first batch waited for admission.</summary>
    [Fact]
    public async Task ShouldReportAdmissionWaitOnceGivenSeveralBatchesInOnePass()
    {
        // Arrange
        using var listener = Listen(out var activities);
        await AppendAsync(5);
        var options = new ProjectionRunOptions { MaxBatchSize = 2, AdmissionWait = TimeSpan.FromSeconds(2) };

        // Act
        _ = await RunAsync("reactor", Succeed, ProjectionCheckpoint.Start, options);

        // Assert
        Assert.Equal([2, 2, 1], Batches(activities).Select(batch => batch.GetTagItem("portia.processor.event.count")));
        Assert.Equal([2d, null, null],
            Batches(activities).Select(batch => batch.GetTagItem("portia.processor.admission.duration")));
    }

    /// <summary>A pass that finds nothing to process creates no span.</summary>
    /// <param name="runner">The processor-runner kind.</param>
    [Theory]
    [InlineData("projector")]
    [InlineData("reactor")]
    public async Task ShouldCreateNoSpanGivenIdlePass(string runner)
    {
        // Arrange
        await AppendAsync(1);
        var tail = await RunAsync(runner, Succeed, ProjectionCheckpoint.Start);
        using var listener = Listen(out var activities);

        // Act
        _ = await RunAsync(runner, Succeed, tail);

        // Assert
        Assert.Empty(activities);
    }

    /// <summary>A failed batch ends in error without copying the failure's text into the trace.</summary>
    /// <param name="runner">The processor-runner kind.</param>
    [Theory]
    [InlineData("projector")]
    [InlineData("reactor")]
    public async Task ShouldEndInErrorWithoutDetailsGivenFailedBatch(string runner)
    {
        // Arrange
        const string detail = "private-account";
        using var listener = Listen(out var activities);
        await AppendAsync(1);

        // Act
        var error = await Record.ExceptionAsync(() => RunAsync(runner,
            static () => throw new InvalidOperationException(detail), ProjectionCheckpoint.Start));

        // Assert
        _ = Assert.IsType<ProcessorFailureException>(error);
        var batch = Assert.Single(Batches(activities));
        Assert.Equal(ActivityStatusCode.Error, batch.Status);
        Assert.Equal("fault", batch.GetTagItem("portia.outcome"));
        Assert.Equal("fault", batch.GetTagItem("error.type"));
        Assert.NotNull(batch.GetTagItem("portia.processor.handler.duration"));
        Assert.Null(batch.GetTagItem("portia.processor.commit.duration"));
        Assert.Empty(batch.Events);
        Assert.DoesNotContain(batch.TagObjects, tag => tag.Value?.ToString()?.Contains(detail, StringComparison.Ordinal) == true);
    }

    /// <summary>Work started by a handler belongs to its batch, which stays a root under an unrelated caller.</summary>
    [Fact]
    public async Task ShouldParentHandlerWorkAndStayRootGivenAmbientActivity()
    {
        // Arrange
        using var listener = Listen(out var activities);
        using var host = TestRequestBus.Create();
        await AppendAsync(1);
        using var caller = new Activity("unrelated-caller").SetIdFormat(ActivityIdFormat.W3C).Start();

        // Act
        _ = await RunAsync("reactor", async () =>
        {
            using (Database.StartActivity("shop.query"))
            {
            }

            _ = await new AggregateRepository(new InMemoryEventStore()).HydrateAsync(new TestAggregate(Uuid.CreateVersion4()));
            return await host.Bus.SendAsync(new TelemetrySuccessAction(), RequestActor.System);
        }, ProjectionCheckpoint.Start);

        // Assert
        var batch = Assert.Single(Batches(activities));
        Assert.Equal(default, batch.ParentSpanId);
        Assert.NotEqual(caller.TraceId, batch.TraceId);
        Assert.Same(caller, Activity.Current);
        var children = activities.Where(activity => activity != batch).ToArray();
        Assert.Equal(["portia.aggregate.load TestAggregate", PortiaTelemetry.ExecuteActivityName, "shop.query"],
            children.Select(activity => activity.OperationName).Order(StringComparer.Ordinal));
        Assert.All(children, activity => Assert.Equal(batch.SpanId, activity.ParentSpanId));
    }

    /// <summary>Links cover each distinct source trace up to a limit, and count the rest.</summary>
    [Fact]
    public async Task ShouldLinkDistinctSourcesUpToLimitGivenManyTraces()
    {
        // Arrange
        using var listener = Listen(out var activities);
        var traces = Enumerable.Range(0, 40).Select(_ => new ActivityContext(ActivityTraceId.CreateRandom(),
            ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded)).ToArray();
        string?[] parents =
        [
            null, "not-a-trace",
            .. traces.SelectMany(trace => Enumerable.Repeat($"00-{trace.TraceId}-{trace.SpanId}-01", 2))
        ];
        await AppendAsync(parents.Length, parents);

        // Act
        _ = await RunAsync("reactor", Succeed, ProjectionCheckpoint.Start);

        // Assert
        var batch = Assert.Single(Batches(activities));
        Assert.Equal(traces.Take(32).Select(trace => trace.SpanId), batch.Links.Select(link => link.Context.SpanId));
        Assert.All(batch.Links, link => Assert.True(link.Context.IsRemote));
        Assert.Equal(8, batch.GetTagItem("portia.processor.link.omitted_count"));
    }

    /// <summary>A reaction on one host links to the command that recorded the event on another.</summary>
    [Fact]
    public async Task ShouldLinkReactionToRecordingCommandGivenSeparateHosts()
    {
        // Arrange
        using var listener = Listen(out var activities);
        var ct = TestContext.Current.CancellationToken;
        var reacted = new Reacted();
        using var commands = TestRequestBus.Create(
            register: static portia => portia.AddRequestHandler<RecordValueHandler>(),
            configure: services => services.AddSingleton<IEventStore>(_events)
                .AddSingleton<IDomainEventReader>(_events)
                .AddSingleton<IAggregateWriter>(new AggregateRepository(_events)));
        var workers = new ServiceCollection();
        _ = workers.AddSingleton<IEventStore>(_events).AddSingleton<IDomainEventReader>(_events)
            .AddSingleton<IProjectionCheckpointStore, InMemoryProjectionCheckpointStore>().AddSingleton(reacted);
        _ = workers.AddPortia().AddReactor<LinkedReactor>("linked-reactor", EventStreamPattern.ForPattern("test", "aggregates"))
            .AddWorkers().UseSingleProcessWorkloads();
        await using var provider = workers.BuildServiceProvider();
        var worker = provider.GetServices<IHostedService>().OfType<BackgroundService>().Single();

        // Act
        var recorded = await commands.Bus.SendAsync(new RecordValue(7), RequestActor.System, ct: ct);
        await worker.StartAsync(ct);
        await reacted.Done.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        await worker.StopAsync(ct);

        // Assert
        Assert.True(recorded.IsSuccess);
        var append = Assert.Single(activities, activity => activity.OperationName == "portia.aggregate.append TestAggregate");
        Assert.Equal(1, append.GetTagItem("portia.aggregate.event.count"));
        var batch = Assert.Single(Batches(activities));
        Assert.NotEqual(append.TraceId, batch.TraceId);
        Assert.Equal(append.TraceId, Assert.Single(batch.Links).Context.TraceId);
        Assert.NotNull(batch.GetTagItem("portia.processor.admission.duration"));
        Assert.Equal(ProjectionRunOptions.Default.MaxBatchSize, batch.GetTagItem("portia.processor.batch.configured_limit"));
    }

    /// <summary>A journaled batch also reports how long its durable attempt took to start.</summary>
    /// <param name="runner">The processor-runner kind.</param>
    [Theory]
    [InlineData("projector")]
    [InlineData("reactor")]
    public async Task ShouldReportJournalStartGivenJournaledBatch(string runner)
    {
        // Arrange
        using var listener = Listen(out var activities);
        await AppendAsync(2);
        var journal = new InMemoryOperationalStore();
        var session = await AcquireAsync(journal, runner);

        // Act
        await RunJournaledAsync(runner, session, journal, Succeed);

        // Assert
        var batch = Assert.Single(Batches(activities));
        Assert.NotNull(batch.GetTagItem("portia.processor.journal_start.duration"));
        Assert.Equal("success", batch.GetTagItem("portia.outcome"));
    }

    /// <summary>A batch that fails on one event is followed by a span for each event retried alone.</summary>
    [Fact]
    public async Task ShouldTraceEachIsolatedEventGivenFailureInsideJournaledBatch()
    {
        // Arrange
        using var listener = Listen(out var activities);
        await AppendAsync(3);
        var journal = new InMemoryOperationalStore();
        var session = await AcquireAsync(journal, "reactor");
        var handled = 0;
        ValueTask<Result> FailSecondOnce() => ValueTask.FromResult(++handled == 2
            ? Result.Failure(RequestError.Unavailable("offline")) : Result.Success);
        await RunJournaledAsync("reactor", session, journal, FailSecondOnce);

        // Act
        await RunJournaledAsync("reactor", session, journal, FailSecondOnce);

        // Assert
        Assert.Equal([(3, 512, "fault"), (1, 1, "success"), (1, 1, "success"), (1, 1, "success")],
            Batches(activities).Select(batch => ((int)batch.GetTagItem("portia.processor.event.count")!,
                (int)batch.GetTagItem("portia.processor.batch.limit")!, (string)batch.GetTagItem("portia.outcome")!)));
    }

    /// <summary>A projector batch whose journal confirmation fails ends in error although its rows committed.</summary>
    [Fact]
    public async Task ShouldEndInErrorGivenCommittedRowsAndRefusedConfirmation()
    {
        // Arrange
        using var listener = Listen(out var activities);
        await AppendAsync(1);
        var session = await AcquireAsync(new RefusingConfirmationStore(), "projector");

        // Act
        var error = await Record.ExceptionAsync(() =>
            RunJournaledAsync("projector", session, new InMemoryOperationalStore(), Succeed));

        // Assert
        Assert.Equal(ProcessorFailureStage.Committing, Assert.IsType<ProcessorFailureException>(error).Stage);
        var batch = Assert.Single(Batches(activities));
        Assert.Equal("fault", batch.GetTagItem("portia.outcome"));
        Assert.Equal(ActivityStatusCode.Error, batch.Status);
        Assert.NotNull(batch.GetTagItem("portia.processor.commit.duration"));
    }

    static ActivityListener Listen(out ConcurrentQueue<Activity> activities)
    {
        var captured = new ConcurrentQueue<Activity>();
        activities = captured;
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is PortiaTelemetry.SourceName or "Shop.Database",
            Sample = static (ref _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = captured.Enqueue
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    static IEnumerable<Activity> Batches(IEnumerable<Activity> activities) =>
        activities.Where(activity => activity.OperationName.StartsWith("portia.processor.batch ", StringComparison.Ordinal));

    async Task AppendAsync(int count, string?[]? parents = null)
    {
        var events = Enumerable.Range(1, count).Select(value =>
        {
            var ev = new ValueChanged(value);
            ev.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), _aggregate, (ulong)value, DateTimeOffset.UtcNow)
            {
                TraceParent = parents?[value - 1]
            });
            return (DomainEvent)ev;
        }).ToArray();
        await _events.AppendAsync(new EventStreamAddress("test", "batches", _aggregate.ToString()), 0, events,
            TestContext.Current.CancellationToken);
    }

    static ValueTask<Result> Succeed() => ValueTask.FromResult(Result.Success);

    async Task<ProjectionCheckpoint> RunAsync(
        string runner,
        Func<ValueTask<Result>> handle,
        ProjectionCheckpoint checkpoint,
        ProjectionRunOptions? options = null
    )
    {
        var ct = TestContext.Current.CancellationToken;
        return runner == "projector"
            ? await new ProjectorRunner(_events).RunAsync(Projector(handle), checkpoint, options, ct)
            : await new ReactorRunner(_events).RunPassAsync(Reactor(handle, new InMemoryProjectionCheckpointStore()),
                checkpoint, options ?? ProjectionRunOptions.Default, ct);
    }

    static async Task<OperationalSession> AcquireAsync(IOperationalStore journal, string runner)
    {
        var session = new OperationalSession(journal, new OperationalOptions(), TimeProvider.System);
        await session.AcquireAsync(new OperationalTarget($"described-{runner}", Source.ToString(), OperationalScope.Global),
            runner == "projector" ? ProcessorKinds.Projector : ProcessorKinds.Reactor,
            new OperationalProcessingSettings(512, 4096, 2, 1, 1), ProjectionCheckpoint.Start,
            TestContext.Current.CancellationToken);
        return session;
    }

    // One hosted pass from the journal's own progress.
    async Task RunJournaledAsync(
        string runner,
        OperationalSession session,
        InMemoryOperationalStore checkpoints,
        Func<ValueTask<Result>> handle
    )
    {
        var ct = TestContext.Current.CancellationToken;
        session.BeginPass();
        Assert.True(await session.PrepareAsync(ProjectionCheckpoint.Start, ct));
        _ = runner == "projector"
            ? await new ProjectorRunner(_events).RunAsync(session, Projector(handle), ProjectionCheckpoint.Start, ct: ct)
            : await new ReactorRunner(_events).RunAsync(session, Reactor(handle, checkpoints), ProjectionCheckpoint.Start, ct: ct);
        await session.PassSucceededAsync(ct);
    }

    static Projector Projector(Func<ValueTask<Result>> handle) =>
        TestProcessors.Projector(new DescribedProjector(handle), new RecordingProjectionTarget(), Source, "described-projector");

    static Reactor Reactor(Func<ValueTask<Result>> handle, IProjectionCheckpointStore checkpoints) =>
        TestProcessors.Reactor(new DescribedReactor(handle), checkpoints, Source, "described-reactor");

    internal sealed class DescribedProjector(Func<ValueTask<Result>> handle) : IProjectorHandler<ValueChanged>
    {
        public ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct) => handle();
    }

    internal sealed class DescribedReactor(Func<ValueTask<Result>> handle) : IReactorHandler<ValueChanged>
    {
        public ValueTask<Result> HandleAsync(IReactorContext<ValueChanged> context, CancellationToken ct) => handle();
    }

    // Accepts every write except the one that confirms a committed batch.
    sealed class RefusingConfirmationStore : IOperationalStore
    {
        readonly InMemoryOperationalStore _inner = new();

        public ValueTask<OperationalProcessorState?> ReadAsync(OperationalTarget target, CancellationToken ct = default) =>
            _inner.ReadAsync(target, ct);

        public ValueTask<IReadOnlyList<OperationalProcessorState>> ListAsync(OperationalScope scope, CancellationToken ct = default) =>
            _inner.ListAsync(scope, ct);

        public ValueTask<bool> CompareExchangeAsync(
            OperationalProcessorState replacement,
            long expectedRevision,
            Guid expectedOwner,
            CancellationToken ct = default
        ) => replacement.Attempts.Any(attempt => attempt.Outcome == OperationalAttemptOutcomes.Committed)
            ? throw OperationalJournalSizeException.Refused()
            : _inner.CompareExchangeAsync(replacement, expectedRevision, expectedOwner, ct);
    }

    internal sealed class Reacted
    {
        internal TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed class LinkedReactor(Reacted reacted) : IReactorHandler<ValueChanged>
    {
        public ValueTask<Result> HandleAsync(IReactorContext<ValueChanged> context, CancellationToken ct)
        {
            _ = reacted.Done.TrySetResult();
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed record RecordValue(int Value) : IRequest;

    internal sealed class RecordValueHandler(IAggregateWriter writer) : IRequestHandler<RecordValue>
    {
        public async ValueTask<Result> HandleAsync(IRequestContext<RecordValue> context, CancellationToken ct)
        {
            var aggregate = new TestAggregate(Uuid.CreateVersion4());
            aggregate.ChangeValue(context.Request.Value);
            await writer.SaveAsync(aggregate, context, ct);
            return Result.Success;
        }
    }
}
