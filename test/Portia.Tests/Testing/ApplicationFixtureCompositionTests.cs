namespace Cntryl.Portia;

/// <summary>
///     Verifies <see cref="ApplicationFixture" /> composes a minimal Portia-backed service provider so tests don't
///     hand-wire an <see cref="IEventStore" /> and <c>AddPortia()</c> in every scenario.
/// </summary>
public sealed class ApplicationFixtureCompositionTests
{
    /// <summary>With no store supplied, the fixture defaults to an in-memory store.</summary>
    [Fact]
    public async Task ShouldUseInMemoryEventStoreGivenNoSuppliedStore()
    {
        // Arrange
        // The fixture is built with no store supplied.

        // Act
        await using var fixture = new ApplicationFixture(_ => { });

        // Assert
        Assert.IsType<InMemoryEventStore>(fixture.Services.GetRequiredService<IEventStore>());
    }

    /// <summary>A caller-supplied store is used instead of the default.</summary>
    [Fact]
    public async Task ShouldUseSuppliedEventStoreGivenSuppliedStore()
    {
        // Arrange
        var store = new InMemoryEventStore();

        // Act
        await using var fixture = new ApplicationFixture(builder => builder.Services.AddSingleton<IEventStore>(store));

        // Assert
        Assert.Same(store, fixture.Services.GetRequiredService<IEventStore>());
        Assert.Same(store, fixture.Services.GetRequiredService<IDomainEventReader>());
        Assert.Same(store, fixture.Services.GetRequiredService<IDomainEventWriter>());
    }

    /// <summary>Provides a fresh reactor checkpoint store and honors registration overrides.</summary>
    [Fact]
    public async Task ShouldUseRegisteredCheckpointStoreGivenExplicitRegistration()
    {
        // Arrange
        var checkpoints = new InMemoryProjectionCheckpointStore();

        // Act
        await using var explicitStore = new ApplicationFixture(builder =>
            builder.Services.AddSingleton<IProjectionCheckpointStore>(checkpoints));
        await using var defaultStore = new ApplicationFixture(_ => { });

        // Assert
        Assert.Same(checkpoints, explicitStore.Services.GetRequiredService<IProjectionCheckpointStore>());
        Assert.IsType<InMemoryProjectionCheckpointStore>(defaultStore.Services.GetRequiredService<IProjectionCheckpointStore>());
        Assert.NotSame(checkpoints, defaultStore.Services.GetRequiredService<IProjectionCheckpointStore>());
    }

    /// <summary>A feature can supply scoped services before the fixture builds its provider.</summary>
    [Fact]
    public async Task ShouldComposeScopedServicesGivenFeatureRegistration()
    {
        // Arrange
        Action<PortiaBuilder> configure = feature => feature.Services.AddScoped<FeatureService>();

        // Act
        await using var fixture = new ApplicationFixture(configure);

        // Assert
        var first = fixture.Services.GetRequiredService<FeatureService>();
        await using var scope = fixture.Services.CreateAsyncScope();
        Assert.Same(first, fixture.Services.GetRequiredService<FeatureService>());
        Assert.NotSame(first, scope.ServiceProvider.GetRequiredService<FeatureService>());
    }

    sealed class FeatureService;

    /// <summary>State saved through the fixture's repository hydrates back through it.</summary>
    [Fact]
    public async Task ShouldHydrateStateGivenStateSavedThroughRepository()
    {
        // Arrange
        await using var fixture = new ApplicationFixture(_ => { });
        var id = Uuid.CreateVersion4();

        var aggregate = new TestAggregate(id);
        aggregate.ChangeValue(3);
        await fixture.Services.Aggregates().SaveAsync(aggregate, new RequestDispatchContext(RequestActor.System), TestContext.Current.CancellationToken);

        // Act
        var hydrated = await fixture.Services.Aggregates().HydrateAsync(new TestAggregate(id), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(3, hydrated.Value);
    }

    /// <summary>The fixture's repository is also usable as the executor a handler-like class under test depends on.</summary>
    [Fact]
    public async Task ShouldExecuteAndHydrateGivenRepository()
    {
        // Arrange
        await using var fixture = new ApplicationFixture(_ => { });
        var id = Uuid.CreateVersion4();

        await fixture.Services.Aggregates().ExecuteAsync(new TestAggregate(id), aggregate =>
        {
            aggregate.ChangeValue(6);
            return AggregateOutcome.Commit(Result.Success);
        }, new RequestDispatchContext(RequestActor.System), TestContext.Current.CancellationToken);

        // Act
        var hydrated = await fixture.Services.Aggregates().HydrateAsync(new TestAggregate(id), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(6, hydrated.Value);
    }

    /// <summary>Anything else <c>AddPortia()</c> registers is reachable through the fixture's scope.</summary>
    [Fact]
    public async Task ShouldResolveAggregateExecutorGivenServices()
    {
        // Arrange
        await using var fixture = new ApplicationFixture(_ => { });

        // Act
        var executor = fixture.Services.GetService(typeof(IAggregateExecutor));

        // Assert
        Assert.NotNull(executor);
    }
}
