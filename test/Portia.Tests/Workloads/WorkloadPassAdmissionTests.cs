using System.Diagnostics.Metrics;

namespace Cntryl.Portia;

/// <summary>A worker bounds how many workload passes run at once, so idle fan-out cannot flood the broker.</summary>
public sealed class WorkloadPassAdmissionTests
{
    /// <summary>A synchronous backlog cannot monopolize a coordinator's startup slot across full passes.</summary>
    [Fact]
    public async Task ShouldReturnToCoordinatorGivenSynchronousCatchUpPass()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var provider = WorkloadLifecycleTestHost.Create();
        using var starting = new ThreadLocal<bool>();
        var nextPass = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var passes = 0;
        var descriptor = new WorkloadLifecycleDescriptor(_ =>
        {
            if (++passes == 1)
                return ValueTask.FromResult(new ProjectionPassResult(default, ContinueImmediately: true));

            nextPass.TrySetResult(starting.Value);
            return ValueTask.FromResult(default(ProjectionPassResult));
        });
        using var worker = WorkloadLifecycleTestHost.Worker(provider, descriptor,
            coordinator: new StartupProbeCoordinator(starting));

        // Act
        await worker.StartAsync(ct);
        bool continuedInline;

        try
        {
            continuedInline = await nextPass.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            await worker.StopAsync(ct);
        }

