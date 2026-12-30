using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>Bootstrap retries and stalls remain attributable while other work needs capacity.</summary>
public sealed class BootstrapRecoveryTests
{
    static readonly WorkloadIdentity Key = new("seed");

    /// <summary>Repeated unavailable results need a bounded warning and actionable health data.</summary>
    [Fact]
    public async Task ShouldNameTheBlockerGivenRepeatedUnavailableResults()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var services = WorkloadLifecycleTestHost.Create();
        var clock = new ManualTestClock();
        var logs = new CapturingLogger();
        var status = new ProcessorRuntimeStatusRegistry();
        var worker = Runtime(services, clock, logs, status);
        var assignment = Assign(worker, _ => ValueTask.FromResult(Result.Failure(RequestError.Unavailable("private detail"))), ct);

        // Act
        for (var attempt = 0; attempt < 16; attempt++)
            clock.Advance((await assignment.Step(false, ct)).Delay);

        var health = await new WorkerRuntimeReadinessCheck(status).CheckHealthAsync(new HealthCheckContext(), ct);
        var current = status.Observe(Key);
        await assignment.End(TimeSpan.Zero);

        // Assert
        var warnings = logs.Entries.Where(item => item.Level == LogLevel.Warning).ToArray();
        Assert.InRange(warnings.Length, 1, 6);
        Assert.All(warnings, item =>
        {
            Assert.Contains("seed", item.Message, StringComparison.Ordinal);
            Assert.Contains("Unavailable", item.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("private detail", item.Message, StringComparison.Ordinal);
        });
        Assert.Equal(HealthStatus.Unhealthy, health.Status);
        Assert.Equal("seed", health.Data["bootstrap_1_name"]);
        Assert.Equal("retry_wait", health.Data["bootstrap_1_phase"]);
        Assert.Equal(16, health.Data["bootstrap_1_attempt"]);
        Assert.Equal("Unavailable", health.Data["bootstrap_1_reason"]);
        Assert.Equal(0, current!.AttemptLimit);
        Assert.False(current.HoldsPermit);
        Assert.Equal(0, worker.Passes.ObserveWorker().InFlight);
    }

    /// <summary>A bootstrap awaiting application work holds its slot until it is slow enough to report.</summary>
    [Fact]
    public async Task ShouldReportPermitAndStallGivenBlockedHandler()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var services = WorkloadLifecycleTestHost.Create();
        var clock = new ManualTestClock();
        var logs = new CapturingLogger();
        var status = new ProcessorRuntimeStatusRegistry();
        var worker = Runtime(services, clock, logs, status);
        var release = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var assignment = Assign(worker, token => new(release.Task.WaitAsync(token)), ct);
        var run = assignment.Step(false, ct);

        // Act
        clock.Advance(TimeSpan.FromSeconds(10));
        var early = status.Observe(Key);
        clock.Advance(TimeSpan.FromSeconds(25));
        var observed = status.Observe(Key);
        clock.SetBack(TimeSpan.FromMinutes(1));
        var health = await new WorkerRuntimeReadinessCheck(status).CheckHealthAsync(new HealthCheckContext(), ct);
        release.SetResult(Result.Success);
        _ = await run;
        var after = status.Observe(Key);
        await assignment.End(TimeSpan.Zero);

