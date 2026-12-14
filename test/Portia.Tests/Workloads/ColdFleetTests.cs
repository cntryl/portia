using System.Diagnostics;

namespace Cntryl.Portia;

/// <summary>Three replicas share a constrained store during initial catch-up.</summary>
public sealed class ColdFleetTests
{
    /// <summary>Every assigned processor reaches the end of an empty store without restarting.</summary>
    [Fact]
    public async Task ShouldCatchUpGivenThreeColdWorkers()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var provider = WorkloadLifecycleTestHost.Create();
        var store = new ColdStore(64, TimeSpan.FromMilliseconds(2));
        var workers = Enumerable.Range(0, 3).Select(replica =>
        {
            var registrations = Enumerable.Range(0, 240).Select(index =>
            {
                var projector = index < 90;
                var descriptor = new WorkloadLifecycleDescriptor(token => store.ReadAsync(index == 0, token),
                    kind: projector ? "projector" : "reactor");
                return new WorkloadRegistration(descriptor, $"cold-{replica}-{index}", WorkloadScope.Global,
                    options =>
                    {
                        options.PollInterval = TimeSpan.FromMinutes(1);
                        options.MaximumFailureDelay = TimeSpan.FromMilliseconds(10);
                    });
            });
            return new PortiaWorkloadService(provider.GetRequiredService<IServiceScopeFactory>(), registrations,
                provider.GetRequiredService<IServiceProviderIsService>(), [store],
                classifiers: [new CapacityClassifier(static (error, _) =>
                    error is CatalogRollback ? WorkerAdmission.Projections : null)]);
        }).ToArray();
        var timer = Stopwatch.StartNew();

        // Act
        try
        {
            await Task.WhenAll(workers.Select(worker => worker.StartAsync(ct)));
            await store.Drained.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
        finally
        {
            await Task.WhenAll(workers.Select(worker => worker.StopAsync(ct)));

            foreach (var worker in workers)
                worker.Dispose();
        }

        // Assert
        TestContext.Current.TestOutputHelper!.WriteLine($"Elapsed {timer.Elapsed}, peak {store.Peak}, refused {store.Refused}");
        Assert.Equal(720, store.Completed);
        Assert.Equal(0, store.Refused);
        Assert.Equal(2, store.Conflicts);
        Assert.Equal(722, store.Attempts);
        Assert.All(workers, worker => Assert.False(worker.ExecuteTask!.IsFaulted));
    }

    sealed class CatalogRollback : Exception;

    sealed class ColdStore(int limit, TimeSpan latency) : IWorkloadCoordinator
    {
        readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int _replicas;
        int _active;
        int _revision;
        internal int Conflicts;
        internal int Attempts;
        internal readonly TaskCompletionSource Drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Peak;
        internal int Refused;
        internal int Completed;

        public Task RunAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<WorkloadIdentity, CancellationToken, Task> run,
            CancellationToken ct = default
        )
        {
            var tasks = Task.WhenAll(workloads().OrderBy(id => id.Name, StringComparer.Ordinal).Select(id => run(id, ct)));

            if (Interlocked.Increment(ref _replicas) == 3)
                _ = _started.TrySetResult();

            return tasks;
        }

        internal async ValueTask<ProjectionPassResult> ReadAsync(bool prepare, CancellationToken ct)
        {
            // The first projector on each replica stages against the same catalog revision.
            var revision = Volatile.Read(ref _revision);
            _ = Interlocked.Increment(ref Attempts);
            var active = Interlocked.Increment(ref _active);
            lock (_started)
                Peak = Math.Max(Peak, active);

            try
            {
                await _started.Task.WaitAsync(ct);

                if (active > limit)
                {
                    _ = Interlocked.Increment(ref Refused);
                    throw new InvalidOperationException("Connection capacity exhausted");
                }

                if (prepare && revision == 0 && Interlocked.CompareExchange(ref _revision, 1, 0) != 0)
                {
                    _ = Interlocked.Increment(ref Conflicts);
                    throw new CatalogRollback();
                }

                await Task.Delay(latency, ct);

                if (Interlocked.Increment(ref Completed) == 720)
                    _ = Drained.TrySetResult();

                return default;
            }
            finally
            {
                _ = Interlocked.Decrement(ref _active);
            }
        }
    }
}
