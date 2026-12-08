namespace Cntryl.Portia;

/// <summary>
///     Verifies <see cref="ProjectorScenario" /> runs a projector over given events through Portia's real runner,
///     committing progress to a store the scenario supplies, so the test asserts on its own read model.
/// </summary>
public sealed class ProjectorScenarioTests
{
    /// <summary>The scenario can use versioned application settings with an in-memory repository.</summary>
    [Fact]
    public async Task ShouldProcessGivenVersionedRegistrationWithInMemoryStore()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var user = Uuid.CreateVersion4();
        var users = new List<Uuid>();
        var store = new InMemoryProjectionStore();
        var scenario = new ProjectorScenario().Given(new UserCreated(user));
        var pattern = EventStreamPattern.ForPattern("test", "users");

        // Act
        await scenario.RunAsync<WelcomeProjector>(builder =>
        {
            _ = builder.Services.AddSingleton<IProjectionStore>(store);
            _ = builder.Services.AddScoped(_ => new WelcomeProjector(users));
            _ = builder.AddTestProjector<WelcomeProjector>("welcome", WelcomeProjector.Source,
                options => options.Processing = new ProjectionRunOptions { Version = 1 });
        }, ct);

        // Assert
        Assert.Equal([user], users);
        Assert.NotEqual(ProjectionCheckpoint.Start,
            await store.LoadCheckpointAsync(new CheckpointIdentity("welcome", pattern), ct));
    }

    /// <summary>The scenario uses the application's workload binding and writes to its registered store.</summary>
    [Fact]
    public async Task ShouldBindProjectorGivenApplicationRegistration()
    {
        // Arrange
        var tenant = new TenantId("team");
        var user = Uuid.CreateVersion4();
        var users = new List<Uuid>();
        var store = new InMemoryProjectionStore();
        const string name = "registered-users";
        var pattern = EventStreamPattern.ForTenant("users");
        var scenario = new ProjectorScenario(tenant).Given(new UserCreated(user));
        var ct = TestContext.Current.CancellationToken;

        // Act
        await scenario.RunAsync<WelcomeProjector>(builder =>
        {
            _ = builder.Services.AddSingleton<IProjectionStore>(store);
            _ = builder.Services.AddScoped(_ => new WelcomeProjector(users));
            _ = builder.AddTestProjector<WelcomeProjector>(name, WelcomeProjector.TenantSource);
        }, ct);

        // Assert
        Assert.Equal([user], users);
        var checkpoint = await store.LoadCheckpointAsync(
            new CheckpointIdentity(name, EventStreamPattern.ForPattern(tenant.Value, "users")), ct);
        Assert.NotEqual(ProjectionCheckpoint.Start, checkpoint);
    }

    /// <summary>A run refused for missing registration leaves the scenario able to run once composed.</summary>
    [Fact]
    public async Task ShouldRunGivenRegistrationCorrectedAfterRejectedRun()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var users = new List<Uuid>();
        var user = Uuid.CreateVersion4();
        void Configure(PortiaBuilder builder)
        {
            _ = builder.Services.AddSingleton<IProjectionStore>(new InMemoryProjectionStore());
            _ = builder.Services.AddScoped(_ => new WelcomeProjector(users));
            _ = builder.AddTestProjector<WelcomeProjector>("welcome", WelcomeProjector.Source);
        }

        var scenario = new ProjectorScenario().Given(new UserCreated(user));
        _ = await Record.ExceptionAsync(() => scenario.RunAsync<WelcomeProjector>(_ => { }, ct));

        // Act
        var error = await Record.ExceptionAsync(() => scenario.RunAsync<WelcomeProjector>(Configure, ct));

        // Assert
        Assert.Null(error);
        Assert.Equal([user], users);
    }

    /// <summary>A caller who cancels before the run starts can retry with a live token.</summary>
    [Fact]
    public async Task ShouldRunGivenEarlierAttemptWasAlreadyCanceled()
    {
        // Arrange
        var seen = new List<Uuid>();
        var user = Uuid.CreateVersion4();
        var scenario = new ProjectorScenario().Given(new UserCreated(user));
        void Configure(PortiaBuilder builder)
        {
            _ = builder.Services.AddSingleton<IProjectionStore>(scenario.Store);
            _ = builder.Services.AddScoped(_ => new WelcomeProjector(seen));
            _ = builder.AddTestProjector<WelcomeProjector>("welcome", WelcomeProjector.Source);
        }

        var canceled = await Record.ExceptionAsync(() => scenario.RunAsync<WelcomeProjector>(Configure, new CancellationToken(true)));

        // Act
        var error = await Record.ExceptionAsync(() => scenario.RunAsync<WelcomeProjector>(Configure, TestContext.Current.CancellationToken));

        // Assert
        _ = Assert.IsAssignableFrom<OperationCanceledException>(canceled);
        Assert.Null(error);
        Assert.Equal([user], seen);
    }

    /// <summary>A projector receives the selected store instance and the same event reader as its runner.</summary>
    [Fact]
    public async Task ShouldReadGivenHistoryThroughRegisteredProjectorDependency()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var pattern = EventStreamPattern.ForPattern("test", "users");
        var identity = new CheckpointIdentity("history", pattern);
        var store = new InMemoryProjectionStore();
        var defaultStore = new InMemoryProjectionStore();
        var observed = new List<(IProjectionStore Store, DomainEventRecord Record)>();
        var first = new UserCreated(Uuid.CreateVersion4());
        var second = new UserCreated(Uuid.CreateVersion4());
        void Configure(PortiaBuilder builder)
        {
            _ = builder.Services.AddSingleton(observed);
            _ = builder.Services.AddSingleton(defaultStore);
            _ = builder.Services.AddKeyedScoped<InMemoryProjectionStore>("selected", (_, _) => store);
            _ = builder.AddProjectionStore<IProjectionStore, InMemoryProjectionStore>(
                    identity.ComponentName, "selected")
                .AddProjector<HistoryProjector>(identity.ComponentName, pattern);
        }
        var scenario = new ProjectorScenario().Given(first, second);

        // Act
        await scenario.RunAsync<HistoryProjector>(Configure, ct);

        // Assert
        Assert.Equal([first, second], observed.Select(item => item.Record.Event));
        Assert.All(observed, item => Assert.Same(store, item.Store));
        Assert.Equal(new ProjectionCheckpoint(observed[1].Record.NextCursor), await store.LoadCheckpointAsync(identity, ct));
        Assert.Equal(ProjectionCheckpoint.Start, await defaultStore.LoadCheckpointAsync(identity, ct));
    }

    internal sealed class HistoryProjector(
        IProjectionStore store,
        IDomainEventReader source,
        List<(IProjectionStore Store, DomainEventRecord Record)> observed
    ) : IProjectorHandler<UserCreated>
    {
        public async ValueTask<Result> HandleAsync(IProjectorContext<UserCreated> context, CancellationToken ct)
        {
            var record = await source.ReadRecordAsync(context.Source.Stream, context.Source.ResourceOffset, ct);

            if (record is null)
                return RequestError.Unavailable("The injected reader cannot see the given event.");

            observed.Add((store, record with { NextCursor = context.Source.NextCursor }));
            return Result.Success;
        }
    }

    /// <summary>A scenario cannot run twice against its synthetic history.</summary>
    [Fact]
    public async Task ShouldRejectRunGivenScenarioAlreadyRan()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        static void Configure(PortiaBuilder builder)
        {
            _ = builder.Services.AddSingleton<IProjectionStore>(new InMemoryProjectionStore());
            _ = builder.Services.AddScoped(_ => new WelcomeProjector([]));
            _ = builder.AddTestProjector<WelcomeProjector>("welcome", WelcomeProjector.Source);
        }

        var scenario = new ProjectorScenario().Given(new UserCreated(Uuid.CreateVersion4()));
        await scenario.RunAsync<WelcomeProjector>(Configure, ct);

        // Act
        var error = await Record.ExceptionAsync(() => scenario.RunAsync<WelcomeProjector>(Configure, ct));

        // Assert
        Assert.Contains("once", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
    }

    /// <summary>Unknown synthetic cursors are rejected before new history is processed.</summary>
    [Fact]
    public async Task ShouldRejectRunGivenPreExistingProgress()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryProjectionStore();
        var pattern = EventStreamPattern.ForPattern("test", "users");
        var identity = new CheckpointIdentity("welcome", pattern);
        await using (var batch = await store.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), ct))
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("other-history")), ct);

        var users = new List<Uuid>();
        void Configure(PortiaBuilder builder)
        {
            _ = builder.Services.AddSingleton<IProjectionStore>(store);
            _ = builder.Services.AddScoped(_ => new WelcomeProjector(users));
            _ = builder.AddTestProjector<WelcomeProjector>(identity.ComponentName, WelcomeProjector.Source);
        }

        var scenario = new ProjectorScenario().Given(new UserCreated(Uuid.CreateVersion4()));

        // Act
        var error = await Record.ExceptionAsync(() => scenario.RunAsync<WelcomeProjector>(Configure, ct));

        // Assert
        Assert.Contains("existing progress", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
        Assert.Empty(users);
    }

    /// <summary>Interleaved histories keep delivery order and number each aggregate independently.</summary>
    [Fact]
    public async Task ShouldNumberEventsPerAggregateGivenInterleavedHistories()
    {
        // Arrange
        var a = Uuid.CreateVersion4();
        var b = Uuid.CreateVersion4();
        var a1 = new UserCreated(Uuid.CreateVersion4());
        var a2 = new UserCreated(Uuid.CreateVersion4());
        var b1 = new UserCreated(Uuid.CreateVersion4());
        var scenario = new ProjectorScenario().Given(a, a1).Given(b, b1).Given(a, a2);
        var seen = new List<Uuid>();
        var handler = new WelcomeProjector(seen);
        var projector = WelcomeProjector.Create(handler, scenario.Store);

        // Act
        await scenario.RunAsync(projector, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal([(a, 1UL), (b, 1UL), (a, 2UL)],
            new[] { a1, b1, a2 }.Select(ev => (ev.Metadata.AggregateId, ev.Metadata.AggregateVersion)));
        Assert.Equal([a1.UserId, b1.UserId, a2.UserId], seen);
    }

    /// <summary>Finite histories drain beyond the runtime pass budget without gaps or duplicate effects.</summary>
    [Theory]
    [InlineData(4097)]
    [InlineData(8193)]
    public async Task ShouldDrainHistoryGivenBoundedPasses(int count)
    {
        // Arrange
        var ids = Enumerable.Range(0, count).Select(_ => Uuid.CreateVersion4()).ToArray();
        var scenario = new ProjectorScenario().Given(ids.Select(id => (DomainEvent)new UserCreated(id)).ToArray());
        var users = new List<Uuid>();
        var handler = new WelcomeProjector(users);
        var projector = WelcomeProjector.Create(handler, scenario.Store);

        // Act
        await scenario.RunAsync(projector, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(ids, users);
        var checkpoint =
            await scenario.Store.LoadCheckpointAsync(new CheckpointIdentity(projector.Name, projector.Pattern), TestContext.Current.CancellationToken);
        Assert.NotEqual(ProjectionCheckpoint.Start, checkpoint);
    }

    /// <summary>Every given event is projected, in order.</summary>
    [Fact]
    public async Task ShouldProjectGivenEventsInOrder()
    {
        // Arrange
        var first = Uuid.CreateVersion4();
        var second = Uuid.CreateVersion4();
        var users = new List<Uuid>();
        var scenario = new ProjectorScenario().Given(new UserCreated(first), new UserCreated(second));

        // Act
        await scenario.RunAsync(WelcomeProjector.Create(new WelcomeProjector(users), scenario.Store), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal([first, second], users);
    }

    /// <summary>A tenant-scoped projector requires an explicit tenant.</summary>
    [Fact]
    public async Task ShouldRejectRunGivenTenantMissing()
    {
        // Arrange
        var users = new List<Uuid>();
        void Configure(PortiaBuilder builder)
        {
            _ = builder.Services.AddSingleton<IProjectionStore>(new InMemoryProjectionStore());
            _ = builder.Services.AddScoped(_ => new WelcomeProjector(users));
            _ = builder.AddTestProjector<WelcomeProjector>("welcome", WelcomeProjector.TenantSource);
        }

        var scenario = new ProjectorScenario().Given(new UserCreated(Uuid.CreateVersion4()));

        // Act
        var error = await Record.ExceptionAsync(() =>
            scenario.RunAsync<WelcomeProjector>(Configure, TestContext.Current.CancellationToken));

        // Assert
        Assert.Contains("explicit tenant", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
        Assert.Empty(users);
    }

    /// <summary>A caller-selected tenant binds the projector and supplies matching event streams.</summary>
    [Fact]
    public async Task ShouldRunProjectorGivenChosenTenant()
    {
        // Arrange
        var tenant = new TenantId(Uuid.CreateVersion4().ToString());
        var users = new List<Uuid>();
        var scenario = new ProjectorScenario(tenant).Given(new UserCreated(Uuid.CreateVersion4()));
        var handler = new WelcomeProjector(users);
        var projector = WelcomeProjector.Create(handler, scenario.Store, EventStreamPattern.ForTenant("users"));

        // Act
        await scenario.RunAsync(projector, TestContext.Current.CancellationToken);

        // Assert
        Assert.Single(users);
        Assert.Equal(tenant.Value, projector.Pattern.Realm);
    }

    /// <summary>A chosen stream resource reaches the projector, so resource-dependent behavior is covered.</summary>
    [Fact]
    public async Task ShouldDeliverChosenResourceGivenStreamResource()
    {
        // Arrange
        var first = Uuid.CreateVersion4();
        var second = Uuid.CreateVersion4();
        var third = Uuid.CreateVersion4();
        var users = new List<Uuid>();
        var scenario = new ProjectorScenario()
            .Given("owner-a.record-1", new UserCreated(first))
            .Given("owner-b.record-2", new UserCreated(second))
            .Given("owner-a.record-1", new UserCreated(third));
        var handler = new WelcomeProjector(users);
        var projector = WelcomeProjector.Create(handler, scenario.Store);

        // Act
        await scenario.RunAsync(projector, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal([first, second, third], users);
        Assert.Equal(["owner-a.record-1", "owner-b.record-2", "owner-a.record-1"], handler.StreamResources);
    }

    /// <summary>Bare events on a chosen resource form that stream's own aggregate, numbered from one.</summary>
    [Fact]
    public async Task ShouldNumberEventsPerStreamGivenStreamResources()
    {
        // Arrange
        var a1 = new UserCreated(Uuid.CreateVersion4());
        var b1 = new UserCreated(Uuid.CreateVersion4());
        var a2 = new UserCreated(Uuid.CreateVersion4());
        var bare = new UserCreated(Uuid.CreateVersion4());
        var scenario = new ProjectorScenario().Given("a", a1).Given("b", b1).Given("a", a2).Given(bare);

        // Act
        await scenario.RunAsync(WelcomeProjector.Create(new WelcomeProjector([]), scenario.Store), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal([1UL, 1UL, 2UL, 1UL],
            new[] { a1, b1, a2, bare }.Select(ev => ev.Metadata.AggregateVersion));
        Assert.Equal(a1.Metadata.AggregateId, a2.Metadata.AggregateId);
        Assert.Equal(3, new[] { a1, b1, bare }.Select(ev => ev.Metadata.AggregateId).Distinct().Count());
    }

    /// <summary>
    ///     A chosen resource the projector's pattern excludes is rejected, because the projector would silently
    ///     never receive those events.
    /// </summary>
    [Fact]
    public async Task ShouldRejectRunGivenResourceOutsidePattern()
    {
        // Arrange
        var scenario = new ProjectorScenario().Given("other", new UserCreated(Uuid.CreateVersion4()));
        var handler = new WelcomeProjector([]);
        var projector = WelcomeProjector.Create(handler, scenario.Store, EventStreamPattern.ForPattern("test", "users", "one"));

        // Act
        var exception = await Record.ExceptionAsync(() => scenario.RunAsync(projector, TestContext.Current.CancellationToken));

        // Assert
        var error = Assert.IsType<InvalidOperationException>(exception);
        Assert.Contains("'other'", error.Message, StringComparison.Ordinal);
    }

    /// <summary>A chosen resource must be a valid stream segment.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("a/b")]
    [InlineData("*")]
    public void ShouldRejectGivenGivenInvalidResource(string resource)
    {
        // Arrange
        var scenario = new ProjectorScenario();

        // Act
        var exception = Record.Exception(() => scenario.Given(resource, new UserCreated(Uuid.CreateVersion4())));

        // Assert
        _ = Assert.IsAssignableFrom<ArgumentException>(exception);
    }

    /// <summary>The optional tenant cannot be the uninitialized value of the tenant struct.</summary>
    [Fact]
    public void ShouldRejectScenarioGivenUninitializedTenant()
    {
        // Arrange
        var tenant = default(TenantId);

        // Act
        var error = Record.Exception(() => new ProjectorScenario(tenant));

        // Assert
        _ = Assert.IsAssignableFrom<ArgumentException>(error);
    }
}
