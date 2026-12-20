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

        // Leave the ninth priority waiter held until the cold pass has used the slot.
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

    /// <summary>Concurrent failures keep independent retry budgets without retaining wakeup priority or permits.</summary>
    [Fact]
    public async Task ShouldReleaseAdmissionForIndependentRetriesGivenConcurrentFailures()
    {
        // Arrange
        const int count = 512;
        const int concurrentPasses = 4;
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var admission = new WorkerAdmission(concurrentPasses, clock);
        await using var provider = WorkloadLifecycleTestHost.Create();
        var activePasses = new List<ProcessorWorkerAdmissionStatus>();
        var pendingRetries = new List<(WorkloadPassTransition Workload, WorkloadPassTransition.Decision Decision)>(count);

        // Act
        for (var start = 0; start < count; start += concurrentPasses)
        {
            var cohortEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFailures = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var attemptsEntered = 0;
            var workloads = Enumerable.Range(start, concurrentPasses).Select(index => CreateTransition(provider,
                admission, clock, $"failure-{index}", FailTogetherAsync)).ToArray();
            var firstAttempts = workloads.Select(workload => workload.StepAsync(true, ct).AsTask()).ToArray();

            WorkloadPassTransition.Decision[] decisions;

            try
            {
                await cohortEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                activePasses.Add(admission.ObserveWorker());
            }
            finally
            {
                releaseFailures.TrySetResult();
                decisions = await Task.WhenAll(firstAttempts).WaitAsync(TimeSpan.FromSeconds(10), ct);
            }

            pendingRetries.AddRange(workloads.Zip(decisions));

            async ValueTask<ProjectionPassResult> FailTogetherAsync(CancellationToken token)
            {
                if (Interlocked.Increment(ref attemptsEntered) == concurrentPasses)
                    cohortEntered.TrySetResult();

                await releaseFailures.Task.WaitAsync(token);
                throw new IOException("reader unavailable");
            }
        }

        var waitingForRetry = admission.ObserveWorker();
        var retries = await Task.WhenAll(pendingRetries.Select(entry =>
            Record.ExceptionAsync(async () => await entry.Workload.StepAsync(entry.Decision.Woken, ct)).AsTask()));
        var afterRetry = admission.ObserveWorker();

        // Assert
        Assert.Equal(count / concurrentPasses, activePasses.Count);
        Assert.All(activePasses, active =>
        {
            Assert.Equal(concurrentPasses, active.InFlight);
            Assert.Equal(0, active.Queued);
        });
        Assert.Equal(count, pendingRetries.Count);
        Assert.All(pendingRetries, entry =>
        {
            Assert.Equal(WorkloadPassTransition.Action.Delay, entry.Decision.Next);
            Assert.False(entry.Decision.Woken);
        });
        Assert.Equal(0, waitingForRetry.Queued);
        Assert.Equal(0, waitingForRetry.InFlight);
        Assert.All(retries, retry => Assert.Equal(2, Assert.IsType<WorkloadFailureException>(retry).Attempts));
        Assert.Equal(0, afterRetry.Queued);
        Assert.Equal(0, afterRetry.InFlight);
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
            identity, null, null, null, null);
        return new WorkloadPassTransition(pass, registration, identity, clock, null, null);
    }
}
