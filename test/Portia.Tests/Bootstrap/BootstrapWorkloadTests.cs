using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>Verifies bootstrap admission and execution through the worker workload service.</summary>
public sealed class BootstrapWorkloadTests
{
    /// <summary>Dependencies gate fleet entry and ordinary readiness can observe committed bootstrap work.</summary>
    [Fact]
    public async Task ShouldRunBootstrapGivenDependenciesRecoverBeforeOrdinaryReadiness()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var probe = new StartupProbe();
        var dependency = new StartupDependencyGate();
        var coordinator = new TestWorkloadCoordinator(assign: true);
        using var host = BuildHost("reference-data", probe, app =>
        {
            _ = app.Services.AddSingleton<IWorkloadCoordinator>(coordinator);
            _ = app.Services.AddSingleton(dependency);
            _ = app.RequireDependency<PendingDependency>("broker");
            _ = app.Services.AddPortiaProbes().AddReadinessCheck<BootstrapReadiness>("reference-data");
            app.Services.Configure<HostOptions>(options => options.ServicesStartConcurrently = true);
        });
        var readiness = host.Services.GetRequiredService<PortiaProbes>();

        // Act
        var starting = host.StartAsync(ct);
        await dependency.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var pending = await readiness.CheckAsync(PortiaProbeKind.Readiness, ct);
        var enteredFleetEarly = coordinator.Declared.Task.IsCompleted;
        dependency.Release.SetResult();
        await starting.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var needsBootstrap = await readiness.CheckAsync(PortiaProbeKind.Readiness, ct);
        probe.Finish.SetResult(Result.Success);
        await probe.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await WaitUntilAsync(async () =>
            (await readiness.CheckAsync(PortiaProbeKind.Readiness, ct)).Status == HealthStatus.Healthy, ct);
        var acceptsWork = await readiness.CheckAsync(PortiaProbeKind.Readiness, ct);
        await host.StopAsync(ct);

