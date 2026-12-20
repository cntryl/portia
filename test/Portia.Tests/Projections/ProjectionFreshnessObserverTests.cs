namespace Cntryl.Portia;

/// <summary>Verifies the evidence used to measure a captured projection snapshot.</summary>
public sealed class ProjectionFreshnessObserverTests
{
    static readonly CheckpointIdentity Identity = new("stock", EventStreamPattern.ForPattern("north", "inventory"), "candidate");
    static readonly DateTimeOffset SampleTime = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Binding selects one tenant while preserving the component, resource, and generation.</summary>
    [Theory]
    [InlineData("north", null)]
    [InlineData("south", "candidate")]
    public void ShouldPreserveProjectionIdentityGivenTenantTemplate(string realm, string? generation)
    {
        // Arrange
        var identity = new CheckpointIdentity("stock", EventStreamPattern.ForTenant("inventory", "item"), generation);

        // Act
        var bound = identity.BindTenant(new TenantId(realm));

        // Assert
        Assert.Equal(new CheckpointIdentity("stock", EventStreamPattern.ForPattern(realm, "inventory", "item"), generation), bound);
        Assert.True(identity.Pattern.IsTenantTemplate);
    }

    /// <summary>A fixed source only serves the tenant that owns its configured realm.</summary>
    [Fact]
    public void ShouldRejectDifferentTenantGivenFixedSource()
    {
        // Arrange
        var tenant = new TenantId("south");

        // Act
        var error = Record.Exception(() => Identity.BindTenant(tenant));

        // Assert
        Assert.Equal("tenant", Assert.IsType<ArgumentException>(error).ParamName);
    }

    /// <summary>A matching tenant can continue to use the fixed identity.</summary>
    [Fact]
    public void ShouldReturnSameIdentityGivenMatchingTenantAndFixedSource()
    {
        // Arrange
        var tenant = new TenantId("north");

        // Act
        var bound = Identity.BindTenant(tenant);

        // Assert
        Assert.Same(Identity, bound);
    }

    /// <summary>A snapshot record supplies model and source evidence to one freshness observation call.</summary>
    [Fact]
    public async Task ShouldObserveCapturedSnapshotGivenOneSnapshotRecord()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryEventStore();
        var source = await AppendAsync(store, "north", ct);
        var checkpoint = new ProjectionCheckpoint(await store.GetTailCursorAsync(Identity.Pattern, ct));
        var snapshot = new ProjectionSnapshot<string>("25", Identity, checkpoint, source);
        var observer = new ProjectionFreshnessObserver(store);

        // Act
        var observation = (await observer.ObserveAsync<string>(snapshot, ct)).Value;

