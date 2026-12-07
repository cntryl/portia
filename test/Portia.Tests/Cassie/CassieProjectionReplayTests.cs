using static Cntryl.Portia.CassieProjectionIntegrationTests;

namespace Cntryl.Portia;

/// <summary>Verifies versioned repository testing against Cassie without a broker fixture.</summary>
[Trait("Category", "CassieIntegration")]
public sealed class CassieProjectionReplayTests
{
    /// <summary>The declared version binds a typed handler and supports projection reads in the same scope.</summary>
    [Fact]
    public async Task ShouldActivateGivenTypedVersionedRegistration()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var stream = new EventStreamAddress("typed-registration", "accounts", "one");
        var pattern = EventStreamPattern.ForPattern(stream.Realm, stream.Area);
        var account = Uuid.CreateVersion4();
        await using var app = new ApplicationFixture(builder =>
        {
            _ = builder.Services.AddScoped(_ => new VersionedTypedRepository(database, pattern));
            _ = builder.AddCassieProjection<TypedVersionProjector, VersionedTypedRepository>(pattern,
                static (repository, _) => new TypedVersionProjector(repository),
                options => options.Processing = new ProjectionRunOptions { MaxEventsPerPass = 1 });
        });
        var events = app.Services.GetRequiredService<IEventStore>();
        await events.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(500), account, 1)], ct);
        var repository = app.Services.GetRequiredService<VersionedTypedRepository>();
        var version = VersionedTypedRepository.ProjectionVersion;

        // Act
        await app.RunUntilIdleAsync([], ct);
        var result = await repository.FindAsync(account.ToGuid(), ct);

        // Assert
        Assert.Equal(new VersionedTypedRow(account.ToGuid(), 500), result.Value);
        Assert.NotEqual(ProjectionCheckpoint.Start,
            await repository.LoadCheckpointAsync(CheckpointIdentity.ForVersion(version.ComponentName, pattern, version.Version), ct));
    }

    /// <summary>A workload cannot override its typed repository's declared version.</summary>
    [Fact]
    public void ShouldRejectConflictingVersionGivenTypedVersionedRegistration()
    {
        // Arrange
        var builder = new ServiceCollection().AddPortia();
        var pattern = EventStreamPattern.ForPattern("typed-registration", "accounts");

        // Act
        var error = Record.Exception(() => builder.AddCassieProjection<TypedVersionProjector, VersionedTypedRepository>(
            pattern, static (repository, _) => new TypedVersionProjector(repository),
            options => options.Processing = new ProjectionRunOptions { Version = 2 }));

        // Assert
        Assert.Contains("uses version 1", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
        Assert.DoesNotContain(builder.Services, descriptor => descriptor.ServiceType == typeof(VersionedTypedRepository));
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
        var account = Uuid.CreateVersion4();
        var events = new InMemoryEventStore();
        await events.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(500), account, 1)], ct);
        var replaced = new InMemoryEventStore();
        await replaced.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(900), account, 1)], ct);
        await using var writer = new VersionedTypedRepository(database, pattern);
        var version = VersionedTypedRepository.ProjectionVersion;
        var identity = CheckpointIdentity.ForVersion(version.ComponentName, pattern, version.Version);
        var projector = ProjectorDispatch<TypedVersionProjector>.Create(new TypedVersionProjector(writer), writer,
            version.ComponentName, pattern);
        var runner = new ProjectorRunner(events);
        var options = new ProjectionRunOptions { Version = version.Version };
        var first = await runner.RunAsync(projector, ProjectionCheckpoint.Start, options, ct);
        var firstRecord = await events.ReadRecordAsync(stream, 0, ct);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        await using var reader = new VersionedTypedRepository(database, pattern, () =>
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

        var captured = (await reading).Value;
        var observation = await observer.ObserveAsync(captured.Identity, captured.Model, captured.Checkpoint, captured.Source, ct);
        var current = (await reader.SnapshotAsync(account.ToGuid(), ct)).Value;
        var caughtUp = await observer.ObserveAsync(current.Identity, current.Model, current.Checkpoint, current.Source, ct);
        var unknown = await new ProjectionFreshnessObserver(replaced).ObserveAsync(captured.Identity, captured.Model,
            captured.Checkpoint, captured.Source, ct);
        var absent = (await reader.SnapshotAsync(Guid.NewGuid(), ct)).Value;

        // Assert
        Assert.NotNull(firstRecord);
        Assert.Equal(first, captured.Checkpoint);
        Assert.Equal(identity, captured.Identity);
        Assert.Equal(DomainEventPosition.FromRecord(firstRecord), captured.Source);
        Assert.Equal(new VersionedTypedRow(account.ToGuid(), 500), observation.Model);
        Assert.Equal(ProjectionFreshnessStatus.Behind, observation.Freshness.Status);
        Assert.Equal(ProjectionFreshnessStatus.Unknown, unknown.Freshness.Status);
        Assert.Equal(new VersionedTypedRow(account.ToGuid(), 625), caughtUp.Model);
        Assert.Equal(ProjectionFreshnessStatus.CaughtUp, caughtUp.Freshness.Status);
        Assert.Null(absent.Model);
        Assert.Equal(current.Checkpoint, absent.Checkpoint);
        Assert.Equal(current.Source, absent.Source);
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
        await using var store = new VersionedAccountRepository(database, 1);
        var options = new ProjectionRunOptions { Version = 1 };
        var projector = ProjectorDispatch<VersionedAccountProjector>.Create(
            new VersionedAccountProjector(store), store, "VersionedAccounts", pattern);
        var identity = CheckpointIdentity.ForVersion(projector.Name, pattern, version: 1);

        // Act
        var initial = await runner.RunAsync(projector, ProjectionCheckpoint.Start, options, ct);
        var initialized = await store.ReadAsync(pattern, ct);
        var firstRecord = await events.ReadRecordAsync(stream, 0, ct);
        await using var reopened = new VersionedAccountRepository(database, 1);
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
        Assert.Equal(625L, (await store.ReadAsync(pattern, ct)).Value);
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
            new AccountProjector(repository), repository, identity.ComponentName, pattern);
    }
}
