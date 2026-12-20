using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Status endpoint availability must not gate healthy event processing.</summary>
public sealed class ProcessorStatusHostingTests
{
    /// <summary>A processor parks on a future source schema without using up its failure budget.</summary>
    [Fact]
    public async Task ShouldWaitForUpgradedReaderGivenNewerSourceEvent()
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        await using var provider = WorkloadLifecycleTestHost.Create();
        var pattern = EventStreamPattern.ForPattern("test", "events");
        var identity = new CheckpointIdentity("schema-reader", pattern);
        var newer = new NewerEventSchemaVersionException("test.data_recorded", 2, 1);
        var failure = new ProcessorFailureException(identity, ProjectionCheckpoint.Start,
            ProcessorFailureStage.Reading, innerException: newer);
        var descriptor = new WorkloadLifecycleDescriptor(_ => ValueTask.FromException<ProjectionPassResult>(failure));
        var registration = new WorkloadRegistration(descriptor, identity.ComponentName, WorkloadScope.Global,
            options => options.FailureAttemptLimit = 1);
        var runtime = new ProcessorRuntimeStatusRegistry();
        using var worker = new PortiaWorkloadService(provider.GetRequiredService<IServiceScopeFactory>(), [registration],
            provider.GetRequiredService<IServiceProviderIsService>(), [new WorkloadLifecycleCoordinator()],
            processorRuntime: runtime);
        await worker.StartAsync(ct);

        // Act
        var workload = new WorkloadIdentity(identity.ComponentName);
        var observed = runtime.Observe(workload);

