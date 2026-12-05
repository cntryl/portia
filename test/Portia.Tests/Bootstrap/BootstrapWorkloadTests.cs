using System.Threading.Channels;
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
        var firstDelay = await clock.WaitForDelayAsync(ct);
        var first = await probe.Disposals.Reader.ReadAsync(ct);
        var other = run(new WorkloadIdentity("other"), owned);
        var otherScope = await probe.Disposals.Reader.ReadAsync(ct);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var retryScope = await probe.Disposals.Reader.ReadAsync(ct);
        var secondDelay = await clock.WaitForDelayAsync(ct);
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

    /// <summary>A persistent transient failure parks after three attempts.</summary>
    [Fact]
    public async Task ShouldParkGivenTransientFailuresExhaustTheAttemptBudget()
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

        // Act
        await host.StartAsync(ct);
        var run = await coordinator.OwnedRun.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        clock.Advance(await clock.WaitForDelayAsync(ct));
        clock.Advance(await clock.WaitForDelayAsync(ct));
        var failure = await log.Failure.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var completedBeforeStop = run.IsCompleted;
        await host.StopAsync(ct);

        // Assert
        Assert.False(completedBeforeStop);
        Assert.Equal(3, probe.Started.Reader.Count);
        Assert.Equal(3, probe.Disposals.Reader.Count);
        Assert.Contains("3 attempts with Unavailable", failure.Message, StringComparison.Ordinal);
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
        _ = await clock.WaitForDelayAsync(ct);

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
        WorkloadScope scope = WorkloadScope.Global
    )
    {
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddSingleton(probe);
        var app = builder.Services.AddPortia().AddRequestHandler<StartupHandler>();
        configure(app);
        _ = app.AddBootstrap<StartupBootstrapHandler>(name, scope);

        if (activateWorkers)
            _ = app.AddWorkers();

        return builder.Build();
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

    internal sealed class BootstrapFailureLog : ILogger<PortiaWorkloadService>
    {
        internal TaskCompletionSource<(string Message, Exception? Exception)> Failure { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (eventId.Name == "BootstrapFailed")
                Failure.TrySetResult((formatter(state, exception), exception));
        }
    }

    internal sealed class StartupProbe
    {
        internal Func<CancellationToken, ValueTask<Result>>? Run { get; set; }
        internal TaskCompletionSource? FinishDisposal { get; init; }
        internal Channel<WorkloadIdentity> Started { get; } = Channel.CreateUnbounded<WorkloadIdentity>();
        internal Channel<StartupBootstrapHandler> Disposals { get; } = Channel.CreateUnbounded<StartupBootstrapHandler>();
        internal TaskCompletionSource<Result> Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource DisposalStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool SawSystemActor { get; set; }
    }

    internal sealed record StartupCommand : IRequest;

    internal sealed class StartupBootstrapHandler(StartupProbe probe, IRequestBus requests, WorkloadContext workload)
        : IBootstrapHandler, IAsyncDisposable
    {
        public async ValueTask<Result> HandleAsync(CancellationToken ct)
        {
            probe.Started.Writer.TryWrite(workload.Identity);

            try
            {
                return await requests.SendAsync(new StartupCommand(), RequestActor.System, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                probe.Cancelled.TrySetResult();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            probe.DisposalStarted.TrySetResult();

            if (probe.FinishDisposal is { } finish)
                await finish.Task.WaitAsync(TestContext.Current.CancellationToken);

            probe.Disposals.Writer.TryWrite(this);
            probe.Disposed.TrySetResult();
        }
    }

    internal sealed class StartupHandler(StartupProbe probe) : IRequestHandler<StartupCommand>
    {
        public async ValueTask<Result> HandleAsync(IRequestContext<StartupCommand> context, CancellationToken ct)
        {
            probe.SawSystemActor = RequestActor.IsSystem(context.Actor);
            return probe.Run is { } run ? await run(ct) : await probe.Finish.Task.WaitAsync(ct);
        }
    }
}
