namespace Cntryl.Portia;

/// <summary>The owned workload set is rebuilt only when it changes, so coordinators can cache derived placement.</summary>
public sealed class WorkloadSnapshotTests
{
    /// <summary>Repeated snapshot reads without a membership change return the same set instance.</summary>
    [Fact]
    public async Task ShouldReturnSameSnapshotGivenNoWorkloadChange()
    {
        // Arrange
        var directory = new FixedTenantDirectory(new TenantId("a"), new TenantId("b"));
        await using var provider = WorkloadLifecycleTestHost.Create(directory);
        var descriptor = new WorkloadLifecycleDescriptor(
            ct => new ValueTask<ProjectionPassResult>(Task.Delay(Timeout.InfiniteTimeSpan, ct)
                .ContinueWith(_ => default(ProjectionPassResult), TaskScheduler.Default)),
            () => EventStreamPattern.ForTenant("events"));
        var coordinator = new CapturingCoordinator();
        using var worker = WorkloadLifecycleTestHost.Worker(provider, descriptor, coordinator: coordinator,
            directory: directory);
        await worker.StartAsync(TestContext.Current.CancellationToken);
        var workloads = await coordinator.Workloads.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        while (workloads().Count < 2)
            await Task.Delay(10, TestContext.Current.CancellationToken);

        // Act
        var first = workloads();
        var second = workloads();
        await worker.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Same(first, second);
        Assert.IsNotType<WorkloadIdentity[]>(first);
        Assert.Equal(2, first.Count);
        Assert.Contains(new WorkloadIdentity("test", new TenantId("a")), first);
        Assert.Contains(new WorkloadIdentity("test", new TenantId("b")), first);
    }

    sealed class CapturingCoordinator : IWorkloadCoordinator
    {
        public TaskCompletionSource<Func<IReadOnlyCollection<WorkloadIdentity>>> Workloads { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task RunAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<WorkloadIdentity, CancellationToken, Task> run,
            CancellationToken ct = default
        )
        {
            _ = Workloads.TrySetResult(workloads);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
    }
}
