namespace Cntryl.Portia;

/// <summary>Each transition releases its pass slot before waiting for more work.</summary>
public sealed class WorkloadPassTransitionTests
{
    /// <summary>A failed key keeps its own attempt count while another key uses the slot.</summary>
    [Fact]
    public async Task ShouldRunPeerAndKeepFailureBudgetGivenADeferredRetry()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var admission = new WorkerAdmission(1, clock);
        await using var provider = WorkloadLifecycleTestHost.Create();
        var failure = new IOException("reader unavailable");
        var failed = Create("failure", _ => ValueTask.FromException<ProjectionPassResult>(failure));
        var healthy = Create("healthy", _ => ValueTask.FromResult(default(ProjectionPassResult)));

        // Act
        var retry = await failed.StepAsync(true, ct);
        var idle = await healthy.StepAsync(false, ct);
        var terminal = await Record.ExceptionAsync(async () => await failed.StepAsync(retry.Woken, ct));

        // Assert
        Assert.Equal(WorkloadPassTransition.Action.Delay, retry.Next);
        Assert.InRange(retry.Delay, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        Assert.False(retry.Woken);
        Assert.Equal(WorkloadPassTransition.Action.WaitForEvents, idle.Next);
        var error = Assert.IsType<WorkloadFailureException>(terminal);
        Assert.Same(failure, error.InnerException);
        Assert.Equal(2, error.Attempts);
        Assert.Equal(0, admission.ObserveWorker().InFlight);
        return;

        WorkloadPassTransition Create(string name, Func<CancellationToken, ValueTask<ProjectionPassResult>> run) =>
            CreateTransition(provider, admission, clock, name, run);
    }

    /// <summary>A processor that fails further along has made progress, so its attempts start again.</summary>
    /// <param name="stage">The stage that fails after each advance.</param>
    [Theory]
    [InlineData(ProcessorFailureStage.Handling)]
    [InlineData(ProcessorFailureStage.Reading)]
    [InlineData(ProcessorFailureStage.Committing)]
    public async Task ShouldRestartAttemptBudgetGivenFailureAtLaterEvent(ProcessorFailureStage stage)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        await using var provider = WorkloadLifecycleTestHost.Create();
        var identity = new CheckpointIdentity("moving", EventStreamPattern.ForPattern("test", "reactors"));
        var reached = new Queue<ProjectionCheckpoint>([ProjectionCheckpoint.Start, new(new EventCursor("later")),
            new(new EventCursor("later"))]);
        var moving = CreateTransition(provider, new WorkerAdmission(1, clock), clock, "moving",
            _ => ValueTask.FromException<ProjectionPassResult>(new ProcessorFailureException(identity, reached.Dequeue(),
                stage, error: RequestError.Unavailable("offline"))));

        // Act
        var first = await moving.StepAsync(false, ct);
        var later = await moving.StepAsync(false, ct);
        var terminal = await Record.ExceptionAsync(async () => await moving.StepAsync(false, ct));

        // Assert
        Assert.Equal(WorkloadPassTransition.Action.Delay, first.Next);
        Assert.Equal(WorkloadPassTransition.Action.Delay, later.Next);
        Assert.Equal(2, Assert.IsType<WorkloadFailureException>(terminal).Attempts);
        Assert.Empty(reached);
    }

    /// <summary>An excess wakeup retains priority for its retry without occupying a waiter.</summary>
    [Fact]
    public async Task ShouldRunColdPassWithinPriorityBurstGivenOverflowingWakeups()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var admission = new WorkerAdmission(1, clock);
        await using var provider = WorkloadLifecycleTestHost.Create();
        Func<CancellationToken, ValueTask<ProjectionPassResult>> idle =
            _ => ValueTask.FromResult(default(ProjectionPassResult));
        var cold = CreateTransition(provider, admission, clock, "cold", idle);
        var hot = CreateTransition(provider, admission, clock, "hot", idle);
        using var held = await admission.EnterAsync([], false, ct);
        var pendingCold = cold.StepAsync(false, ct).AsTask();
        var priority = Enumerable.Range(0, 255).Select(_ => admission.EnterAsync([], true, ct)).ToArray();

        // Act
        var overflow = await hot.StepAsync(true, ct);
        var queued = admission.ObserveWorker().Queued;
        held.Dispose();

        foreach (var waiter in priority.Take(8))
        {
            using var permit = await waiter.WaitAsync(TimeSpan.FromSeconds(2), ct);
        }

        var coldResult = await pendingCold.WaitAsync(TimeSpan.FromSeconds(2), ct);

        foreach (var waiter in priority.Skip(8))
        {
            using var permit = await waiter.WaitAsync(TimeSpan.FromSeconds(2), ct);
        }

        var recovered = await hot.StepAsync(overflow.Woken, ct);

        // Assert
        Assert.Equal(256, queued);
        Assert.Equal(WorkloadPassTransition.Action.Delay, overflow.Next);
        Assert.InRange(overflow.Delay, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100));
        Assert.True(overflow.Woken);
        Assert.Equal(WorkloadPassTransition.Action.WaitForEvents, coldResult.Next);
        Assert.Equal(WorkloadPassTransition.Action.WaitForEvents, recovered.Next);
        Assert.Equal(0, admission.ObserveWorker().Queued);
    }

    /// <summary>Simultaneous retries keep per-workload budgets without retaining admission slots or waiters.</summary>
    [Fact]
    public async Task ShouldRetainIndependentBudgetsGivenEveryWorkloadFails()
    {
        // Arrange
        const int count = 512;
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var admission = new WorkerAdmission(1, clock);
        await using var provider = WorkloadLifecycleTestHost.Create();
        var failure = new IOException("reader unavailable");
        var workloads = Enumerable.Range(0, count).Select(index => CreateTransition(provider, admission, clock,
            $"failure-{index}", _ => ValueTask.FromException<ProjectionPassResult>(failure))).ToArray();

        // Act
        var decisions = await Task.WhenAll(workloads.Select(workload => workload.StepAsync(false, ct).AsTask()));
        var demand = admission.ObserveWorker();
        var retries = await Task.WhenAll(workloads.Select(workload =>
            Record.ExceptionAsync(async () => await workload.StepAsync(false, ct)).AsTask()));

        // Assert
        Assert.Equal(count, decisions.Count(decision => decision.Next == WorkloadPassTransition.Action.Delay));
        Assert.Equal(0, demand.Queued);
        Assert.Equal(0, demand.InFlight);
        Assert.All(retries, retry => Assert.Equal(2, Assert.IsType<WorkloadFailureException>(retry).Attempts));
    }

    static WorkloadPassTransition CreateTransition(
        IServiceProvider provider,
        WorkerAdmission admission,
        TimeProvider clock,
        string name,
        Func<CancellationToken, ValueTask<ProjectionPassResult>> run
    )
    {
        var descriptor = new WorkloadLifecycleDescriptor(run);
        var registration = new WorkloadRegistration(descriptor, name, WorkloadScope.Global, options =>
        {
            options.FailureAttemptLimit = 2;
            options.PollInterval = TimeSpan.FromSeconds(10);
        });
        var identity = new WorkloadIdentity(name);
        var pass = new WorkloadPass(provider.GetRequiredService<IServiceScopeFactory>(), admission, registration,
            identity, null, null, null);
        return new WorkloadPassTransition(pass, registration, identity, clock, null, null);
    }
}
