using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Status endpoint availability must not gate healthy event processing.</summary>
public sealed class ProcessorStatusHostingTests
{
    /// <summary>A commit during startup promotes the matching reactor ahead of an earlier idle poll.</summary>
    [Fact]
    public async Task ShouldReactBeforeIdlePollGivenCommitDuringColdStart()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var source = new InMemoryEventStore();
        var control = new StatusHostingControl();
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(source);
        _ = services.AddSingleton(control);
        _ = services.AddSingleton<IProjectionCheckpointStore>(new StatusHostingStore());
        _ = services.AddPortia().AddReactor<StatusHostingReactor>("reactor", StatusHostingReactor.Source);
        await using var provider = services.BuildServiceProvider();
        var registration = provider.GetRequiredService<WorkloadRegistration>();
        var gate = new WorkerAdmission(1, TimeProvider.System);
        var held = await gate.EnterAsync([], false, ct);
        var idle = gate.EnterAsync([], false, ct);
        var notifier = new ColdNotifier();
        var notifications = new WorkloadNotifications(notifier, registration, TimeProvider.System, null, ct);
        var pass = new WorkloadPass(provider.GetRequiredService<IServiceScopeFactory>(), gate, registration,
            new WorkloadIdentity("reactor"), null, notifications, null, null);
        var processing = pass.RunAsync(null, false, ct).AsTask();
        var aggregate = Uuid.CreateVersion4();
        var changed = new ValueChanged(1);
        changed.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), aggregate, 1, DateTimeOffset.UtcNow));

        // Act
        await source.AppendAsync(new EventStreamAddress("status-hosting", "source", aggregate.ToString()), 0, [changed], ct);
        notifier.Signal.SetResult();
        held.Dispose();
        var first = await Task.WhenAny(control.Reacted.Task, idle).WaitAsync(TimeSpan.FromSeconds(3), ct);
        (await idle).Dispose();
        var result = await processing;
        await notifications.StopAsync(null);

        // Assert
        Assert.Null(result.Failure);
        Assert.Same(control.Reacted.Task, first);
        Assert.Equal(1, notifier.Disposals);
    }

    sealed class ColdNotifier : IDomainEventNotifier, IDomainEventSubscription
    {
        internal TaskCompletionSource Signal { get; } = new();
        internal int Disposals;

        public ValueTask<IDomainEventSubscription> SubscribeAsync(EventStreamPattern pattern, CancellationToken ct = default)
            => ValueTask.FromResult<IDomainEventSubscription>(this);

        public ValueTask WaitAsync(CancellationToken ct = default) => new(Signal.Task.WaitAsync(ct));

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Projectors and reactors keep processing while an initially unavailable status endpoint retries.</summary>
    [Fact]
    public async Task ShouldProcessAndEventuallyRegisterBothEndpointsGivenStatusRegistrationFailure()
    {
        // Arrange
        var source = new InMemoryEventStore();
        var aggregate = Uuid.CreateVersion4();
        var changed = new ValueChanged(1);
        changed.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), aggregate, 1, DateTimeOffset.UtcNow));
        await source.AppendAsync(new EventStreamAddress("status-hosting", "source", aggregate.ToString()), 0,
            [changed], TestContext.Current.CancellationToken);
        var control = new StatusHostingControl();
        var endpoints = new FailingStatusRegistrar();
        var services = new ServiceCollection();
        _ = services.AddSingleton<IEventStore>(source);
        _ = services.AddSingleton<IDomainEventReader>(source);
        _ = services.AddSingleton(control);
        _ = services.AddSingleton<StatusHostingStore>();
        _ = services.AddScoped<IProjectionStore>(sp => sp.GetRequiredService<StatusHostingStore>());
        _ = services.AddSingleton<IProjectionCheckpointStore>(sp => sp.GetRequiredService<StatusHostingStore>());
        _ = services.AddSingleton<IProcessorStatusRpcRegistrar>(endpoints);
        _ = services.AddPortia().UseSingleProcessWorkloads()
            .AddProjector<StatusHostingProjector, IProjectionStore>(new CheckpointIdentity("projector", StatusHostingProjector.Source),
                options => options.PollInterval = TimeSpan.FromMilliseconds(10))
            .AddReactor<StatusHostingReactor>("reactor", StatusHostingReactor.Source,
                options => options.PollInterval = TimeSpan.FromMilliseconds(10))
            .AddWorkers();
        await using var provider = services.BuildServiceProvider();
        var worker = provider.GetServices<IHostedService>().OfType<PortiaWorkloadService>().Single();

        // Act
        await worker.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        try
        {
            await Task.WhenAll(control.Projected.Task, control.Reacted.Task).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(0, endpoints.Active);
            endpoints.AllowRegistration.TrySetResult();
            await Task.WhenAll(endpoints.ProjectorRegistered.Task, endpoints.ReactorRegistered.Task)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.False(worker.ExecuteTask!.IsCompleted);
            Assert.Equal(2, endpoints.Active);
            Assert.Equal(2, endpoints.Attempts["projector"]);
            Assert.Equal(2, endpoints.Attempts["reactor"]);
        }
        finally
        {
            await worker.StopAsync(TestContext.Current.CancellationToken);
            worker.Dispose();
        }

        Assert.Equal(0, endpoints.Active);
    }

    /// <summary>Startup validates once even when processing creates another scope before shutdown.</summary>
    [Fact]
    public async Task ShouldValidateOnceGivenHostLifecycleStart()
    {
        // Arrange
        await using var provider = WorkloadLifecycleTestHost.Create();
        var processingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var validations = 0;
        var descriptor = new WorkloadLifecycleDescriptor(async ct =>
        {
            processingStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return default;
        }, validate: () => Interlocked.Increment(ref validations));
        using var worker = WorkloadLifecycleTestHost.Worker(provider, descriptor);

        // Act
        try
        {
            await worker.StartingAsync(TestContext.Current.CancellationToken);
            await worker.StartAsync(TestContext.Current.CancellationToken);
            await processingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            await worker.StopAsync(TestContext.Current.CancellationToken);
        }

        // Assert
        Assert.Equal(1, Volatile.Read(ref validations));
    }

    internal sealed class StatusHostingControl
    {
        internal TaskCompletionSource Projected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Reacted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed class StatusHostingProjector(StatusHostingControl control, IProjectionStore store) : IProjectorHandler<ValueChanged>
    {
        readonly IProjectionStore _store = store ?? throw new ArgumentNullException(nameof(store));

        public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("status-hosting", "source");

        public ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct)
        {
            control.Projected.TrySetResult();
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class StatusHostingReactor(StatusHostingControl control) : IReactorHandler<ValueChanged>
    {
        public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("status-hosting", "source");

        public ValueTask<Result> HandleAsync(IReactorContext<ValueChanged> context, CancellationToken ct)
        {
            control.Reacted.TrySetResult();
            return ValueTask.FromResult(Result.Success);
        }
    }

    sealed class StatusHostingStore : IProjectionStore, IProjectionCheckpointStore, IConditionalProjectionCheckpointStore
    {
        readonly ConcurrentDictionary<CheckpointIdentity, ProjectionCheckpoint> _checkpoints = new();

        public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(
            CheckpointIdentity identity,
            CancellationToken ct = default
        )
            => ValueTask.FromResult(_checkpoints.GetValueOrDefault(identity));

        public ValueTask<ProjectionCheckpoint> LoadAsync(CheckpointIdentity identity, CancellationToken ct = default)
            => LoadCheckpointAsync(identity, ct);

        public ValueTask SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct = default
        )
        {
            _checkpoints[identity] = checkpoint;
            return ValueTask.CompletedTask;
        }

        ValueTask IConditionalProjectionCheckpointStore.SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint expected,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct
        )
        {
            ct.ThrowIfCancellationRequested();

            if (_checkpoints.GetValueOrDefault(identity) != expected)
                throw new ProjectionConcurrencyException("stale checkpoint");

            _checkpoints[identity] = checkpoint;
            return ValueTask.CompletedTask;
        }

        public ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default)
            => ValueTask.FromResult<IProjectionBatch>(new StatusHostingBatch(this, context.Identity));

        sealed class StatusHostingBatch(StatusHostingStore store, CheckpointIdentity identity) : IProjectionBatch
        {
            public ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
                => store.SaveAsync(identity, checkpoint, ct);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    sealed class FailingStatusRegistrar : IProcessorStatusRpcRegistrar
    {
        internal ConcurrentDictionary<string, int> Attempts { get; } = new();

        internal TaskCompletionSource ProjectorRegistered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource ReactorRegistered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource AllowRegistration { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        int _active;
        internal int Active => Volatile.Read(ref _active);

        public async ValueTask<IAsyncDisposable> RegisterAsync(
            WorkloadIdentity workload,
            CancellationToken ct = default
        )
        {
            ct.ThrowIfCancellationRequested();

            if (Attempts.AddOrUpdate(workload.Name, 1, static (_, count) => count + 1) == 1)
                throw new IOException("Status RPC unavailable.");

            await AllowRegistration.Task.WaitAsync(ct);
            _ = Interlocked.Increment(ref _active);
            (workload.Name == "projector" ? ProjectorRegistered : ReactorRegistered).TrySetResult();
            return new StatusEndpoint(this);
        }

        sealed class StatusEndpoint(FailingStatusRegistrar owner) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                _ = Interlocked.Decrement(ref owner._active);
                return ValueTask.CompletedTask;
            }
        }
    }
}
