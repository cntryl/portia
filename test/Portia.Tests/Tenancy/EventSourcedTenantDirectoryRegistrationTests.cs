namespace Cntryl.Portia;

/// <summary>
///     Verifies <see cref="PortiaBuilder.AddEventSourcedTenantDirectory{TStartEvent, TStopEvent}" /> composes the
///     event-sourced directory from what the host already registers, so an application names its lifecycle
///     events once instead of constructing the directory by hand.
/// </summary>
public sealed class EventSourcedTenantDirectoryRegistrationTests
{
    static readonly EventStreamPattern Registry = EventStreamPattern.ForPattern("global", "tenants", "registry");

    /// <summary>The directory reads tenant lifecycle events through the registered event reader.</summary>
    [Fact]
    public async Task ShouldReadTenantsGivenRegisteredReader()
    {
        // Arrange
        var events = new InMemoryEventStore();
        await RegisterAsync(events, "acme");
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(events);
        _ = services.AddPortia()
            .AddEventSourcedTenantDirectory<TenantRegistered, TenantDeregistered>(Registry, GetTenantId);
        await using var provider = services.BuildServiceProvider();

        // Act
        var directory = provider.GetRequiredService<ITenantDirectory>();

        // Assert
        _ = Assert.IsType<EventSourcedTenantDirectory<TenantRegistered, TenantDeregistered>>(directory);
        Assert.Equal([new TenantId("acme")], await directory.GetActiveTenantsAsync(TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    /// <summary>A registered snapshot store is used, so a restart resumes from the saved roster.</summary>
    [Fact]
    public async Task ShouldSnapshotGivenRegisteredStore()
    {
        // Arrange
        var events = new InMemoryEventStore();
        await RegisterAsync(events, "acme");
        var snapshots = new FitzKvTenantDirectorySnapshotStore(new FakeKvClient(), "kv://global/tenants/snapshots");
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(events);
        _ = services.AddSingleton<ITenantDirectorySnapshotStore>(snapshots);
        _ = services.AddPortia()
            .AddEventSourcedTenantDirectory<TenantRegistered, TenantDeregistered>(Registry, GetTenantId);
        await using var provider = services.BuildServiceProvider();

        _ = await provider.GetRequiredService<ITenantDirectory>().GetActiveTenantsAsync(TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        // Act
        var snapshot = await snapshots.LoadAsync(Registry, TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(snapshot);
        Assert.Equal([new TenantId("acme")], snapshot.ActiveTenants);
    }

    /// <summary>A directory the application registered itself wins over the event-sourced one.</summary>
    [Fact]
    public void ShouldKeepApplicationDirectoryGivenApplicationRegisteredDirectory()
    {
        // Arrange
        var fixedDirectory = new FixedTenantDirectory(new TenantId("demo"));
        var services = new ServiceCollection();
        _ = services.AddSingleton<ITenantDirectory>(fixedDirectory);
        _ = services.AddPortia()
            .AddEventSourcedTenantDirectory<TenantRegistered, TenantDeregistered>(Registry, GetTenantId);

        // Act
        using var provider = services.BuildServiceProvider();

        // Assert
        Assert.Same(fixedDirectory, provider.GetRequiredService<ITenantDirectory>());
    }

    /// <summary>One committed removal closes request admission and cancels the active workload.</summary>
    [Fact]
    public async Task ShouldCloseAdmissionAndStopWorkGivenTenantRevocation()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var events = new InMemoryEventStore();
        var tenant = new TenantId("acme");
        await RegisterAsync(events, tenant.Value);
        await using var app = new ApplicationFixture(builder =>
        {
            _ = builder.Services.AddSingleton<IDomainEventReader>(events);
            _ = builder.AddEventSourcedTenantDirectory<TenantRegistered, TenantDeregistered>(
                Registry, GetTenantId);
            _ = builder.AddRequestHandler<TenantScopedCommandHandler>();
        });
        var directory = app.Services.GetRequiredService<ITenantDirectory>();
        var runner = new MultiTenantRunner(directory);
        var started = new TaskCompletionSource<TenantId>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource<TenantId>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var run = runner.RunAsync(
            (id, token) =>
            {
                started.TrySetResult(id);
                return Task.Delay(Timeout.InfiniteTimeSpan, token);
            },
            (id, _) =>
            {
                stopped.TrySetResult(id);
                return Task.CompletedTask;
            }, lifetime.Token);
        var request = new TenantScopedCommand(tenant);
        var revoked = new TenantDeregistered(tenant.Value);
        revoked.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), Uuid.CreateVersion4(), 2,
            DateTimeOffset.UnixEpoch));

        // Act
        Result active;
        Result inactive;
        TenantId initialWork;
        TenantId stoppedWork;

        try
        {
            initialWork = await started.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            active = await app.SendAsync(request, RequestActor.System, ct);
            await events.AppendAsync(new EventStreamAddress("global", "tenants", "registry"), 1, [revoked], ct);
            inactive = await app.SendAsync(request, RequestActor.System, ct);
            stoppedWork = await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
        finally
        {
            await lifetime.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }

        // Assert
        Assert.Equal(tenant, initialWork);
        Assert.Equal(tenant, stoppedWork);
        Assert.True(active.IsSuccess);
        Assert.Equal(RequestErrorKind.Validation, inactive.Error?.Kind);
    }

    static async Task RegisterAsync(InMemoryEventStore events, string tenant)
    {
        var ev = new TenantRegistered(tenant);
        ev.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), Uuid.CreateVersion4(), 1,
            DateTimeOffset.UtcNow));
        await events.AppendAsync(new EventStreamAddress("global", "tenants", "registry"), 0, [ev]);
    }

    static TenantId GetTenantId(DomainEvent ev) => ev switch
    {
        TenantRegistered registered => new TenantId(registered.TenantId),
        TenantDeregistered deregistered => new TenantId(deregistered.TenantId),
        _ => throw new InvalidOperationException($"Unexpected event type '{ev.GetType()}'.")
    };
}
