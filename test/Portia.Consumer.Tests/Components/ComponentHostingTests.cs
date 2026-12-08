using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia.Consumer;

public sealed partial class ComponentHostingTests
{
    [Fact]
    public async Task ShouldOverrideConstructorIdentityGivenHostedRegistrationName()
    {
        // Arrange
        var services = ConsumerHost.CreateServices();
        _ = services.AddPortia().AddReactor<FirstReactor>("upgraded-reactor", FirstReactor.Source).AddWorkers()
            .UseSingleProcessWorkloads();
        await using var provider = ConsumerHost.Build(services);

        // Act
        await ConsumerHost.SeedAsync(provider, Uuid.CreateVersion4());

        // Assert
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());

        try
        {
            await worker.StartAsync(TestContext.Current.CancellationToken);
            await provider.GetRequiredService<ConsumerHost.Effects>().WaitForAsync("upgraded-reactor");
        }
        finally
        {
            await worker.StopAsync(TestContext.Current.CancellationToken);
            worker.Dispose();
        }


        var effect = Assert.Single(provider.GetRequiredService<ConsumerHost.Effects>().Items);
        Assert.Equal("upgraded-reactor", effect.Component);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldWakeWorkloadGivenCompletedWorkloadWhenStreamNotificationArrives(bool projector)
    {
        // Arrange
        var changes = new Changes();
        var services = ConsumerHost.CreateServices();
        _ = services.AddSingleton<IDomainEventNotifier>(changes);
        var portia = services.AddPortia();
        _ = (projector
                ? portia.AddTestProjector<FirstProjector>("first-projector", FirstProjector.Source,
                    o => o.PollInterval = TimeSpan.FromDays(1))
                : portia.AddReactor<FirstReactor>("first-reactor", FirstReactor.Source,
                    o => o.PollInterval = TimeSpan.FromDays(1)))
            .AddWorkers().UseSingleProcessWorkloads();
        await using var provider = ConsumerHost.Build(services);
        var effects = provider.GetRequiredService<ConsumerHost.Effects>();
        var id = Uuid.CreateVersion4();

        // Act
        await ConsumerHost.SeedAsync(provider, id);

        // Assert
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());

