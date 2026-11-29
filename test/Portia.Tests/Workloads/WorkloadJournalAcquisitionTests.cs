using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

/// <summary>
///     The operational journal is acquired when a workload has work or needs operator attention, not for every
///     owned workload at startup, so an idle fleet makes no durable journal writes.
/// </summary>
public sealed class WorkloadJournalAcquisitionTests
{
    static readonly EventStreamPattern Source = EventStreamPattern.ForPattern("test", "projectors");

    /// <summary>A healthy workload with nothing to read leaves the journal untouched.</summary>
    [Fact]
    public async Task ShouldNotAcquireJournalGivenHealthyWorkloadWithoutEvents()
    {
        // Arrange
        var journal = new CountingJournal();
        await using var host = Host(journal, new InMemoryEventStore(), out var target, out var worker);

        // Act
        await worker.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => target.CheckpointLoads >= 1);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(0, journal.Exchanges);
    }

    /// <summary>Events to process acquire the journal before the first batch, and the batch commits.</summary>
    [Fact]
    public async Task ShouldAcquireJournalBeforeProcessingGivenEvents()
    {
        // Arrange
        var journal = new CountingJournal();
        var events = new InMemoryEventStore();
        var id = Uuid.CreateVersion4();
        await events.AppendAsync(new EventStreamAddress("test", "projectors", id.ToString()), 0,
            [DomainEventSeed.Attach(new ValueChanged(42), id, 1)], TestContext.Current.CancellationToken);
        await using var host = Host(journal, events, out var target, out var worker);

        // Act
        await worker.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => target.Projection.Value == 42);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.True(journal.Exchanges >= 1);
        Assert.True(journal.FirstExchangeBeforeCommit);
    }

    /// <summary>A workload the journal shows as failing is acquired at once, so repair binds to the live owner.</summary>
    [Fact]
    public async Task ShouldAcquireJournalEagerlyGivenRecordedFailures()
    {
        // Arrange
        var journal = new CountingJournal();
        var target = new OperationalTarget("test-projector", Source.ToString(), new OperationalScope(null));
        _ = await journal.CompareExchangeAsync(new OperationalProcessorState(target, ProcessorKinds.Projector,
            Guid.NewGuid(), 1, null, new OperationalProcessingSettings(1, 1, 1, 1, 1), [], null, [], [], [], 1,
            DateTimeOffset.UtcNow), 0, Guid.Empty, TestContext.Current.CancellationToken);
        var seeded = journal.Exchanges;
        await using var host = Host(journal, new InMemoryEventStore(), out _, out var worker);

        // Act
        await worker.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => journal.Exchanges > seeded);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.True(journal.Exchanges > seeded);
    }

    static ServiceProvider Host(
        CountingJournal journal,
        InMemoryEventStore events,
        out RecordingProjectionTarget target,
        out PortiaWorkloadService worker
    )
    {
        target = new RecordingProjectionTarget();
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(events);
        _ = services.AddSingleton(new TestProjector(target, Source));
        _ = services.AddSingleton<IOperationalStore>(journal);
        _ = services.AddSingleton<IProjectionCheckpointStore>(journal.Inner);
        _ = services.AddSingleton<IOperationalReactionCheckpointStore>(journal.Inner);
        _ = services.AddSingleton(new OperationalOptions { JournalRetryDelay = TimeSpan.FromMilliseconds(1) });
        _ = services.AddSingleton<IApplicationTopology, EmptyApplicationTopology>();
        _ = services.AddScoped<OperationalExecution>();
        _ = services.AddPortia().AddProjector<TestProjector>("test-projector", WorkloadScope.Global,
            options => options.PollInterval = TimeSpan.FromMilliseconds(10));
        var provider = services.BuildServiceProvider();
        worker = new PortiaWorkloadService(provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetServices<WorkloadRegistration>(), provider.GetRequiredService<IServiceProviderIsService>(),
            [new WorkloadLifecycleCoordinator()], operationalStore: journal,
            operationalOptions: provider.GetRequiredService<OperationalOptions>(),
            topology: provider.GetRequiredService<IApplicationTopology>());
        journal.Target = target;
        return provider;
    }

    static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (!condition())
            await Task.Delay(10, deadline.Token);
    }

    // Counts durable journal writes and whether the first one precedes the first projection commit.
    sealed class CountingJournal : IOperationalStore
    {
        readonly MemoryOperationalStore _inner = new();
        int _exchanges;

        internal MemoryOperationalStore Inner => _inner;

        internal int Exchanges => Volatile.Read(ref _exchanges);
        internal bool FirstExchangeBeforeCommit { get; private set; }
        internal RecordingProjectionTarget? Target { get; set; }

        public ValueTask<OperationalProcessorState?> ReadAsync(OperationalTarget target, CancellationToken ct = default) =>
            _inner.ReadAsync(target, ct);

        public ValueTask<IReadOnlyList<OperationalProcessorState>> ListAsync(OperationalScope scope, CancellationToken ct = default) =>
            _inner.ListAsync(scope, ct);

        public ValueTask<bool> CompareExchangeAsync(
            OperationalProcessorState replacement,
            long expectedRevision,
            Guid expectedOwner,
            CancellationToken ct = default
        )
        {
            if (Interlocked.Increment(ref _exchanges) == 1 && Target is { } target)
                FirstExchangeBeforeCommit = target.CommittedCursors.Count == 0;

            return _inner.CompareExchangeAsync(replacement, expectedRevision, expectedOwner, ct);
        }

        public ValueTask<bool> CommitAsync(
            OperationalProcessorState replacement,
            long expectedRevision,
            Guid ownerSession,
            Guid attemptId,
            string? expectedCheckpoint,
            string? nextCheckpoint,
            CancellationToken ct = default
        ) => _inner.CommitAsync(replacement, expectedRevision, ownerSession, attemptId, expectedCheckpoint,
            nextCheckpoint, ct);
    }
}