        // Assert
        Assert.Equal("25", observation.Model);
        Assert.Equal(ProjectionFreshnessStatus.CaughtUp, observation.Freshness.Status);
    }

    /// <summary>The caught-up read binds the identity and returns only a confirmed model.</summary>
    [Theory]
    [InlineData(true, "25")]
    [InlineData(true, null)]
    [InlineData(false, "25")]
    [InlineData(null, "25")]
    public async Task ShouldReturnModelOnlyGivenCaughtUpEvidence(bool? caughtUp, string? model)
    {
        // Arrange
        var tenant = new TenantId("north");
        var template = new CheckpointIdentity("stock", EventStreamPattern.ForTenant("inventory"), "candidate");
        var ct = TestContext.Current.CancellationToken;
        List<CheckpointIdentity> reads = [];
        var progress = new ProgressProbe(cursor => new EventStreamProgress(cursor, null, null, caughtUp, SampleTime));
        var observer = new ProjectionFreshnessObserver(progressReader: progress);

        // Act
        var result = await observer.ReadCaughtUpAsync<string?>(template, tenant, (identity, _) =>
        {
            reads.Add(identity);
            Result<ProjectionSnapshot<string?>> snapshot = new ProjectionSnapshot<string?>(model, identity, ProjectionCheckpoint.Start, null);
            return ValueTask.FromResult(snapshot);
        }, ct);

        // Assert
        Assert.Equal(Identity, Assert.Single(reads));
        Assert.Equal((Identity.Pattern, EventCursor.Start), Assert.Single(progress.Samples));

        if (caughtUp is true)
        {
            Assert.True(result.IsSuccess);
            Assert.Equal(model, result.Value);
        }
        else
        {
            Assert.Equal(RequestErrorKind.Unavailable, result.Error?.Kind);
            Assert.True(result.Error?.IsTransient);
        }
    }

    /// <summary>A store failure reaches the caller without a separate source sample.</summary>
    [Fact]
    public async Task ShouldPreserveStoreErrorGivenCaughtUpReadCannotLoadSnapshot()
    {
        // Arrange
        Result<ProjectionSnapshot<string>> read = RequestError.Unavailable("The read model is being rebuilt.");
        var progress = new ProgressProbe(_ => throw new InvalidOperationException("Unexpected progress sample."));
        var observer = new ProjectionFreshnessObserver(progressReader: progress);

        // Act
        var result = await observer.ReadCaughtUpAsync(Identity, new TenantId("north"), (_, _) => ValueTask.FromResult(read),
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Same(read.Error, result.Error);
        Assert.Empty(progress.Samples);
    }

    /// <summary>A snapshot for another tenant or projection generation cannot satisfy the read.</summary>
    [Theory]
    [InlineData("south", "candidate")]
    [InlineData("north", "old")]
    public async Task ShouldRejectSnapshotGivenDifferentIdentity(string tenant, string generation)
    {
        // Arrange
        var actual = new CheckpointIdentity("stock", EventStreamPattern.ForPattern(tenant, "inventory"), generation);
        Result<ProjectionSnapshot<int>> read = new ProjectionSnapshot<int>(25, actual, ProjectionCheckpoint.Start, null);
        var progress = new ProgressProbe(cursor => new EventStreamProgress(cursor, cursor, 0, true, SampleTime));
        var observer = new ProjectionFreshnessObserver(progressReader: progress);

        // Act
        var result = await observer.ReadCaughtUpAsync(Identity, new TenantId("north"), (_, _) => ValueTask.FromResult(read),
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(RequestErrorKind.Unavailable, result.Error?.Kind);
        Assert.True(result.Error?.IsTransient);
        Assert.Empty(progress.Samples);
    }

    /// <summary>Cancellation after the snapshot read prevents a source sample.</summary>
    [Fact]
    public async Task ShouldPropagateCancellationGivenSnapshotArrivesAfterCallerCancels()
    {
        // Arrange
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var progress = new ProgressProbe(cursor => new EventStreamProgress(cursor, cursor, 0, true, SampleTime));
        var observer = new ProjectionFreshnessObserver(progressReader: progress);

        // Act
        var error = await Record.ExceptionAsync(async () => await observer.ReadCaughtUpAsync<int>(Identity, new TenantId("north"),
            (identity, _) =>
            {
                cancellation.Cancel();
                Result<ProjectionSnapshot<int>> snapshot = new ProjectionSnapshot<int>(25, identity, ProjectionCheckpoint.Start, null);
                return ValueTask.FromResult(snapshot);
            }, cancellation.Token));

        // Assert
        Assert.Equal(cancellation.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        Assert.Empty(progress.Samples);
    }

    /// <summary>A fatal source fault propagates even when a source adapter wraps it.</summary>
    [Fact]
    public async Task ShouldPropagateFatalFaultGivenSourceProbeFails()
    {
        // Arrange
#pragma warning disable CA2201 // Synthetic fatal exception exercises classification without runtime exhaustion.
        var failure = new InvalidOperationException("Progress probe failed.", new OutOfMemoryException("Synthetic runtime fault."));
#pragma warning restore CA2201
        Result<ProjectionSnapshot<int>> read = new ProjectionSnapshot<int>(25, Identity, ProjectionCheckpoint.Start, null);
        var observer = new ProjectionFreshnessObserver(progressReader: new ProgressProbe(_ => throw failure));

        // Act
        var error = await Record.ExceptionAsync(async () => await observer.ReadCaughtUpAsync(Identity, new TenantId("north"),
            (_, _) => ValueTask.FromResult(read), TestContext.Current.CancellationToken));

        // Assert
        Assert.Same(failure, error);
    }

    /// <summary>A repository failure flows through freshness observation without sampling source state.</summary>
    [Fact]
    public async Task ShouldPreserveRepositoryErrorGivenSnapshotReadFails()
    {
        // Arrange
        var failure = RequestError.Unavailable("The read model is being rebuilt.");
        Result<ProjectionSnapshot<string?>> read = failure;
        var progress = new ProgressProbe(_ => throw new InvalidOperationException("Unexpected progress sample."));
        var observer = new ProjectionFreshnessObserver(progressReader: progress);

        // Act
        var observation = await observer.ObserveAsync(read, TestContext.Current.CancellationToken);

        // Assert
        Assert.Same(failure, observation.Error);
        Assert.Empty(progress.Samples);
    }

    /// <summary>An unavailable source probe is distinguishable from missing source evidence.</summary>
    [Fact]
    public async Task ShouldReportSourceUnavailableDiagnosticGivenNoProgressReader()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var observer = new ProjectionFreshnessObserver();
        var snapshot = new ProjectionSnapshot<int>(
            25, Identity,
            new ProjectionCheckpoint(new EventCursor("1")),
            new DomainEventPosition(
                new EventStreamAddress("north", "inventory", "stock"),
                0,
                Uuid.CreateVersion4()));

        // Act
        var observation = (await observer.ObserveAsync<int>(snapshot, ct)).Value;

        // Assert
        Assert.Equal(ProjectionFreshnessStatus.Unknown, observation.Freshness.Status);
        Assert.Equal(ProjectionFreshnessDiagnostic.SourceUnavailable, observation.Freshness.Diagnostic);
    }

    /// <summary>A dedicated progress reader samples the captured checkpoint and can prove a lower bound.</summary>
    [Fact]
    public async Task ShouldReportLowerBoundGivenDedicatedProgressReader()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryEventStore();
        var source = await AppendAsync(store, "north", ct);
        var checkpoint = new ProjectionCheckpoint(await store.GetTailCursorAsync(Identity.Pattern, ct));
        var progress = new ProgressProbe(cursor => new EventStreamProgress(cursor, null, null, false, SampleTime, 7));
        var services = new ServiceCollection();
        _ = services.AddPortia();
        _ = services.AddSingleton<IDomainEventReader>(store);
        _ = services.AddSingleton<IDomainEventProgressReader>(progress);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var observer = scope.ServiceProvider.GetRequiredService<ProjectionFreshnessObserver>();

        // Act
        var observation = (await observer.ObserveAsync<int>(new ProjectionSnapshot<int>(25, Identity, checkpoint, source), ct)).Value;

        // Assert
        Assert.Equal((Identity.Pattern, checkpoint.Cursor), Assert.Single(progress.Samples));
        Assert.Equal(25, observation.Model);
        Assert.Equal(new ProjectionFreshness(ProjectionFreshnessStatus.Behind, null, 7, SampleTime), observation.Freshness);
    }

    /// <summary>The fallback source capability counts only records selected by the bound pattern.</summary>
    [Theory]
    [InlineData("south", ProjectionFreshnessStatus.CaughtUp, 0UL)]
    [InlineData("north", ProjectionFreshnessStatus.Behind, 1UL)]
    public async Task ShouldReportExactProgressGivenBoundTenant(string appendRealm, ProjectionFreshnessStatus status, ulong pending)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryEventStore();
        var source = await AppendAsync(store, "north", ct);
        var checkpoint = new ProjectionCheckpoint(await store.GetTailCursorAsync(Identity.Pattern, ct));
        _ = await AppendAsync(store, appendRealm, ct);
        var observer = new ProjectionFreshnessObserver(store);

        // Act
        var observation = (await observer.ObserveAsync<int>(new ProjectionSnapshot<int>(25, Identity, checkpoint, source), ct)).Value;

        // Assert
        Assert.Equal(25, observation.Model);
        Assert.Equal(status, observation.Freshness.Status);
        Assert.Equal(pending, observation.Freshness.PendingEvents);
        Assert.Equal(pending, observation.Freshness.PendingEventsLowerBound);
        Assert.NotNull(observation.Freshness.ObservedAt);
    }

    /// <summary>Missing, out-of-scope, or mismatched source evidence cannot confirm progress.</summary>
    [Theory]
    [InlineData("missing")]
    [InlineData("other-tenant")]
    [InlineData("other-cursor")]
    [InlineData("other-event")]
    public async Task ShouldReportUnknownGivenUnverifiedEvidence(string failure)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryEventStore();
        var committed = await AppendAsync(store, "north", ct);
        var checkpoint = new ProjectionCheckpoint(await store.GetTailCursorAsync(Identity.Pattern, ct));
        var source = failure switch
        {
            "missing" => null,
            "other-tenant" => await AppendAsync(store, "south", ct),
            "other-event" => committed with { EventId = Uuid.CreateVersion4() },
            _ => committed
        };
        var progress = new ProgressProbe(cursor => new EventStreamProgress(
            failure == "other-cursor" ? EventCursor.Start : cursor, cursor, 0, true, SampleTime));
        var observer = new ProjectionFreshnessObserver(store, progress);

        // Act
        var observation = (await observer.ObserveAsync<int>(new ProjectionSnapshot<int>(25, Identity, checkpoint, source), ct)).Value;

        // Assert
        Assert.Equal(25, observation.Model);
        Assert.Equal(ProjectionFreshnessStatus.Unknown, observation.Freshness.Status);
        Assert.Null(observation.Freshness.PendingEvents);
        Assert.Null(observation.Freshness.PendingEventsLowerBound);
    }

    /// <summary>Contradictory counts are discarded and inconclusive evidence retains any valid counts.</summary>
    [Theory]
    [InlineData(1UL, 2UL, null, null)]
    [InlineData(null, 1UL, true, null)]
    [InlineData(null, null, null, null)]
    [InlineData(0UL, 0UL, null, 0UL)]
    public async Task ShouldReportMissingEvidenceGivenUnusableProgress(
        ulong? pending,
        ulong? lowerBound,
        bool? caughtUp,
        ulong? expectedPending
    )
    {
        // Arrange
        var snapshot = new ProjectionSnapshot<string>("25", Identity, ProjectionCheckpoint.Start, null);
        var progress = new ProgressProbe(cursor => new EventStreamProgress(cursor, null, pending, caughtUp, SampleTime, lowerBound));
        var observer = new ProjectionFreshnessObserver(progressReader: progress);

        // Act
        var observation = (await observer.ObserveAsync<string>(snapshot, TestContext.Current.CancellationToken)).Value;

        // Assert
        Assert.Same(snapshot.Model, observation.Model);
        Assert.Equal(new ProjectionFreshness(ProjectionFreshnessStatus.Unknown, expectedPending, expectedPending, SampleTime)
        {
            Diagnostic = ProjectionFreshnessDiagnostic.SourceEvidenceMissing
        }, observation.Freshness);
    }

    /// <summary>An unavailable progress capability or expired cursor leaves the model available.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldPreserveAbsentModelGivenUnavailableMeasurement(bool expiredCursor)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryEventStore();
        var observer = expiredCursor
            ? new ProjectionFreshnessObserver(store, new ProgressProbe(_ => throw new InvalidEventCursorException()))
            : new ProjectionFreshnessObserver();

        // Act
        var snapshot = new ProjectionSnapshot<string?>(null, Identity, ProjectionCheckpoint.Start, null);
        var observation = (await observer.ObserveAsync<string?>(snapshot, ct)).Value;

        // Assert
        Assert.Null(observation.Model);
        var expectedDiagnostic = expiredCursor
            ? ProjectionFreshnessDiagnostic.InvalidSourceCursor
            : ProjectionFreshnessDiagnostic.SourceUnavailable;
        Assert.Equal(ProjectionFreshnessStatus.Unknown, observation.Freshness.Status);
        Assert.Equal(expectedDiagnostic, observation.Freshness.Diagnostic);
    }

    /// <summary>Cancellation during progress sampling is returned to the caller.</summary>
    [Fact]
    public async Task ShouldPropagateCancellationGivenCanceledSample()
    {
        // Arrange
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var observer = new ProjectionFreshnessObserver(progressReader: new ProgressProbe(_ =>
        {
            cancellation.Cancel();
            return new EventStreamProgress(EventCursor.Start, EventCursor.Start, 0, true, SampleTime);
        }));

        // Act
        var error = await Record.ExceptionAsync(async () => await observer.ObserveAsync<int>(
            new ProjectionSnapshot<int>(25, Identity, ProjectionCheckpoint.Start, null), cancellation.Token));

        // Assert
        Assert.Equal(cancellation.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
    }

    static async ValueTask<DomainEventPosition> AppendAsync(InMemoryEventStore store, string realm, CancellationToken ct)
    {
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress(realm, "inventory", id.ToString());
        var change = DomainEventSeed.Attach(new StockChanged(), id, 1);
        await store.AppendAsync(stream, 0, [change], ct);
        return new DomainEventPosition(stream, 0, change.Metadata.EventId);
    }

    sealed record StockChanged : DomainEvent;

    sealed class ProgressProbe(Func<EventCursor, EventStreamProgress> sample) : IDomainEventProgressReader
    {
        internal List<(EventStreamPattern Pattern, EventCursor Cursor)> Samples { get; } = [];

        public ValueTask<EventStreamProgress> GetProgressAsync(EventStreamPattern pattern, EventCursor position, CancellationToken ct)
        {
            Samples.Add((pattern, position));
            return ValueTask.FromResult(sample(position));
        }
    }
}