        try
        {
            await worker.StartAsync(TestContext.Current.CancellationToken);
            await changes.Subscribed.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            await effects.WaitForAsync(projector ? "first-projector" : "first-reactor");
            await ConsumerHost.SeedAsync(provider, id, 1);
            changes.Signal();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));

            while (effects.Items.Count < 2)
                await Task.Delay(10, timeout.Token);
        }
        finally
        {
            await worker.StopAsync(TestContext.Current.CancellationToken);
            (worker as IDisposable)?.Dispose();
        }


        Assert.Equal(2, effects.Items.Count);
        Assert.Equal(2, effects.Items.Select(item => item.ScopeId).Distinct().Count());
        Assert.Equal(1, changes.SubscriptionCount);
        Assert.Equal(1, changes.DisposalCount);
    }

    [Fact]
    public async Task ShouldRecreateSubscriptionGivenBrokenNotificationSubscriptionBeforeNextPass()
    {
        // Arrange
        var clock = new ManualClock();
        var changes = new Changes { FailNextWait = true };
        var services = ConsumerHost.CreateServices();
        _ = services.AddSingleton<TimeProvider>(clock);
        _ = services.AddSingleton<IDomainEventNotifier>(changes);
        _ = services.AddPortia().AddTestProjector<FirstProjector>("first-projector", FirstProjector.Source,
            options =>
            {
                options.PollInterval = TimeSpan.FromSeconds(1);
                options.BackstopInterval = TimeSpan.FromSeconds(1);
            }).AddWorkers().UseSingleProcessWorkloads();
        await using var provider = ConsumerHost.Build(services);

        // Act
        await ConsumerHost.SeedAsync(provider, Uuid.CreateVersion4());

        // Assert
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());

        try
        {
            await worker.StartAsync(TestContext.Current.CancellationToken);
            // Two delays reach the clock: first the wait's jittered backstop, then the poll interval
            // before the broken subscription is recreated. Advancing has to happen after the
            // second one is scheduled — a timer registered after the advance is due a further
            // interval out and never fires — so wait for both rather than for the disposal that
            // sits between them.
            Assert.InRange(await clock.WaitForDelayAsync(TestContext.Current.CancellationToken),
                TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1));
            Assert.Equal(TimeSpan.FromSeconds(1), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
            Assert.Equal(1, changes.SubscriptionCount);
            Assert.Equal(1, changes.DisposalCount);
            clock.Advance(TimeSpan.FromSeconds(1));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));

            while (changes.SubscriptionCount < 2)
                await Task.Delay(10, timeout.Token);
        }
        finally
        {
            await worker.StopAsync(TestContext.Current.CancellationToken);
            (worker as IDisposable)?.Dispose();
        }


        Assert.Equal(2, changes.SubscriptionCount);
        Assert.Equal(2, changes.DisposalCount);
    }

    [Fact]
    public async Task ShouldFallBackToPollingGivenFailingNotificationSubscription()
    {
        // Arrange
        var changes = new Changes { FailSubscriptions = true };
        var services = ConsumerHost.CreateServices();
        _ = services.AddSingleton<IDomainEventNotifier>(changes);
        _ = services.AddPortia().AddTestProjector<FirstProjector>("first-projector", FirstProjector.Source, options =>
        {
            options.FailureAttemptLimit = 1;
            options.PollInterval = TimeSpan.FromMilliseconds(20);
        }).AddWorkers().UseSingleProcessWorkloads();
        await using var provider = ConsumerHost.Build(services);

        // Act
        await ConsumerHost.SeedAsync(provider, Uuid.CreateVersion4());

        // Assert
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());

        try
        {
            await worker.StartAsync(TestContext.Current.CancellationToken);
            await provider.GetRequiredService<ConsumerHost.Effects>().WaitForAsync("first-projector");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));

            while (changes.SubscriptionCount < 3)
                await Task.Delay(10, timeout.Token);
            // Retrying every 20ms poll would make about fifty attempts in this second; backing off
            // like a failed pass makes a handful.

            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

            Assert.InRange(changes.SubscriptionCount, 3, 12);
            Assert.False(worker.ExecuteTask?.IsCompleted);
        }
        finally
        {
            await worker.StopAsync(TestContext.Current.CancellationToken);
            worker.Dispose();
        }
    }

    [Fact]
    public async Task ShouldRetainSubscriptionPatternGivenScopedComponentThatChangesIt()
    {
        // Arrange
        var changes = new Changes();
        var services = ConsumerHost.CreateServices();
        _ = services.AddSingleton<IDomainEventNotifier>(changes);
        _ = services.AddSingleton<PatternSequence>();
        _ = services.AddPortia().AddTestProjector<ChangingPatternProjector>("ChangingPatternProjector",
            ChangingPatternProjector.Source, options =>
            {
                options.FailureAttemptLimit = 1;
                options.PollInterval = TimeSpan.FromDays(1);
            }).AddWorkers().UseSingleProcessWorkloads();

        // Act
        await using var provider = ConsumerHost.Build(services);

        // Assert
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());
        await worker.StartAsync(TestContext.Current.CancellationToken);
        await changes.Subscribed.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        changes.Signal();

        var failure = await Assert.ThrowsAsync<WorkloadFailureException>(async () =>
            await (worker.ExecuteTask ?? throw new InvalidOperationException("The worker did not start.")));

        var message = failure.InnerException?.Message;
        Assert.Contains("changed its event-stream pattern", message, StringComparison.Ordinal);
        // The realm is the tenant for tenant-scoped workloads, so neither pattern's realm may leak.
        Assert.DoesNotContain("first-pattern", message, StringComparison.Ordinal);
        Assert.DoesNotContain("second-pattern", message, StringComparison.Ordinal);
        Assert.Equal(1, changes.SubscriptionCount);
        Assert.Equal(1, changes.DisposalCount);
        worker.Dispose();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("repair")]
    public async Task ShouldPreserveDurableProgressGivenUncertainProjectionCommitAndFailedReload(string? rebuildId)
    {
        // Arrange
        var clock = new ManualClock();
        var services = ConsumerHost.CreateServices();
        _ = services.AddSingleton<TimeProvider>(clock);
        _ = services.AddPortia().AddTestProjector<FirstProjector>("first-projector", FirstProjector.Source,
                o => o.Processing = new ProjectionRunOptions { RebuildId = rebuildId }).AddWorkers()
            .UseSingleProcessWorkloads();
        await using var provider = ConsumerHost.Build(services);
        var storage = provider.GetRequiredService<ConsumerHost.ProjectionStorage>();
        storage.FailAfterCommit = true;
        var effects = provider.GetRequiredService<ConsumerHost.Effects>();

        // Act
        await ConsumerHost.SeedAsync(provider, Uuid.CreateVersion4());

        // Assert
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());

        try
        {
            await worker.StartAsync(TestContext.Current.CancellationToken);

            for (var pass = 1; pass <= 3; pass++)
            {
                Assert.Equal(TimeSpan.FromSeconds(pass == 2 ? 2 : 1), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
                Assert.Equal(pass, storage.LoadAttempts);
                Assert.Equal(rebuildId, Assert.Single(storage.Checkpoints).Key.RebuildId);
                _ = Assert.Single(effects.Items);
                Assert.All(effects.Scopes.Values, Assert.True);

                if (pass < 3)
                {
                    clock.Advance(TimeSpan.FromSeconds(pass));
                }
            }
        }
        finally
        {
            await worker.StopAsync(TestContext.Current.CancellationToken);
            (worker as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public async Task ShouldFaultWorkerGivenPoisonEventWhenAttemptLimitIsReached()
    {
        // Arrange
        var clock = new ManualClock();
        var services = ConsumerHost.CreateServices();
        _ = services.AddSingleton<TimeProvider>(clock);
        var changes = new Changes();
        _ = services.AddSingleton<IDomainEventNotifier>(changes);
        _ = services.AddPortia().AddTestProjector<FirstProjector>("first-projector", FirstProjector.Source, options =>
        {
            options.FailureAttemptLimit = 2;
            options.PollInterval = TimeSpan.FromSeconds(1);
        }).AddWorkers().UseSingleProcessWorkloads();
        await using var provider = ConsumerHost.Build(services);
        provider.GetRequiredService<ConsumerHost.ProjectionStorage>().FailAfterCommit = true;

        // Act
        await ConsumerHost.SeedAsync(provider, Uuid.CreateVersion4());

        // Assert
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());

        await worker.StartAsync(TestContext.Current.CancellationToken);
        Assert.Equal(TimeSpan.FromSeconds(1), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
        clock.Advance(TimeSpan.FromSeconds(1));
        var failure = await Assert.ThrowsAsync<WorkloadFailureException>(async () =>
            await (worker.ExecuteTask ?? throw new InvalidOperationException("The worker did not start.")));

        Assert.Equal(2, failure.Attempts);
        var diagnostic = Assert.IsType<ProcessorFailureException>(failure.InnerException);
        Assert.Equal(ProcessorFailureStage.Loading, diagnostic.Stage);
        Assert.Null(diagnostic.Checkpoint);
        Assert.IsType<InvalidOperationException>(diagnostic.InnerException);
        Assert.Equal(1, changes.SubscriptionCount);
        Assert.Equal(1, changes.DisposalCount);
        (worker as IDisposable)?.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldDisposeComponentScopeGivenActiveComponentWhenCancelled(bool projector)
    {
        // Arrange
        var services = ConsumerHost.CreateServices();
        var reader = new BlockingReader();
        _ = services.AddSingleton<IDomainEventReader>(reader);
        var portia = services.AddPortia();
        _ = (projector
                ? portia.AddTestProjector<FirstProjector>("first-projector", FirstProjector.Source)
                : portia.AddReactor<FirstReactor>("first-reactor", FirstReactor.Source)).AddWorkers()
            .UseSingleProcessWorkloads();

        // Act
        await using var provider = ConsumerHost.Build(services);

        // Assert
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());

        try
        {
            await worker.StartAsync(TestContext.Current.CancellationToken);
            await reader.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
        finally
        {
            await worker.StopAsync(TestContext.Current.CancellationToken);
            (worker as IDisposable)?.Dispose();
        }


        Assert.True(reader.Disposed);
        var scopes = provider.GetRequiredService<ConsumerHost.Effects>().Scopes;
        Assert.Equal(2, scopes.Count); // Startup validation and the active pass each own a scope.
        Assert.All(scopes.Values, Assert.True);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldDisposeScopeAndReloadProgressGivenEachPass(bool projector)
    {
        // Arrange
        var clock = new ManualClock();
        var services = ConsumerHost.CreateServices();
        _ = services.AddSingleton<TimeProvider>(clock);
        var portia = services.AddPortia();
        _ = (projector
                ? portia.AddTestProjector<FirstProjector>("first-projector", FirstProjector.Source)
                : portia.AddReactor<FirstReactor>("first-reactor", FirstReactor.Source)).AddWorkers()
            .UseSingleProcessWorkloads();

        // Act
        await using var provider = ConsumerHost.Build(services);

        // Assert
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());
        var effects = provider.GetRequiredService<ConsumerHost.Effects>();
        var id = Uuid.CreateVersion4();
        await ConsumerHost.SeedAsync(provider, id);

        try
        {
            await worker.StartAsync(TestContext.Current.CancellationToken);
            Assert.Equal(TimeSpan.FromSeconds(1), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
            _ = Assert.Single(effects.Items);
            Assert.All(effects.Scopes.Values, Assert.True);
            await ConsumerHost.SeedAsync(provider, id, 1);
            clock.Advance(TimeSpan.FromSeconds(1));
            _ = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);
            Assert.Equal(2, effects.Items.Count);
            Assert.Equal(2, effects.Items.Select(item => item.ScopeId).Distinct().Count());
            Assert.All(effects.Scopes.Values, Assert.True);
            clock.Advance(TimeSpan.FromSeconds(1));
            _ = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);
            Assert.Equal(2, effects.Items.Count);
        }
        finally
        {
            await worker.StopAsync(TestContext.Current.CancellationToken);
            (worker as IDisposable)?.Dispose();
        }


        Assert.All(effects.Scopes.Values, Assert.True);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldHostBothReactorsGivenConcreteReactorsWithScopes(bool scoped)
    {
        // Arrange
        var services = ConsumerHost.CreateServices(scoped);
        _ = services.AddAccounts();
        _ = services.AddReporting();
        _ = services.AddPortia()
            .AddReactor<FirstReactor>("first-reactor", FirstReactor.Source)
            .AddReactor<SecondReactor>("second-reactor", SecondReactor.Source)
            .AddWorkers().UseSingleProcessWorkloads();
        await using var provider = ConsumerHost.Build(services);
        await ConsumerHost.SeedAsync(provider, Uuid.CreateVersion4());

        // Act
        var workers = provider.GetServices<IHostedService>().OfType<BackgroundService>().ToArray();

        // Assert
        _ = Assert.Single(workers);
        var effects = provider.GetRequiredService<ConsumerHost.Effects>();

        try
        {
            foreach (var worker in workers)
                await worker.StartAsync(TestContext.Current.CancellationToken);

            await effects.WaitForAsync("first-reactor");
            await effects.WaitForAsync("second-reactor");
        }
        finally
        {
            foreach (var worker in workers)
            {
                await worker.StopAsync(TestContext.Current.CancellationToken);
                (worker as IDisposable)?.Dispose();
            }
        }


        if (scoped)
        {
            Assert.All(effects.Scopes.Values, Assert.True);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldHostProjectorsGivenGeneratedProjectorsSharingOneProjectionPort(bool scoped)
    {
        // Arrange
        var services = ConsumerHost.CreateServices(scoped);
        _ = services.AddAccounts();
        _ = services.AddReporting();
        _ = services.AddPortia()
            .AddTestProjector<FirstProjector>("first-projector", FirstProjector.Source)
            .AddTestProjector<SecondProjector>("second-projector", SecondProjector.Source)
            .AddWorkers().UseSingleProcessWorkloads();
        await using var provider = ConsumerHost.Build(services);
        await ConsumerHost.SeedAsync(provider, Uuid.CreateVersion4());

        // Act
        var workers = provider.GetServices<IHostedService>().OfType<BackgroundService>().ToArray();

        // Assert
        _ = Assert.Single(workers);
        var effects = provider.GetRequiredService<ConsumerHost.Effects>();

        try
        {
            foreach (var worker in workers)
                await worker.StartAsync(TestContext.Current.CancellationToken);

            await effects.WaitForAsync("first-projector");
            await effects.WaitForAsync("second-projector");
        }
        finally
        {
            foreach (var worker in workers)
            {
                await worker.StopAsync(TestContext.Current.CancellationToken);
                (worker as IDisposable)?.Dispose();
            }
        }


        if (scoped)
        {
            Assert.All(effects.Scopes.Values, Assert.True);
        }
    }

    [Fact]
    public async Task ShouldKeepFirstBatchActiveGivenAnotherProjectorStartsOnSharedPort()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var provider = ConsumerHost.Build(ConsumerHost.CreateServices(scoped: false));
        var repository = provider.GetRequiredService<IAccountRepository>();
        var pattern = EventStreamPattern.ForPattern("test", "accounts");
        var first = new CheckpointIdentity("first-projector", pattern);
        var second = new CheckpointIdentity("second-projector", pattern);
        Task<IProjectionBatch> requested;
        bool overlapped;

        await using (await repository.BeginAsync(new ProjectionBatchContext(first, ProjectionCheckpoint.Start), ct))
        {
            // Act
            requested = repository.BeginAsync(new ProjectionBatchContext(second, ProjectionCheckpoint.Start), ct).AsTask();
            overlapped = requested.IsCompleted;
        }

        // Assert
        await using var next = await requested.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(overlapped);
    }

    sealed class BlockingReader : IDomainEventReader
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamAddress stream,
            ulong fromOffset = 0,
            CancellationToken ct = default
        )
            => throw new NotSupportedException();

        public async IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamPattern pattern,
            EventCursor cursor,
            [EnumeratorCancellation] CancellationToken ct = default
        )
        {
            Entered.SetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            finally
            {
                Disposed = true;
            }


            yield break;
        }
    }

    sealed class Changes : IDomainEventNotifier
    {
        readonly Channel<bool> _signals = Channel.CreateUnbounded<bool>();
        int _disposalCount;
        int _failNextWait;
        int _subscriptionCount;
        public TaskCompletionSource Subscribed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int DisposalCount => Volatile.Read(ref _disposalCount);

        public bool FailNextWait
        {
            set => Volatile.Write(ref _failNextWait, value ? 1 : 0);
        }

        public int SubscriptionCount => Volatile.Read(ref _subscriptionCount);
        public bool FailSubscriptions { get; init; }

        public ValueTask<IDomainEventSubscription> SubscribeAsync(
            EventStreamPattern pattern,
            CancellationToken ct = default
        )
        {
            _ = Interlocked.Increment(ref _subscriptionCount);

            if (FailSubscriptions)
            {
                return ValueTask.FromException<IDomainEventSubscription>(
                    new InvalidOperationException("Notification subscription failed."));
            }

            _ = Subscribed.TrySetResult();
            return ValueTask.FromResult<IDomainEventSubscription>(new Subscription(this, _signals.Reader));
        }

        public void Signal() => _signals.Writer.TryWrite(true);

        sealed class Subscription(Changes owner, ChannelReader<bool> signals) : IDomainEventSubscription
        {
            int _disposed;

            public async ValueTask WaitAsync(CancellationToken ct = default)
            {
                if (Interlocked.Exchange(ref owner._failNextWait, 0) != 0)
                {
                    throw new InvalidOperationException("Notification wait failed.");
                }

                _ = await signals.ReadAsync(ct);
            }

            public ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    _ = Interlocked.Increment(ref owner._disposalCount);
                }

                return ValueTask.CompletedTask;
            }
        }
    }

    internal sealed class PatternSequence
    {
        int _created;

        public EventStreamPattern Next() => EventStreamPattern.ForPattern(
            Interlocked.Increment(ref _created) <= 2 ? "first-pattern" : "second-pattern");
    }

    sealed class ChangingPatternProjector(IAccountRepository target, PatternSequence patterns)
        : Projector(target, patterns.Next(), "changing-pattern"), IProjectorHandler<Deposited>
    {
        public ValueTask<Result> HandleAsync(IProjectorContext<Deposited> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }
}