        // Assert
        Assert.False(continuedInline);
    }

    /// <summary>Pressure after journal acquisition still limits every fresh pass.</summary>
    [Theory]
    [InlineData("reactor")]
    [InlineData("projector")]
    public async Task ShouldLimitFreshPassGivenPressureAfterJournalAcquisition(string kind)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        _ = services.AddPortia();
        _ = services.AddScoped<OperationalExecution>();
        await using var provider = services.BuildServiceProvider();
        var journal = new MemoryOperationalStore();
        var session = new OperationalSession(journal, new OperationalOptions(), new EmptyApplicationTopology(),
            TimeProvider.System);
        var target = new OperationalTarget("processor", EventStreamPattern.ForPattern("test", "events").ToString(),
            OperationalScope.Global);
        var settings = new OperationalProcessingSettings(64, 256, 3, TimeSpan.TicksPerSecond, TimeSpan.TicksPerMinute);
        await session.AcquireAsync(target, kind, settings, ProjectionCheckpoint.Start, ct);
        var descriptor = new WorkloadLifecycleDescriptor(static _ => ValueTask.FromResult(default(ProjectionPassResult)),
            kind: kind);
        var registration = new WorkloadRegistration(descriptor, target.Processor, WorkloadScope.Global,
            options => options.Processing = new ProjectionRunOptions { MaxBatchSize = 64, MaxEventsPerPass = 256 });
        var gate = new WorkerAdmission(4, TimeProvider.System);
        var pass = new WorkloadPass(provider.GetRequiredService<IServiceScopeFactory>(), gate, registration,
            new WorkloadIdentity(target.Processor), journal, null, null, null);
        var pressure = new WorkerHostPressureSample(2, 50, 512, true, false);
        gate.ObserveHostPressure(pressure);
        gate.ObserveHostPressure(pressure);

        // Act
        var result = await pass.RunAsync(session, false, ct);

        // Assert
        Assert.Null(result.Failure);
        Assert.Equal(32, descriptor.LastPassOptions?.MaxBatchSize);
        Assert.Equal(128, descriptor.LastPassOptions?.MaxEventsPerPass);
        Assert.Equal(settings, session.State.Settings);
    }

    /// <summary>A workload becomes ready after its initial catch-up and leaves readiness on stop.</summary>
    [Fact]
    public async Task ShouldCountReadinessOnlyAfterFirstCatchUpGivenAnActiveWorkload()
    {
        // Arrange
        const string component = "readiness-after-catch-up";
        var ct = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completePass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var becameReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = 0L;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter.Name == PortiaTelemetry.SourceName && instrument.Name == "portia.workload.ready")
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key != "portia.component.name" || tag.Value as string != component)
                    continue;

                if (Interlocked.Add(ref ready, value) == 1)
                    _ = becameReady.TrySetResult();
            }
        });
        listener.Start();
        await using var provider = WorkloadLifecycleTestHost.Create();
        var passes = 0;
        var descriptor = new WorkloadLifecycleDescriptor(async token =>
        {
            if (Interlocked.Increment(ref passes) == 1)
                return new ProjectionPassResult(default, true);

            _ = entered.TrySetResult();
            await completePass.Task.WaitAsync(token);
            return default;
        });
        var registration = new WorkloadRegistration(descriptor, component, WorkloadScope.Global, null);
        using var worker = new PortiaWorkloadService(provider.GetRequiredService<IServiceScopeFactory>(), [registration],
            provider.GetRequiredService<IServiceProviderIsService>(), [new WorkloadLifecycleCoordinator()]);

        // Act
        await worker.StartAsync(ct);
        long readyDuringCatchUp;

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            readyDuringCatchUp = Volatile.Read(ref ready);
            _ = completePass.TrySetResult();
            await becameReady.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            await worker.StopAsync(ct);
        }

        // Assert
        Assert.Equal(0, readyDuringCatchUp);
        Assert.Equal(0, Volatile.Read(ref ready));
    }

    /// <summary>Many owned workloads never run more passes concurrently than the configured limit.</summary>
    [Fact]
    public async Task ShouldRunAtMostTheLimitGivenMoreWorkloadsThanPermits()
    {
        // Arrange
        var directory = new FixedTenantDirectory(new TenantId("a"), new TenantId("b"), new TenantId("c"), new TenantId("d"));
        await using var provider = WorkloadLifecycleTestHost.Create(directory);
        var running = 0;
        var peak = 0;
        var passes = 0;
        var descriptor = new WorkloadLifecycleDescriptor(async ct =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref peak, now);

            try
            {
                await Task.Delay(20, ct);
            }
            finally
            {
                _ = Interlocked.Decrement(ref running);
            }

            _ = Interlocked.Increment(ref passes);
            return new ProjectionPassResult(default, false);
        }, () => EventStreamPattern.ForTenant("events"));
        var registration = new WorkloadRegistration(descriptor, "test", WorkloadScope.PerTenant,
            options => options.PollInterval = TimeSpan.FromMilliseconds(5));
        using var worker = new PortiaWorkloadService(provider.GetRequiredService<IServiceScopeFactory>(), [registration],
            provider.GetRequiredService<IServiceProviderIsService>(), [new ConcurrentCoordinator()], directory,
            workerOptions: new PortiaWorkerOptions { MaxConcurrentPasses = 1 });

        // Act
        await worker.StartAsync(TestContext.Current.CancellationToken);

        while (Volatile.Read(ref passes) < 12)
            await Task.Delay(10, TestContext.Current.CancellationToken);

        await worker.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, peak);
    }

    /// <summary>Worker options configured at activation reach the hosted worker.</summary>
    [Fact]
    public void ShouldUseConfiguredLimitGivenWorkersActivatedWithOptions()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        _ = services.AddPortia().AddWorkers(options => options.MaxConcurrentPasses = 3);

        // Assert
        using var provider = services.BuildServiceProvider();
        Assert.Equal(3, provider.GetRequiredService<PortiaWorkerOptions>().MaxConcurrentPasses);
    }

    /// <summary>A worker must admit at least one pass at a time.</summary>
    [Fact]
    public void ShouldRejectOptionsGivenNonPositiveLimit()
    {
        // Arrange
        var options = new PortiaWorkerOptions();

        // Act
        var error = Record.Exception(() => options.MaxConcurrentPasses = 0);

        // Assert
        _ = Assert.IsType<ArgumentOutOfRangeException>(error);
    }

    static void InterlockedMax(ref int target, int value)
    {
        var current = Volatile.Read(ref target);

        while (value > current && Interlocked.CompareExchange(ref target, value, current) is var seen && seen != current)
            current = seen;
    }

    // Observe the synchronous call stack only. A continuation can start on a different thread
    // before the coordinator returns its startup permit.
    sealed class StartupProbeCoordinator(ThreadLocal<bool> starting) : IWorkloadCoordinator
    {
        public Task RunAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<WorkloadIdentity, CancellationToken, Task> run,
            CancellationToken ct = default
        )
        {
            starting.Value = true;

            try
            {
                return run(workloads().Single(), ct);
            }
            finally
            {
                starting.Value = false;
            }
        }
    }

    // Runs every owned workload at once, as a worker that owns all of them does.
    sealed class ConcurrentCoordinator : IWorkloadCoordinator
    {
        public Task RunAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<WorkloadIdentity, CancellationToken, Task> run,
            CancellationToken ct = default
        ) => WaitForAllAsync(workloads, run, ct);

        static async Task WaitForAllAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<WorkloadIdentity, CancellationToken, Task> run,
            CancellationToken ct
        )
        {
            // Tenants are discovered asynchronously, so wait until every one is active before starting.
            while (workloads().Count < 4)
                await Task.Delay(5, ct);

            await Task.WhenAll(workloads().Select(identity => run(identity, ct)));
        }
    }
}
