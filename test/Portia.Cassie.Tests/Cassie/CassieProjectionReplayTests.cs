using static Cntryl.Portia.CassieProjectionIntegrationTests;

namespace Cntryl.Portia;

/// <summary>Verifies versioned repository testing against Cassie without a broker fixture.</summary>
[Trait("Category", "CassieIntegration")]
public sealed class CassieProjectionReplayTests
{
    /// <summary>Observers can load committed progress through the descriptor using a read-only database.</summary>
    [Fact]
    public async Task ShouldLoadCommittedCheckpointGivenReadOnlyProjectorRegistration()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await CassieAccountFixtures.Database.OpenAsync();
        using var reader = new CassieProjectionDatabase(database.Source, database.Checkpoints, readOnly: true);
        var identity = new CheckpointIdentity("AccountProjector", EventStreamPattern.ForPattern("read-only", "accounts"));
        var committed = new ProjectionCheckpoint(new EventCursor("previously-committed"));
        await using var writer = new CassieAccountFixtures.AccountRepository(database);
        await using (var batch = await writer.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), ct))
            await batch.CommitAsync(committed, ct);

        await using var app = new ApplicationFixture(builder =>
        {
            _ = builder.Services.AddScoped(_ => new CassieAccountFixtures.AccountRepository(reader, database.Accounts));
            _ = builder.AddTestProjector<CassieAccountFixtures.AccountProjector, CassieAccountFixtures.AccountRepository>(new ProjectorIdentity(identity));
        });
        var registration = app.Services.GetRequiredService<WorkloadRegistration>();

        // Act
        var checkpoint = await registration.Descriptor.LoadCheckpoint(app.Services, registration.Processing, ct);

        // Assert
        Assert.Equal(committed, checkpoint);
    }

    /// <summary>The declared version binds a typed handler and supports projection reads in the same scope.</summary>
    [Fact]
    public async Task ShouldActivateGivenTypedVersionedRegistration()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var stream = new EventStreamAddress("typed-registration", "accounts", "one");
        var pattern = EventStreamPattern.ForPattern(stream.Realm, stream.Area);
        var identity = CheckpointIdentity.ForVersion("typed-accounts", pattern, VersionedTypedRepository.SchemaVersion);
        var account = Uuid.CreateVersion4();
        await using var app = new ApplicationFixture(builder =>
        {
            _ = builder.Services.AddScoped(_ => new VersionedTypedRepository(database, identity));
            _ = builder
                .AddTestProjector<TypedVersionProjector, VersionedTypedRepository>(new ProjectorIdentity(identity, ProjectionRebuildStrategy.InPlace),
                    configure: options => options.Processing = new ProjectionRunOptions
                    {
                        MaxEventsPerPass = 1
                    });
        });
        var events = app.Services.GetRequiredService<IEventStore>();
        await events.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(500), account, 1)], ct);
        var repository = app.Services.GetRequiredService<VersionedTypedRepository>();

        // Act
        var activated = await app.RunProcessorUntilIdleAsync<TypedVersionProjector>(ct: ct);
        var first = await repository.FindAsync(account.ToGuid(), ct);
        await events.AppendAsync(stream, 1, [DomainEventSeed.Attach(new ValueChanged(625), account, 2)], ct);
        var resumed = await app.RunProcessorUntilIdleAsync<TypedVersionProjector>(ct: ct);
        var second = await repository.FindAsync(account.ToGuid(), ct);

        // Assert
        Assert.Equal(new VersionedTypedRow(account.ToGuid(), 500), first.Value);
        Assert.NotEqual(ProjectionCheckpoint.Start, activated);
        Assert.NotEqual(activated, resumed);
        Assert.Equal(new VersionedTypedRow(account.ToGuid(), 625), second.Value);
        Assert.Equal(resumed, await repository.LoadCheckpointAsync(identity, ct));
    }

    /// <summary>A newer commit cannot make an older model appear caught up to the source.</summary>
    [Fact]
    public async Task ShouldObserveOneCommittedSnapshotGivenConcurrentProjectionAdvance()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var stream = new EventStreamAddress("snapshot", "accounts", "one");
        var pattern = EventStreamPattern.ForPattern(stream.Realm, stream.Area);
        var identity = CheckpointIdentity.ForVersion("typed-accounts", pattern, VersionedTypedRepository.SchemaVersion);
        var account = Uuid.CreateVersion4();
        var events = new InMemoryEventStore();
        await events.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(500), account, 1)], ct);
        var replaced = new InMemoryEventStore();
        await replaced.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(900), account, 1)], ct);
        await using var writer = new VersionedTypedRepository(database, identity);
        var projector = ProjectorDispatch<TypedVersionProjector>.Create(new TypedVersionProjector(writer), writer, identity);
        var runner = new ProjectorRunner(events);
        var options = ProjectionRunOptions.Default;
        var first = await runner.RunAsync(projector, ProjectionCheckpoint.Start, options, ct);
        var firstRecord = await events.ReadRecordAsync(stream, 0, ct);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        await using var reader = new VersionedTypedRepository(database, identity, () =>
        {
            started.TrySetResult();

            if (!resume.Wait(TimeSpan.FromSeconds(15), ct))
                throw new TimeoutException("The projection write did not resume the read.");
        });
        var observer = new ProjectionFreshnessObserver(events);

        // Act
        var reading = Task.Run(async () => await reader.SnapshotAsync(account.ToGuid(), ct), ct);

        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            await events.AppendAsync(stream, 1, [DomainEventSeed.Attach(new ValueChanged(625), account, 2)], ct);
            _ = await runner.RunAsync(projector, first, options, ct);
        }
        finally
        {
            resume.Set();
        }

        var captured = await reading;
        var observation = (await observer.ObserveAsync(captured, ct)).Value;
        var current = await reader.SnapshotAsync(account.ToGuid(), ct);
        var caughtUp = (await observer.ObserveAsync(current, ct)).Value;
        var unknown = (await new ProjectionFreshnessObserver(replaced).ObserveAsync(captured, ct)).Value;
        var absent = (await reader.SnapshotAsync(Guid.NewGuid(), ct)).Value;

        // Assert
        Assert.NotNull(firstRecord);
        Assert.Equal(first, captured.Value.Checkpoint);
        Assert.Equal(identity, captured.Value.Identity);
        Assert.Equal(DomainEventPosition.FromRecord(firstRecord), captured.Value.Source);
        Assert.Equal(new VersionedTypedRow(account.ToGuid(), 500), observation.Model);
        Assert.Equal(ProjectionFreshnessStatus.Behind, observation.Freshness.Status);
        Assert.Equal(ProjectionFreshnessStatus.Unknown, unknown.Freshness.Status);
        Assert.Equal(new VersionedTypedRow(account.ToGuid(), 625), caughtUp.Model);
        Assert.Equal(ProjectionFreshnessStatus.CaughtUp, caughtUp.Freshness.Status);
        Assert.Null(absent.Model);
        Assert.Equal(current.Value.Checkpoint, absent.Checkpoint);
        Assert.Equal(current.Value.Source, absent.Source);
    }

    /// <summary>The public runner can activate and resume a native read model with synthetic events.</summary>
    [Fact]
    public async Task ShouldActivateAndResumeGivenInMemoryRebuildSource()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var events = new InMemoryEventStore();
        var stream = new EventStreamAddress("synthetic", "accounts", "one");
        var pattern = EventStreamPattern.ForPattern(stream.Realm, stream.Area);
        var account = Uuid.CreateVersion4();
        await events.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(500), account, 1)], ct);
        var runner = new ProjectorRunner(events);
        var identity = CheckpointIdentity.ForVersion("VersionedAccounts", pattern, version: 1);
        await using var store = new VersionedAccountRepository(database, identity);
        var options = ProjectionRunOptions.Default;
        var projector = ProjectorDispatch<VersionedAccountProjector>.Create(
            new VersionedAccountProjector(store), store, identity);

        // Act
        var initial = await runner.RunAsync(projector, ProjectionCheckpoint.Start, options, ct);
        var initialized = await store.ReadAsync(ct);
        var firstRecord = await events.ReadRecordAsync(stream, 0, ct);
        await using var reopened = new VersionedAccountRepository(database, identity);
        var sourceStore = Assert.IsAssignableFrom<IProjectionSourceStore>(reopened);
        var firstProof = await sourceStore.ReadCheckpointSourceAsync(new ProjectionBatchContext(identity, initial), ct);
        await events.AppendAsync(stream, 1, [DomainEventSeed.Attach(new ValueChanged(625), account, 2)], ct);
        var persisted = await store.LoadCheckpointAsync(identity, ct);
        var resumed = await runner.RunAsync(projector, persisted, options, ct);
        var secondRecord = await events.ReadRecordAsync(stream, 1, ct);
        var secondProof = await sourceStore.ReadCheckpointSourceAsync(new ProjectionBatchContext(identity, resumed), ct);

        // Assert
        Assert.Equal(500L, initialized.Value);
        Assert.Equal(initial, persisted);
        Assert.NotEqual(initial, resumed);
        Assert.Equal(resumed, await store.LoadCheckpointAsync(identity, ct));
        Assert.Equal(625L, (await store.ReadAsync(ct)).Value);
        Assert.NotNull(firstRecord);
        Assert.NotNull(secondRecord);
        Assert.Equal(DomainEventPosition.FromRecord(firstRecord), firstProof);
        Assert.Equal(DomainEventPosition.FromRecord(secondRecord), secondProof);
    }

    /// <summary>Reusing a physical offset cannot silently authorize a resumed projection pass.</summary>
    [Fact]
    public async Task ShouldRefuseResumeGivenReusedSourceOffset()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var stream = new EventStreamAddress("replacement", "accounts", "one");
        var pattern = EventStreamPattern.ForPattern(stream.Realm, stream.Area);
        var account = Uuid.CreateVersion4();
        var original = new InMemoryEventStore();
        await original.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(500), account, 1)], ct);
        var replacement = new InMemoryEventStore();
        await replacement.AppendAsync(stream, 0,
            [DomainEventSeed.Attach(new ValueChanged(900), account, 1), DomainEventSeed.Attach(new ValueChanged(950), account, 2)], ct);
        await using var first = new AccountRepository(database);
        await using var reopened = new AccountRepository(database);
        var identity = new CheckpointIdentity("AccountProjector", pattern);
        var projector = Bind(first);
        var resumedProjector = Bind(reopened);
        var progress = await new ProjectorRunner(original).RunAsync(projector, ProjectionCheckpoint.Start, ct: ct);

        // Act
        var exception = await Record.ExceptionAsync(() =>
            new ProjectorRunner(replacement).RunAsync(resumedProjector, progress, ct: ct).AsTask());

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(exception);
        Assert.Equal(ProcessorFailureStage.Reading, failure.Stage);
        Assert.Contains("missing or has changed", failure.InnerException?.Message, StringComparison.Ordinal);
        Assert.Equal(progress, await reopened.LoadCheckpointAsync(identity, ct));
        Assert.Equal(500L, (await reopened.GetAsync(identity, account.ToString(), ct))?.BalanceCents);

        Projector Bind(AccountRepository repository) => ProjectorDispatch<AccountProjector>.Create(
            new AccountProjector(repository), repository, identity);
    }
}