        while (observed?.Phase != "waiting_for_event_schema" && !worker.ExecuteTask!.IsCompleted)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), ct);
            observed = runtime.Observe(workload);
        }

        var stopped = worker.ExecuteTask!.IsCompleted;
        await worker.StopAsync(ct);

        // Assert
        Assert.Equal("waiting_for_event_schema", observed?.Phase);
        Assert.Contains("test.data_recorded", observed!.Reason, StringComparison.Ordinal);
        Assert.Contains("version 2", observed.Reason, StringComparison.Ordinal);
        Assert.Equal(0, observed.Failures);
        Assert.False(observed.HoldsPermit);
        Assert.False(stopped);
    }

    /// <summary>Only a source read can put a processor into a schema wait.</summary>
    [Fact]
    public async Task ShouldFaultGivenNewerSchemaErrorFromHandler()
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        await using var provider = WorkloadLifecycleTestHost.Create();
        var identity = new CheckpointIdentity("schema-handler", EventStreamPattern.ForPattern("test", "events"));
        var newer = new NewerEventSchemaVersionException("test.data_recorded", 2, 1);
        var failure = new ProcessorFailureException(identity, ProjectionCheckpoint.Start,
            ProcessorFailureStage.Handling, innerException: newer);
        var descriptor = new WorkloadLifecycleDescriptor(_ => ValueTask.FromException<ProjectionPassResult>(failure));
        var registration = new WorkloadRegistration(descriptor, identity.ComponentName, WorkloadScope.Global,
            options => options.FailureAttemptLimit = 1);
        using var worker = new PortiaWorkloadService(provider.GetRequiredService<IServiceScopeFactory>(), [registration],
            provider.GetRequiredService<IServiceProviderIsService>(), [new WorkloadLifecycleCoordinator()]);
        await worker.StartAsync(ct);

        // Act
        var error = await Record.ExceptionAsync(() => worker.ExecuteTask!.WaitAsync(ct));

        // Assert
        var stopped = Assert.IsType<WorkloadFailureException>(error);
        Assert.Equal(1, stopped.Attempts);
        Assert.Same(failure, stopped.InnerException);
    }

    /// <summary>A queued processor reports its current wait even after a previous pass.</summary>
    [Fact]
    public async Task ShouldReportAdmissionWaitGivenPreviousProcessingPhase()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var provider = WorkloadLifecycleTestHost.Create();
        var descriptor = new WorkloadLifecycleDescriptor(static _ => ValueTask.FromResult(default(ProjectionPassResult)));
        var registration = new WorkloadRegistration(descriptor, "queued", WorkloadScope.Global, null);
        var identity = new WorkloadIdentity("queued");
        var clock = new ManualTestClock();
        var status = new ProcessorRuntimeStatusRegistry().Start(identity, 3, clock, ownership: ct);
        var gate = new WorkerAdmission(1, clock);
        var pass = new WorkloadPass(provider.GetRequiredService<IServiceScopeFactory>(), gate, registration,
            identity, null, null, status, null);
        status.Set("processing", "pass");
        using var held = await gate.EnterAsync([], false, ct);

        // Act
        var run = pass.RunAsync(null, false, ct);
        var sampled = status.Observe();
        held.Dispose();
        var result = await run;

        // Assert
        Assert.Equal("waiting_for_admission", sampled?.Phase);
        Assert.False(sampled?.HoldsPermit);
        Assert.Null(result.Failure);
    }

    /// <summary>Repeated registrations must agree about the external providers they call.</summary>
    [Fact]
    public void ShouldRejectConflictingDependenciesGivenDuplicateReactor()
    {
        // Arrange
        var builder = new ServiceCollection().AddPortia()
            .AddReactor<StatusHostingReactor>("reactor", StatusHostingReactor.Source,
                options => options.Dependencies.Add("sms"));

        // Act
        var failure = Record.Exception(() => builder.AddReactor<StatusHostingReactor>("reactor",
            StatusHostingReactor.Source, options => options.Dependencies.Add("mail")));

        // Assert
        Assert.Contains("Conflicting workload registration", Assert.IsType<InvalidOperationException>(failure).Message,
            StringComparison.Ordinal);
    }

    /// <summary>The status contract exposes the active worker budget through the RPC serializer.</summary>
    [Fact]
    public async Task ShouldReportDependencyAdmissionGivenInFlightPass()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var provider = WorkloadLifecycleTestHost.Create();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var descriptor = new WorkloadLifecycleDescriptor(async token =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return default;
        });
        var registration = new WorkloadRegistration(descriptor, "active", WorkloadScope.Global,
            options => options.Dependencies.Add("sms"));
        var runtime = new ProcessorRuntimeStatusRegistry();
        using var worker = new PortiaWorkloadService(provider.GetRequiredService<IServiceScopeFactory>(), [registration],
            provider.GetRequiredService<IServiceProviderIsService>(), [new WorkloadLifecycleCoordinator()],
            processorRuntime: runtime, workerOptions: new PortiaWorkerOptions { MaxConcurrentPasses = 64 });
        await worker.StartAsync(ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

        // Act
        var status = new ProcessorStatus("active", "projector", null, "test", null, null, null)
        {
            Execution = runtime.Observe(new WorkloadIdentity("active"))
        };
        var json = JsonSerializer.SerializeToElement(status, ProcessorStatusJsonContext.Default.ProcessorStatus);
        await worker.StopAsync(ct);

        // Assert
        var budgets = json.GetProperty("execution").GetProperty("admission").EnumerateArray().ToArray();
        Assert.Equal(3, budgets.Length);
        Assert.Contains(budgets, item => item.GetProperty("dependency").GetString() == "sms");
        Assert.All(budgets, item =>
        {
            Assert.Equal(4, item.GetProperty("target").GetInt32());
            Assert.Equal(64, item.GetProperty("maximum").GetInt32());
            Assert.Equal(1, item.GetProperty("in_flight").GetInt32());
        });
        var workerAdmission = json.GetProperty("execution").GetProperty("worker_admission");
        Assert.True(json.GetProperty("execution").GetProperty("holds_permit").GetBoolean());
        Assert.Equal(64, workerAdmission.GetProperty("target").GetInt32());
        Assert.Equal(64, workerAdmission.GetProperty("maximum").GetInt32());
        Assert.Equal(1, workerAdmission.GetProperty("in_flight").GetInt32());
    }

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
        var promoted = false;
        control.OnReact = () => promoted = !idle.IsCompleted;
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
        (await idle.WaitAsync(TimeSpan.FromSeconds(3), ct)).Dispose();
        var result = await processing;
        await notifications.StopAsync(null);

        // Assert
        Assert.Null(result.Failure);
        Assert.True(promoted);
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
            .AddTestProjector<StatusHostingProjector, IProjectionStore>(new ProjectorIdentity("projector", StatusHostingProjector.Source),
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
        internal Action? OnReact { get; set; }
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
            control.OnReact?.Invoke();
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