        // Assert
        Assert.True(early!.HoldsPermit);
        Assert.Equal("processing", early.Phase);
        Assert.False(observed!.HoldsPermit);
        Assert.Equal("long_running", observed.Phase);
        Assert.Equal("handler", observed.Stage);
        Assert.Equal("long_running", health.Data["bootstrap_1_phase"]);
        Assert.Equal(1, health.Data["bootstrap_1_attempt"]);
        Assert.Equal(35d, health.Data["bootstrap_1_elapsed_seconds"]);
        var warning = Assert.Single(logs.Entries, item => item.Level == LogLevel.Warning);
        Assert.Contains("seed", warning.Message, StringComparison.Ordinal);
        Assert.Contains("00:00:35", warning.Message, StringComparison.Ordinal);
        Assert.Equal("completed", after!.Phase);
        Assert.False(after.HoldsPermit);
    }

    /// <summary>The readiness details distinguish serial processing from an emergency stop.</summary>
    [Theory]
    [InlineData(16, 1, "host_memory_critical")]
    [InlineData(1, 0, "host_memory_emergency")]
    public async Task ShouldExposeAdmissionGivenLowMemoryHeadroom(long available, int target, string reason)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var gate = new WorkerAdmission(4, new ManualTestClock());
        gate.ObserveHostPressure(new WorkerHostPressureSample(1, available, 512, true, false));

        // Act
        var health = await new WorkerRuntimeReadinessCheck(admission: gate).CheckHealthAsync(new HealthCheckContext(), ct);

        // Assert
        Assert.Equal(HealthStatus.Healthy, health.Status);
        Assert.Equal(target == 0, health.Data["worker_admission_paused"]);
        Assert.Equal(target, health.Data["worker_admission_target"]);
        Assert.Equal(reason, health.Data["worker_admission_reason"]);
    }

    /// <summary>Waiting for a permit spends no attempt budget and must not look like a hung handler.</summary>
    [Fact]
    public async Task ShouldReportAdmissionWaitGivenBusyWorker()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var services = WorkloadLifecycleTestHost.Create();
        var clock = new ManualTestClock();
        var status = new ProcessorRuntimeStatusRegistry();
        var worker = Runtime(services, clock, new CapturingLogger(), status);
        using var held = await worker.Passes.EnterAsync([], false, ct);
        var assignment = Assign(worker, _ => ValueTask.FromResult(Result.Success), ct);
        var run = assignment.Step(false, ct);

        // Act
        clock.Advance(TimeSpan.FromMinutes(5));
        var observed = status.Observe(Key);
        held.Dispose();
        _ = await run;
        var after = status.Observe(Key);
        await assignment.End(TimeSpan.Zero);

        // Assert
        Assert.Equal("waiting_for_admission", observed!.Phase);
        Assert.False(observed.HoldsPermit);
        Assert.Equal("completed", after!.Phase);
    }

    /// <summary>
    ///     A bootstrap can wait for a processor that needs its slot, or simply be slow. It gives the slot back and
    ///     keeps running, because cancelling it could repeat a command or stop a start that was going to finish.
    /// </summary>
    [Fact]
    public async Task ShouldReleaseCapacityAndCompleteGivenBootstrapWaitsOnSameWorker()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var services = WorkloadLifecycleTestHost.Create();
        var clock = new ManualTestClock();
        var status = new ProcessorRuntimeStatusRegistry();
        var worker = Runtime(services, clock, new CapturingLogger(), status);
        var activated = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var assignment = Assign(worker, token =>
        {
            attempts++;
            return new ValueTask<Result>(activated.Task.WaitAsync(token));
        }, ct);
        var run = assignment.Step(false, ct).AsTask();
        var peer = worker.Passes.EnterAsync([], false, ct);
        var peerWaited = !peer.IsCompleted;

        // Act
        clock.Advance(TimeSpan.FromSeconds(30));
        var winner = await Task.WhenAny(peer, Task.Delay(TimeSpan.FromSeconds(2), ct));
        clock.Advance(TimeSpan.FromMinutes(18));
        activated.SetResult(Result.Success);
        var schedule = await run;
        using var permit = await peer;
        var observed = status.Observe(Key);
        var inFlight = worker.Passes.ObserveWorker().InFlight;
        await assignment.End(TimeSpan.Zero);

        // Assert
        Assert.True(peerWaited);
        Assert.Same(peer, winner);
        Assert.Equal(1, attempts);
        Assert.Equal(Timeout.InfiniteTimeSpan, schedule.Delay);
        Assert.Equal("completed", observed!.Phase);
        Assert.Equal(1, inFlight);
    }

    /// <summary>A long threshold applies as configured, and its timer must never fail on the thread that runs it.</summary>
    /// <param name="threshold">The configured threshold.</param>
    [Theory]
    [InlineData("2.00:00:00")]
    [InlineData("10675199.02:48:05.4775807")]
    public async Task ShouldKeepSlotGivenThresholdLongerThanATimerRuns(string threshold)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var services = WorkloadLifecycleTestHost.Create();
        var clock = new ManualTestClock();
        var logs = new CapturingLogger();
        var worker = Runtime(services, clock, logs, new ProcessorRuntimeStatusRegistry()) with
        {
            StallThreshold = TimeSpan.Parse(threshold, System.Globalization.CultureInfo.InvariantCulture)
        };
        var done = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var assignment = Assign(worker, _ => new ValueTask<Result>(done.Task), ct);
        var run = assignment.Step(false, ct).AsTask();

        // Act
        var failure = Record.Exception(() => clock.Advance(TimeSpan.FromDays(1)));
        var inFlight = worker.Passes.ObserveWorker().InFlight;
        done.SetResult(Result.Success);
        _ = await run;
        await assignment.End(TimeSpan.Zero);

        // Assert
        Assert.Null(failure);
        Assert.Equal(1, inFlight);
        Assert.DoesNotContain(logs.Entries, static item => item.Level == LogLevel.Warning);
    }

    /// <summary>
    ///     An attempt that could be retried did not fail for good because its worker is stopping. The next owner
    ///     runs it, so nobody has to intervene.
    /// </summary>
    [Fact]
    public async Task ShouldNotReportFailureGivenOwnershipEndsDuringRetryableAttempt()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var services = WorkloadLifecycleTestHost.Create();
        using var ownership = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var logs = new CapturingLogger();
        var status = new ProcessorRuntimeStatusRegistry();
        var worker = Runtime(services, new ManualTestClock(), logs, status);
        var assignment = Assign(worker, async _ =>
        {
            await ownership.CancelAsync();
            return Result.Failure(RequestError.Unavailable("stopping"));
        }, ownership.Token);

        // Act
        var schedule = await assignment.Step(false, ownership.Token);
        var observed = status.Observe(Key);
        await assignment.End(TimeSpan.Zero);

        // Assert
        Assert.Equal(Timeout.InfiniteTimeSpan, schedule.Delay);
        Assert.NotEqual("failed", observed?.Phase);
        Assert.DoesNotContain(logs.Entries, static item => item.Level == LogLevel.Error);
    }

    /// <summary>Fatal process failures must reach supervision instead of being parked as an application refusal.</summary>
    [Fact]
    public async Task ShouldSurfaceFatalFailureGivenHandlerFault()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var services = WorkloadLifecycleTestHost.Create();
        var worker = Runtime(services, new ManualTestClock(), new CapturingLogger(), new ProcessorRuntimeStatusRegistry());
        var failure = new InvalidProgramException();
        var assignment = Assign(worker, _ => ValueTask.FromException<Result>(failure), ct);

        // Act
        var error = await Record.ExceptionAsync(() => assignment.Step(false, ct).AsTask());
        await assignment.End(TimeSpan.Zero);

        // Assert
        Assert.Same(failure, Assert.IsType<WorkloadFailureException>(error).InnerException);
        Assert.Equal(0, worker.Passes.ObserveWorker().InFlight);
    }

    static WorkerRuntime Runtime(
        IServiceProvider services,
        TimeProvider clock,
        ILogger logger,
        ProcessorRuntimeStatusRegistry status
    ) =>
        new(services.GetRequiredService<IServiceScopeFactory>(), new WorkerAdmission(1, clock), clock, logger, null,
            status, TimeSpan.FromSeconds(30));

    static ShardDispatch.Assignment Assign(WorkerRuntime worker, Func<CancellationToken, ValueTask<Result>> run, CancellationToken ct)
    {
        var registration = new BootstrapRegistration(Key.Name, WorkloadScope.Global, typeof(Handler), [], _ => new Handler(run));
        return new BootstrapRunner(worker, []).Declare(registration).Assign!(Key, () => { }, new WorkloadOwnership(ct));
    }

    sealed class Handler(Func<CancellationToken, ValueTask<Result>> run) : IBootstrapHandler
    {
        public ValueTask<Result> HandleAsync(CancellationToken ct) => run(ct);
    }
}