        // Assert
        Assert.False(enteredFleetEarly);
        Assert.Equal(HealthStatus.Unhealthy, pending.Status);
        Assert.Contains("broker", pending.Entries.Keys);
        Assert.DoesNotContain("reference-data", pending.Entries.Keys);
        Assert.Equal(HealthStatus.Unhealthy, needsBootstrap.Entries["reference-data"].Status);
        Assert.Equal(HealthStatus.Healthy, acceptsWork.Status);
    }

    sealed class StartupDependencyGate
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    sealed class PendingDependency(StartupDependencyGate gate) : IStartupDependency
    {
        public async ValueTask<StartupDependencyStatus> CheckAsync(CancellationToken ct)
        {
            gate.Entered.TrySetResult();
            await gate.Release.Task.WaitAsync(ct);
            return StartupDependencyStatus.Ready;
        }
    }

    sealed class BootstrapReadiness(StartupProbe probe) : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken) =>
            Task.FromResult(probe.Disposed.Task.IsCompletedSuccessfully ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy());
    }

    /// <summary>Only the coordinator's assigned worker runs a global bootstrap handler.</summary>
    [Fact]
    public async Task ShouldSkipBootstrapGivenTheWorkloadCoordinatorDoesNotAssignIt()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var probe = new StartupProbe();
        probe.Finish.TrySetResult(Result.Success);
        var coordinator = new TestWorkloadCoordinator(assign: false);
        using var host = BuildHost("reference-data", probe, app => app.Services.AddSingleton<IWorkloadCoordinator>(coordinator));

        // Act
        await host.StartAsync(ct);
        var declared = await coordinator.Declared.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await host.StopAsync(ct);

        // Assert
        Assert.Equal(new WorkloadIdentity("reference-data"), Assert.Single(declared));
        Assert.False(probe.Started.Reader.TryPeek(out _));
    }

    /// <summary>A successful bootstrap disposes its scope while retaining the assignment.</summary>
    [Fact]
    public async Task ShouldKeepTheAssignmentGivenBootstrapCompletes()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var probe = new StartupProbe();
        probe.Finish.TrySetResult(Result.Success);
        var coordinator = new TestWorkloadCoordinator(assign: true);
        using var host = BuildHost("reference-data", probe, app => app.Services.AddSingleton<IWorkloadCoordinator>(coordinator));

        // Act
        await host.StartAsync(ct);
        var ownedRun = await coordinator.OwnedRun.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await probe.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var completedBeforeStop = ownedRun.IsCompleted;
        await host.StopAsync(ct);

        // Assert
        Assert.False(completedBeforeStop);
        Assert.True(probe.SawSystemActor);
    }

    /// <summary>Per-tenant bootstrap resolves an independent scoped identity for each tenant.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ShouldRunForEachActiveTenantGivenPerTenantBootstrap(int tenantCount)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var tenants = Enumerable.Range(1, tenantCount).Select(index => new TenantId($"tenant-{index}")).ToArray();
        var probe = new StartupProbe();
        probe.Finish.TrySetResult(Result.Success);
        using var host = BuildHost("reference-data", probe, app =>
        {
            _ = app.Services.AddSingleton<ITenantDirectory>(new FixedTenantDirectory(tenants));
            _ = app.UseSingleProcessWorkloads();
        }, scope: WorkloadScope.PerTenant);

        // Act
        await host.StartAsync(ct);
        var started = new List<WorkloadIdentity>();

        foreach (var tenant in tenants)
            started.Add(await probe.Started.Reader.ReadAsync(deadline.Token));

        await host.StopAsync(ct);

        // Assert
        Assert.Equal(tenants.Select(tenant => new WorkloadIdentity("reference-data", tenant)),
            started.OrderBy(item => item.Tenant?.Value, StringComparer.Ordinal));
    }

    /// <summary>The owning worker reports a refusal and retains the assignment.</summary>
    [Fact]
    public async Task ShouldKeepTheWorkerRunningGivenTheBootstrapCommandIsRefused()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var probe = new StartupProbe();
        probe.Finish.TrySetResult(RequestError.Conflict("The application refused the startup command."));
        var coordinator = new TestWorkloadCoordinator(assign: true);
        var log = new BootstrapFailureLog();
        using var host = BuildHost("reference-data", probe, app =>
        {
            _ = app.Services.AddSingleton<IWorkloadCoordinator>(coordinator);
            _ = app.Services.AddSingleton<ILogger<PortiaWorkloadService>>(log);
        });

        // Act
        await host.StartAsync(ct);
        var run = await coordinator.OwnedRun.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var terminal = await Task.WhenAny(run, log.Failure.Task).WaitAsync(TimeSpan.FromSeconds(5), ct);
        var completedBeforeStop = run.IsCompleted;
        await host.StopAsync(ct);

        // Assert
        Assert.Same(log.Failure.Task, terminal);
        Assert.False(completedBeforeStop);
        Assert.Contains("Conflict", (await log.Failure.Task).Message, StringComparison.Ordinal);
        Assert.True(probe.Disposed.Task.IsCompletedSuccessfully);
    }

    /// <summary>A processor waits for the bootstrap scope to finish disposing before using the worker permit.</summary>
    [Fact]
    public async Task ShouldAdmitTheProcessorAfterBootstrapDisposesGivenOneWorkerPermit()
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        var coordinator = new DrivenCoordinator();
        var finishDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new StartupProbe { FinishDisposal = finishDisposal };
        var pass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var descriptor = new WorkloadLifecycleDescriptor(_ =>
        {
            pass.TrySetResult();
            return ValueTask.FromResult(new ProjectionPassResult(default, false));
        });
        using var host = BuildHost("reference-data", probe, app =>
        {
            _ = app.Services.AddSingleton<IWorkloadCoordinator>(coordinator);
            _ = app.Services.AddSingleton<IDomainEventReader>(new InMemoryEventStore());
            _ = app.Services.AddSingleton(new WorkloadRegistration(descriptor, "projector", WorkloadScope.Global, null));
            _ = app.AddWorkers(options => options.MaxConcurrentPasses = 1);
        });
        await host.StartAsync(ct);
        var (run, owned) = await coordinator.Assignment.Task.WaitAsync(ct);

        // Act
        var bootstrap = run(new WorkloadIdentity("reference-data"), owned);
        await probe.Started.Reader.ReadAsync(ct);
        probe.Finish.TrySetResult(Result.Success);
        await probe.DisposalStarted.Task.WaitAsync(ct);
        var processor = run(new WorkloadIdentity("projector"), owned);
        var admittedDuringDisposal = pass.Task.IsCompleted;
        finishDisposal.TrySetResult();
        await pass.Task.WaitAsync(ct);
        await host.StopAsync(ct);
        var stopped = await Record.ExceptionAsync(() => Task.WhenAll(bootstrap, processor));

        // Assert
        Assert.False(admittedDuringDisposal);
        Assert.IsAssignableFrom<OperationCanceledException>(stopped);
    }

    /// <summary>Transient failures use fresh scopes and release the permit before backoff.</summary>
    [Fact]
    public async Task ShouldRecoverInNewScopesGivenTransientFailures()
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(7));
        var ct = deadline.Token;
        var clock = new ManualTestClock();
        var coordinator = new DrivenCoordinator();
        var attempts = 0;
        var probe = new StartupProbe
        {
            Run = _ => Interlocked.Increment(ref attempts) switch
            {
                1 => ValueTask.FromResult(Result.Failure(RequestError.Unavailable("Dependency busy."))),
                3 => throw new EventStreamConcurrencyException("Another writer committed."),
                _ => ValueTask.FromResult(Result.Success)
            }
        };
        using var host = BuildHost("reference-data", probe, app =>
        {
            _ = app.Services.AddSingleton<IWorkloadCoordinator>(coordinator);
            _ = app.Services.AddSingleton<TimeProvider>(clock);
            _ = app.AddBootstrap<StartupBootstrapHandler>("other");
            _ = app.AddWorkers(options => options.MaxConcurrentPasses = 1);
        });
        await host.StartAsync(ct);
        var (run, owned) = await coordinator.Assignment.Task.WaitAsync(ct);

        // Act
        var bootstrap = run(new WorkloadIdentity("reference-data"), owned);
        var firstDelay = await WaitForRetryAsync(clock, ct);
        var first = await probe.Disposals.Reader.ReadAsync(ct);
        var other = run(new WorkloadIdentity("other"), owned);
        var otherScope = await probe.Disposals.Reader.ReadAsync(ct);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var retryScope = await probe.Disposals.Reader.ReadAsync(ct);
        var secondDelay = await WaitForRetryAsync(clock, ct);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        var lastScope = await probe.Disposals.Reader.ReadAsync(ct);
        await host.StopAsync(ct);
        var stopped = await Record.ExceptionAsync(() => Task.WhenAll(bootstrap, other));

        // Assert
        Assert.InRange(firstDelay.TotalMilliseconds, 125, 250);
        Assert.InRange(secondDelay.TotalMilliseconds, 250, 500);
        Assert.Equal(4, new[] { first, otherScope, retryScope, lastScope }.Distinct().Count());
        Assert.Equal(4, attempts);
        Assert.IsAssignableFrom<OperationCanceledException>(stopped);
    }

    /// <summary>Transient assignments continue beyond the former three-attempt limit.</summary>
    [Fact]
    public async Task ShouldRetryPastPreviousAttemptLimitGivenTransientFailures()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var coordinator = new TestWorkloadCoordinator(assign: true);
        var log = new BootstrapFailureLog();
        var probe = new StartupProbe();
        var attempts = 0;
        probe.Run = _ => ValueTask.FromResult(Interlocked.Increment(ref attempts) < 4
            ? Result.Failure(RequestError.Unavailable("Dependency busy."))
            : Result.Success);
        using var host = BuildHost("reference-data", probe, app =>
        {
            _ = app.Services.AddSingleton<IWorkloadCoordinator>(coordinator);
            _ = app.Services.AddSingleton<TimeProvider>(clock);
            _ = app.Services.AddSingleton<ILogger<PortiaWorkloadService>>(log);
        });

        // Act
        await host.StartAsync(ct);
        var run = await coordinator.OwnedRun.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var delays = new List<TimeSpan>();

        for (var attempt = 0; attempt < 4; attempt++)
        {
            _ = await probe.Started.Reader.ReadAsync(ct);
            _ = await probe.Disposals.Reader.ReadAsync(ct);

            if (attempt < 3)
            {
                var delay = await WaitForRetryAsync(clock, ct);
                delays.Add(delay);
                clock.Advance(delay);
            }
        }

        var completedBeforeStop = run.IsCompleted;
        await host.StopAsync(ct);

        // Assert
        Assert.False(completedBeforeStop);
        Assert.Equal(4, attempts);
        Assert.Equal(3, delays.Count);
        Assert.InRange(delays[0].TotalMilliseconds, 125, 250);
        Assert.InRange(delays[1].TotalMilliseconds, 250, 500);
        Assert.InRange(delays[2].TotalMilliseconds, 500, 1_000);
        Assert.False(log.Failure.Task.IsCompleted);
    }

    /// <summary>A declared prerequisite keeps bootstrap pending without calling the handler, then completes on the same assignment.</summary>
    [Fact]
    public async Task ShouldWaitForScopedPrerequisiteGivenDelayedAvailability()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var coordinator = new TestWorkloadCoordinator(assign: true);
        var prerequisite = new PrerequisiteControl();
        var runtimeRegistry = new ProcessorRuntimeStatusRegistry();
        var probe = new StartupProbe { Run = _ => ValueTask.FromResult(Result.Success) };
        using var host = BuildHost("reference-data", probe, app =>
        {
            _ = app.Services.AddSingleton(prerequisite);
            _ = app.Services.AddSingleton<IWorkloadCoordinator>(coordinator);
            _ = app.Services.AddSingleton<TimeProvider>(clock);
            _ = app.Services.AddSingleton(runtimeRegistry);
        }, configureBootstrap: options => options.AddPrerequisite<DelayedPrerequisite>());

        // Act
        await host.StartAsync(ct);
        _ = await coordinator.OwnedRun.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var identity = new WorkloadIdentity("reference-data");
        await WaitUntilAsync(() => runtimeRegistry.Observe(identity)?.Phase == "pending", ct);
        var pending = runtimeRegistry.Observe(identity);
        var commandStartedWhilePending = probe.Started.Reader.TryPeek(out _);
        prerequisite.IsReady = true;
        clock.Advance(await WaitForRetryAsync(clock, ct));
        var started = await probe.Started.Reader.ReadAsync(ct);
        await probe.Disposals.Reader.ReadAsync(ct);
        await WaitUntilAsync(() => runtimeRegistry.Observe(identity)?.Phase == "completed", ct);
        var completed = runtimeRegistry.Observe(identity);
        await host.StopAsync(ct);

        // Assert
        Assert.Equal("data_source_unavailable", pending?.Reason);
        Assert.NotNull(pending?.RetryAt);
        Assert.False(commandStartedWhilePending);
        Assert.Equal(identity, started);
        Assert.Equal("completed", completed?.Phase);
        Assert.Equal(2, prerequisite.Checks);
    }

    /// <summary>Only explicit readiness can authorize starting the bootstrap handler.</summary>
    [Fact]
    public void ShouldWaitGivenUninitializedPrerequisiteResult()
    {
        // Arrange
        var result = default(BootstrapPrerequisiteResult);

        // Act
        var state = result.State;

        // Assert
        Assert.Equal(BootstrapPrerequisiteState.Pending, state);
    }

    /// <summary>A permanent prerequisite failure is visible and leaves its assigned command uncalled.</summary>
    [Fact]
    public async Task ShouldExposeFailedPrerequisiteGivenPermanentRefusal()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var coordinator = new TestWorkloadCoordinator(assign: true);
        var prerequisite = new PrerequisiteControl { PermanentlyFailed = true };
        var runtimeRegistry = new ProcessorRuntimeStatusRegistry();
        var probe = new StartupProbe();
        using var host = BuildHost("reference-data", probe, app =>
        {
            _ = app.Services.AddSingleton(prerequisite);
            _ = app.Services.AddSingleton<IWorkloadCoordinator>(coordinator);
            _ = app.Services.AddSingleton<TimeProvider>(clock);
            _ = app.Services.AddSingleton(runtimeRegistry);
        }, configureBootstrap: options => options.AddPrerequisite<DelayedPrerequisite>());

        // Act
        await host.StartAsync(ct);
        _ = await coordinator.OwnedRun.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var identity = new WorkloadIdentity("reference-data");
        await WaitUntilAsync(() => runtimeRegistry.Observe(identity)?.Phase == "failed", ct);
        var failed = runtimeRegistry.Observe(identity);
        var handlerStarted = probe.Started.Reader.TryPeek(out _);
        await host.StopAsync(ct);

        // Assert
        Assert.Equal("failed", failed?.Phase);
        Assert.Equal("schema_incompatible", failed?.Reason);
        Assert.False(handlerStarted);
    }

    /// <summary>Ownership loss cancels the retry delay without re-entering the handler.</summary>
    [Fact]
    public async Task ShouldCancelWithoutRetryGivenOwnershipLossDuringBackoff()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var coordinator = new TestWorkloadCoordinator(assign: true);
        var log = new BootstrapFailureLog();
        var probe = new StartupProbe();
        probe.Finish.TrySetResult(RequestError.Unavailable("Dependency busy."));
        using var host = BuildHost("reference-data", probe, app =>
        {
            _ = app.Services.AddSingleton<IWorkloadCoordinator>(coordinator);
            _ = app.Services.AddSingleton<TimeProvider>(clock);
            _ = app.Services.AddSingleton<ILogger<PortiaWorkloadService>>(log);
        });
        await host.StartAsync(ct);
        var run = await coordinator.OwnedRun.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        _ = await WaitForRetryAsync(clock, ct);

        // Act
        await host.StopAsync(ct);
        var cancellation = await Record.ExceptionAsync(() => run);
        clock.Advance(TimeSpan.FromSeconds(1));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(cancellation);
        Assert.Equal(1, probe.Started.Reader.Count);
        Assert.Equal(1, probe.Disposals.Reader.Count);
        Assert.False(log.Failure.Task.IsCompleted);
    }

    /// <summary>An assignment cancelled while queued never runs or opens a scope.</summary>
    [Fact]
    public async Task ShouldSkipTheQueuedBootstrapGivenOwnershipLossBeforeAdmission()
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        var coordinator = new DrivenCoordinator();
        var probe = new StartupProbe();
        using var host = BuildHost("reference-data", probe, app =>
        {
            _ = app.Services.AddSingleton<IWorkloadCoordinator>(coordinator);
            _ = app.AddBootstrap<StartupBootstrapHandler>("other");
            _ = app.AddWorkers(options => options.MaxConcurrentPasses = 1);
        });
        await host.StartAsync(ct);
        var (run, owned) = await coordinator.Assignment.Task.WaitAsync(ct);
        using var queuedOwnership = CancellationTokenSource.CreateLinkedTokenSource(owned);
        var active = run(new WorkloadIdentity("reference-data"), owned);
        var started = await probe.Started.Reader.ReadAsync(ct);
        var queued = run(new WorkloadIdentity("other"), queuedOwnership.Token);

        // Act
        await queuedOwnership.CancelAsync();
        var cancellation = await Record.ExceptionAsync(() => queued.WaitAsync(ct));
        probe.Finish.TrySetResult(Result.Success);
        await probe.Disposed.Task.WaitAsync(ct);
        await host.StopAsync(ct);
        var activeCancellation = await Record.ExceptionAsync(() => active.WaitAsync(ct));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(cancellation);
        Assert.IsAssignableFrom<OperationCanceledException>(activeCancellation);
        Assert.Equal(new WorkloadIdentity("reference-data"), started);
        Assert.Equal(1, probe.Disposals.Reader.Count);
        Assert.False(probe.Started.Reader.TryRead(out _));
    }

    /// <summary>Unknown commits are logged without replaying the attempt.</summary>
    [Fact]
    public async Task ShouldParkGivenAnUnknownCommit()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var unknown = new EventStreamCommitUnknownException("Reply lost.", new TimeoutException());
        var probe = new StartupProbe();
        probe.Finish.TrySetException(unknown);
        var coordinator = new TestWorkloadCoordinator(assign: true);
        var log = new BootstrapFailureLog();
        using var host = BuildHost("reference-data", probe, app =>
        {
            _ = app.Services.AddSingleton<IWorkloadCoordinator>(coordinator);
            _ = app.Services.AddSingleton<ILogger<PortiaWorkloadService>>(log);
        });

        // Act
        await host.StartAsync(ct);
        var run = await coordinator.OwnedRun.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var terminal = await Task.WhenAny(run, log.Failure.Task).WaitAsync(TimeSpan.FromSeconds(5), ct);
        await host.StopAsync(ct);

        // Assert
        Assert.Same(log.Failure.Task, terminal);
        Assert.Same(unknown, (await log.Failure.Task).Exception);
        Assert.True(probe.Started.Reader.TryRead(out _));
        Assert.False(probe.Started.Reader.TryRead(out _));
    }

    /// <summary>Shared application registration activates bootstrap on worker hosts only.</summary>
    [Fact]
    public async Task ShouldLeaveBootstrapInactiveGivenAHostWithoutWorkers()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var probe = new StartupProbe();
        probe.Finish.TrySetResult(Result.Success);
        using var host = BuildHost("reference-data", probe, static _ => { }, activateWorkers: false);

        // Act
        await host.StartAsync(ct);

        // Assert
        Assert.False(probe.Started.Reader.TryPeek(out _));
    }

    internal static IHost BuildHost(
        string name,
        StartupProbe probe,
        Action<PortiaBuilder> configure,
        bool activateWorkers = true,
        WorkloadScope scope = WorkloadScope.Global,
        Action<BootstrapOptions>? configureBootstrap = null
    )
    {
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddSingleton(probe);
        var app = builder.Services.AddPortia().AddRequestHandler<StartupHandler>();
        configure(app);

        if (configureBootstrap is null)
            _ = app.AddBootstrap<StartupBootstrapHandler>(name, scope);
        else
            _ = app.AddBootstrap<StartupBootstrapHandler>(name, scope, configureBootstrap);


        if (activateWorkers)
            _ = app.AddWorkers();

        return builder.Build();
    }

    // Each attempt also schedules a check for slow work, which is later than any retry.
    static async Task<TimeSpan> WaitForRetryAsync(ManualTestClock clock, CancellationToken ct)
    {
        while (true)
        {
            var delay = await clock.WaitForDelayAsync(ct);

            if (delay <= TimeSpan.FromSeconds(15))
                return delay;
        }
    }

    static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));

        while (!condition())
            await Task.Delay(5, deadline.Token);
    }

    static async Task WaitUntilAsync(Func<Task<bool>> condition, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));

        while (!await condition())
            await Task.Delay(5, deadline.Token);
    }

    sealed class PrerequisiteControl
    {
        internal bool IsReady { get; set; }
        internal bool PermanentlyFailed { get; init; }
        internal int Checks;
    }

    sealed class DelayedPrerequisite(PrerequisiteControl control) : IBootstrapPrerequisite
    {
        public ValueTask<BootstrapPrerequisiteResult> CheckAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            _ = Interlocked.Increment(ref control.Checks);
            var result = control.PermanentlyFailed
                ? BootstrapPrerequisiteResult.Failed("schema_incompatible")
                : control.IsReady
                    ? BootstrapPrerequisiteResult.Ready
                    : BootstrapPrerequisiteResult.Pending("data_source_unavailable");
            return ValueTask.FromResult(result);
        }
    }

    sealed class TestWorkloadCoordinator(bool assign) : IWorkloadCoordinator
    {
        internal TaskCompletionSource<IReadOnlyCollection<WorkloadIdentity>> Declared { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<Task> OwnedRun { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task RunAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<WorkloadIdentity, CancellationToken, Task> run,
            CancellationToken ct = default
        )
        {
            var identities = workloads();
            Declared.TrySetResult(identities);

            if (!assign)
                return Task.Delay(Timeout.InfiniteTimeSpan, ct);

            var owned = run(Assert.Single(identities), ct);
            OwnedRun.TrySetResult(owned);
            return owned;
        }
    }

    sealed class DrivenCoordinator : IWorkloadCoordinator
    {
        internal TaskCompletionSource<(Func<WorkloadIdentity, CancellationToken, Task> Run, CancellationToken Token)> Assignment
        { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task RunAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<WorkloadIdentity, CancellationToken, Task> run,
            CancellationToken ct = default
        )
        {
            Assignment.TrySetResult((run, ct));
            return Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
    }
}
