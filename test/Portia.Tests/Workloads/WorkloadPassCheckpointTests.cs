namespace Cntryl.Portia;

/// <summary>A hosted pass reads its checkpoint once, even when hosting loaded it before the pass.</summary>
public sealed class WorkloadPassCheckpointTests
{
    /// <summary>A projector pass given the checkpoint hosting already loaded does not load it again.</summary>
    [Fact]
    public async Task ShouldLoadProjectorCheckpointOnceGivenCheckpointSuppliedToPass()
    {
        // Arrange
        var target = new RecordingProjectionTarget();
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(new InMemoryEventStore());
        _ = services.AddScoped<ITestProjectionRepository>(_ => target);
        _ = services.AddPortia().AddTestProjector<TestProjector>("test-projector", TestProjector.Source);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkloadContext>()
            .Initialize(new WorkloadIdentity("test-projector"), "test-projector");
        var descriptor = (IWorkloadDescriptor)provider.GetRequiredService<ProjectorRegistration>();
        var checkpoint = await descriptor.LoadCheckpoint(scope.ServiceProvider, ProjectionRunOptions.Default,
            TestContext.Current.CancellationToken);

        // Act
        _ = await descriptor.RunPass(scope.ServiceProvider, ProjectionRunOptions.Default, checkpoint,
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, target.CheckpointLoads);
    }

    /// <summary>A reactor pass given the checkpoint hosting already loaded does not load it again.</summary>
    [Fact]
    public async Task ShouldLoadReactorCheckpointOnceGivenCheckpointSuppliedToPass()
    {
        // Arrange
        var checkpoints = new CountingCheckpointStore();
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(new InMemoryEventStore());
        _ = services.AddSingleton<IProjectionCheckpointStore>(checkpoints);
        _ = services.AddSingleton(new TestReactor(new RecordingAggregateRepository()));
        _ = services.AddPortia().AddReactor<TestReactor>("test-reactor", TestReactor.Source);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkloadContext>()
            .Initialize(new WorkloadIdentity("test-reactor"), "test-reactor");
        var descriptor = (IWorkloadDescriptor)provider.GetRequiredService<ReactorRegistration>();
        var checkpoint = await descriptor.LoadCheckpoint(scope.ServiceProvider, ProjectionRunOptions.Default,
            TestContext.Current.CancellationToken);

        // Act
        _ = await descriptor.RunPass(scope.ServiceProvider, ProjectionRunOptions.Default, checkpoint,
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, checkpoints.Loads);
    }

    sealed class CountingCheckpointStore : IProjectionCheckpointStore, IConditionalProjectionCheckpointStore
    {
        readonly InMemoryProjectionCheckpointStore _inner = new();

        public int Loads { get; private set; }

        public ValueTask<ProjectionCheckpoint> LoadAsync(CheckpointIdentity identity, CancellationToken ct = default)
        {
            Loads++;
            return _inner.LoadAsync(identity, ct);
        }

        public ValueTask SaveAsync(CheckpointIdentity identity, ProjectionCheckpoint checkpoint, CancellationToken ct = default) =>
            _inner.SaveAsync(identity, checkpoint, ct);

        public ValueTask SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint expected,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct = default
        ) => ((IConditionalProjectionCheckpointStore)_inner).SaveAsync(identity, expected, checkpoint, ct);
    }
}
