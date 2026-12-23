using System.Collections.Concurrent;

namespace Cntryl.Portia;

/// <summary>Verifies the reusable distributed coordinator conformance contract.</summary>
public sealed class WorkloadCoordinatorConformanceTests
{
    /// <summary>A shared exclusive owner registry satisfies the black-box contract.</summary>
    [Fact]
    public async Task ShouldAcceptCoordinatorGivenExclusiveOwnership()
    {
        // Arrange
        var probe = new SharedProbe(false);

        // Act
        var exception =
            await Record.ExceptionAsync(async () => await WorkloadCoordinatorConformance.VerifyAsync(probe, TestContext.Current.CancellationToken));

        // Assert
        Assert.Null(exception);
    }

    /// <summary>Independent workers that both claim every workload are rejected.</summary>
    [Fact]
    public async Task ShouldRejectCoordinatorGivenDuplicateOwners()
    {
        // Arrange
        var probe = new SharedProbe(true);

        // Act
        var exception = await Record.ExceptionAsync(() =>
            WorkloadCoordinatorConformance.VerifyAsync(probe, TestContext.Current.CancellationToken).AsTask());

        // Assert
        _ = Assert.IsType<ConformanceViolationException>(exception);
        Assert.Contains("concurrent owners", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>A surviving worker that never acquires released work is rejected.</summary>
    [Fact]
    public async Task ShouldRejectCoordinatorGivenMissingTakeover()
    {
        // Arrange
        var probe = new MissingTakeoverProbe();

        // Act
        var exception = await Record.ExceptionAsync(() =>
            WorkloadCoordinatorConformance.VerifyAsync(probe, TestContext.Current.CancellationToken).AsTask());

        // Assert
        _ = Assert.IsType<ConformanceViolationException>(exception);
        Assert.Contains("take over", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>Releasing a lease before its old callback stops is rejected after takeover.</summary>
    [Fact]
    public async Task ShouldRejectCoordinatorGivenOverlapDuringTakeover()
    {
        // Arrange
        var probe = new SharedProbe(false, true);

        // Act
        var exception = await Record.ExceptionAsync(() =>
            WorkloadCoordinatorConformance.VerifyAsync(probe, probe.ObservePass, TestContext.Current.CancellationToken).AsTask());

        // Assert
        _ = Assert.IsType<ConformanceViolationException>(exception);
        Assert.Contains("concurrent owners", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>A retained workload that silently stops is not considered stable.</summary>
    [Fact]
    public async Task ShouldRejectCoordinatorGivenStoppedRetainedWorkload()
    {
        // Arrange
        var probe = new ReconciliationFailureProbe(ReconciliationFailure.DropRetained);

        // Act
        var exception = await Record.ExceptionAsync(() =>
            WorkloadCoordinatorConformance.VerifyAsync(
                probe, probe.ObservePass, TestContext.Current.CancellationToken).AsTask());

        // Assert
        _ = Assert.IsType<ConformanceViolationException>(exception);
        Assert.Contains("Unchanged reconciliation", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>A revoked workload reacquired on a later reconciliation is rejected.</summary>
    [Fact]
    public async Task ShouldRejectCoordinatorGivenReacquiredRevokedWorkload()
    {
        // Arrange
        var probe = new ReconciliationFailureProbe(ReconciliationFailure.ReacquireRevoked);

        // Act
        var exception = await Record.ExceptionAsync(() =>
            WorkloadCoordinatorConformance.VerifyAsync(
                probe, TestContext.Current.CancellationToken).AsTask());

        // Assert
        _ = Assert.IsType<ConformanceViolationException>(exception);
        Assert.Contains("reacquired", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>A coordinator that never starts work reports initial acquisition, not takeover.</summary>
    [Fact]
    public async Task ShouldReportMissingAcquisitionGivenNoInitialAcquisition()
    {
        // Arrange
        var probe = new NoStartProbe();

        // Act
        var exception = await Record.ExceptionAsync(() =>
            WorkloadCoordinatorConformance.VerifyAsync(probe, TestContext.Current.CancellationToken).AsTask());

        // Assert
        _ = Assert.IsType<ConformanceViolationException>(exception);
        Assert.Contains("No worker acquired", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>A coordinator that ignores shutdown cancellation is rejected within a bounded time.</summary>
    [Fact]
    public async Task ShouldBoundCleanupGivenProbeIgnoringCancellation()
    {
        // Arrange
        var verification = WorkloadCoordinatorConformance.VerifyAsync(new IgnoringCancellationProbe(), TestContext.Current.CancellationToken).AsTask();
        // The probe still enforces its 500 ms convergence limit. This independent hang watchdog
        // needs scheduler headroom on loaded runners; its timeout must never count as conformance.

        // Act
        var exception = await Record.ExceptionAsync(() =>
            verification.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        // Assert
        _ = Assert.IsType<ConformanceViolationException>(exception);
        Assert.Contains("shutdown", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A cleanup timeout does not replace an earlier ownership violation.</summary>
    [Fact]
    public async Task ShouldPreservePrimaryViolationGivenCleanupAlsoFails()
    {
        // Arrange
        var probe = new IgnoringCancellationProbe(true);

        // Act
        var exception = await Record.ExceptionAsync(() =>
            WorkloadCoordinatorConformance.VerifyAsync(probe, TestContext.Current.CancellationToken).AsTask());

        // Assert
        _ = Assert.IsType<ConformanceViolationException>(exception);
        Assert.Contains("concurrent owners", exception.Message, StringComparison.Ordinal);
    }

    sealed class SharedProbe(bool duplicateOwners, bool releaseBeforeStop = false)
        : IWorkloadCoordinatorConformanceProbe
    {
        readonly ConcurrentDictionary<WorkloadIdentity, object> _owners = new();
        readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource _reacquired = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TimeSpan ConvergenceTimeout => TimeSpan.FromSeconds(2);
        public TimeSpan StabilityWindow => TimeSpan.FromMilliseconds(50);

        public ValueTask ResetAsync(CancellationToken ct = default)
        {
            _owners.Clear();
            return ValueTask.CompletedTask;
        }

        public ValueTask<IWorkloadCoordinatorConformanceWorker> OpenWorkerAsync(CancellationToken ct = default) =>
            ValueTask.FromResult<IWorkloadCoordinatorConformanceWorker>(
                new CoordinatorWorker(new SharedCoordinator(_owners, duplicateOwners, releaseBeforeStop,
                    _released, _reacquired), releaseBeforeStop ? ReleaseWaiterAsync : null));

        internal void ObservePass()
        {
            if (_released.Task.IsCompleted)
                _reacquired.TrySetResult();
        }

        ValueTask ReleaseWaiterAsync()
        {
            _reacquired.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    sealed class SharedCoordinator(
        ConcurrentDictionary<WorkloadIdentity, object> owners,
        bool duplicateOwners,
        bool releaseBeforeStop = false,
        TaskCompletionSource? released = null,
        TaskCompletionSource? reacquired = null)
        : IWorkloadCoordinator
    {
        readonly object _owner = new();

        public async Task RunAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<WorkloadIdentity, CancellationToken, Task> run,
            CancellationToken ct = default
        )
        {
            var active = new Dictionary<WorkloadIdentity, (CancellationTokenSource Cancellation, Task Run)>();

            try
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var current = workloads().ToHashSet();

                    foreach (var identity in active.Keys.Where(identity => !current.Contains(identity)).ToArray())
                        await ReleaseAsync(identity).ConfigureAwait(false);

                    foreach (var identity in current)
                    {
                        if (active.ContainsKey(identity) || (!duplicateOwners && !owners.TryAdd(identity, _owner)))
                            continue;

                        var cancellation = releaseBeforeStop
                            ? new CancellationTokenSource()
                            : CancellationTokenSource.CreateLinkedTokenSource(ct);
                        active.Add(identity, (cancellation, run(identity, cancellation.Token)));
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(5), ct).ConfigureAwait(false);
                }
            }
            finally
            {
                foreach (var identity in active.Keys.ToArray())
                    await ReleaseAsync(identity).ConfigureAwait(false);
            }


            async Task ReleaseAsync(WorkloadIdentity identity)
            {
                var owned = active[identity];
                active.Remove(identity);

                if (releaseBeforeStop && !duplicateOwners)
                {
                    _ = owners.TryRemove(new KeyValuePair<WorkloadIdentity, object>(identity, _owner));
                    // Keep the old callback alive until the survivor actually enters its callback.
                    // A timed delay could expire before a loaded scheduler runs the survivor.
                    released!.TrySetResult();
                    await reacquired!.Task.ConfigureAwait(false);
                }


                await owned.Cancellation.CancelAsync().ConfigureAwait(false);

                try
                {
                    await owned.Run.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (owned.Cancellation.IsCancellationRequested)
                {
                }
                finally
                {
                    if (!duplicateOwners && !releaseBeforeStop)
                        _ = owners.TryRemove(new KeyValuePair<WorkloadIdentity, object>(identity, _owner));

                    owned.Cancellation.Dispose();
                }
            }
        }
    }

    sealed class MissingTakeoverProbe : IWorkloadCoordinatorConformanceProbe
    {
        int _workers;
        public TimeSpan ConvergenceTimeout => TimeSpan.FromMilliseconds(500);
        public TimeSpan StabilityWindow => TimeSpan.FromMilliseconds(100);
        public ValueTask ResetAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

        public ValueTask<IWorkloadCoordinatorConformanceWorker> OpenWorkerAsync(CancellationToken ct = default) =>
            ValueTask.FromResult<IWorkloadCoordinatorConformanceWorker>(new CoordinatorWorker(
                Interlocked.Increment(ref _workers) == 1
                    ? new FirstOwnerCoordinator()
                    : new InertCoordinator()));
    }

    sealed class NoStartProbe : IWorkloadCoordinatorConformanceProbe
    {
        public TimeSpan ConvergenceTimeout => TimeSpan.FromMilliseconds(500);
        public TimeSpan StabilityWindow => TimeSpan.FromMilliseconds(100);
        public ValueTask ResetAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

        public ValueTask<IWorkloadCoordinatorConformanceWorker> OpenWorkerAsync(CancellationToken ct = default) =>
            ValueTask.FromResult<IWorkloadCoordinatorConformanceWorker>(
                new CoordinatorWorker(new InertCoordinator()));
    }

    enum ReconciliationFailure
    {
        DropRetained,
        ReacquireRevoked
    }

    sealed class ReconciliationFailureProbe(ReconciliationFailure failure)
        : IWorkloadCoordinatorConformanceProbe
    {
        readonly ConcurrentDictionary<WorkloadIdentity, object> _owners = new();
        readonly TaskCompletionSource _retainedStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int _phase;
        int _workers;

        public TimeSpan ConvergenceTimeout => TimeSpan.FromMilliseconds(500);
        public TimeSpan StabilityWindow => TimeSpan.FromMilliseconds(100);

        public ValueTask ResetAsync(CancellationToken ct = default)
        {
            _owners.Clear();
            _workers = 0;
            _phase++;
            return ValueTask.CompletedTask;
        }

        public ValueTask<IWorkloadCoordinatorConformanceWorker> OpenWorkerAsync(CancellationToken ct = default)
        {
            var worker = Interlocked.Increment(ref _workers);
            IWorkloadCoordinator coordinator = _phase == 1
                ? new SharedCoordinator(_owners, false)
                : worker != 1
                    ? new InertCoordinator()
                    : failure == ReconciliationFailure.DropRetained
                        ? new DropsRetainedCoordinator(_retainedStarted.Task)
                        : new ReacquiresRevokedCoordinator();
            return ValueTask.FromResult<IWorkloadCoordinatorConformanceWorker>(new CoordinatorWorker(coordinator));
        }

        internal void ObservePass()
        {
            if (_phase == 2)
                _retainedStarted.TrySetResult();
        }
    }

    sealed class IgnoringCancellationProbe(bool duplicateOwners = false) : IWorkloadCoordinatorConformanceProbe
    {
        int _workers;
        public TimeSpan ConvergenceTimeout => TimeSpan.FromMilliseconds(500);
        public TimeSpan StabilityWindow => TimeSpan.FromMilliseconds(100);

        public ValueTask ResetAsync(CancellationToken ct = default)
        {
            _workers = 0;
            return ValueTask.CompletedTask;
        }

        public ValueTask<IWorkloadCoordinatorConformanceWorker> OpenWorkerAsync(CancellationToken ct = default)
        {
            if (!duplicateOwners && Interlocked.Increment(ref _workers) != 1)
            {
                return ValueTask.FromResult<IWorkloadCoordinatorConformanceWorker>(
                    new CoordinatorWorker(new InertCoordinator()));
            }

            var coordinator = new IgnoringCancellationCoordinator();
            return ValueTask.FromResult<IWorkloadCoordinatorConformanceWorker>(
                new CoordinatorWorker(coordinator, coordinator.DisposeAsync));
        }
    }

    sealed class FirstOwnerCoordinator : IWorkloadCoordinator
    {
        public async Task RunAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<WorkloadIdentity, CancellationToken, Task> run,
            CancellationToken ct = default
        )
        {
            var identity = Assert.Single(workloads());
            using var ownership = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var owned = run(identity, ownership.Token);

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            finally
            {
                await ownership.CancelAsync();
                await owned;
            }
        }
    }

    sealed class InertCoordinator : IWorkloadCoordinator
    {
        public Task RunAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<WorkloadIdentity, CancellationToken, Task> run,
            CancellationToken ct = default
        ) =>
            Task.Delay(Timeout.InfiniteTimeSpan, ct);
    }

    sealed class DropsRetainedCoordinator(Task started) : IWorkloadCoordinator
    {
        public async Task RunAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<WorkloadIdentity, CancellationToken, Task> run,
            CancellationToken ct = default
        )
        {
            var identity = Assert.Single(workloads());
            using var ownership = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var owned = run(identity, ownership.Token);
            await started.WaitAsync(ct);
            await ownership.CancelAsync();
            await owned;
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
    }

    sealed class ReacquiresRevokedCoordinator : IWorkloadCoordinator
    {
        public async Task RunAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<WorkloadIdentity, CancellationToken, Task> run,
            CancellationToken ct = default
        )
        {
            var first = Assert.Single(workloads());
            var owned = new List<(CancellationTokenSource Cancellation, Task Run)>();

            try
            {
                Start(first);
                WorkloadIdentity second;

                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var current = workloads();

                    if (current.Count == 1 && !current.Contains(first))
                    {
                        second = Assert.Single(current);
                        break;
                    }


                    await Task.Delay(TimeSpan.FromMilliseconds(5), ct);
                }


                await StopAsync(owned[0]);
                Start(second);
                // Reacquire synchronously after replacement starts, so scheduler contention cannot move
                // the injected violation beyond the conformance suite's finite stability window.
                Start(first);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            finally
            {
                foreach (var workload in owned.ToArray())
                    await StopAsync(workload);
            }


            void Start(WorkloadIdentity identity)
            {
                var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
                owned.Add((cancellation, run(identity, cancellation.Token)));
            }

            static async Task StopAsync((CancellationTokenSource Cancellation, Task Run) workload)
            {
                if (workload.Cancellation.IsCancellationRequested)
                    return;

                await workload.Cancellation.CancelAsync();

                try
                {
                    await workload.Run;
                }
                catch (OperationCanceledException) when (workload.Cancellation.IsCancellationRequested)
                {
                }
                finally
                {
                    workload.Cancellation.Dispose();
                }
            }
        }
    }

    sealed class IgnoringCancellationCoordinator : IWorkloadCoordinator, IAsyncDisposable
    {
        readonly TaskCompletionSource _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        readonly CancellationTokenSource _lifetime = new();
        Task? _callback;

        public async ValueTask DisposeAsync()
        {
            await _lifetime.CancelAsync();

            if (_callback is not null)
            {
                try
                {
                    await _callback;
                }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
                {
                }
            }


            _completion.TrySetCanceled(_lifetime.Token);
            _lifetime.Dispose();
        }

        public Task RunAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<WorkloadIdentity, CancellationToken, Task> run,
            CancellationToken ct = default
        )
        {
            _callback = run(Assert.Single(workloads()), _lifetime.Token);
            return _completion.Task;
        }
    }

    sealed class KeyPartitions(IWorkloadCoordinator fixture) : IWorkloadCoordinator, IWorkloadPartitionCoordinator
    {
        public TimeSpan ReconciliationInterval => TimeSpan.FromMilliseconds(5);

        public Task RunAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<WorkloadIdentity, CancellationToken, Task> run,
            CancellationToken ct = default
        ) => fixture.RunAsync(workloads, run, ct);

        public Task RunPartitionsAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<Func<WorkloadPartition>, WorkloadOwnership, Task> run,
            CancellationToken ct = default
        ) => fixture.RunAsync(workloads, (key, ownership) =>
        {
            var partition = new WorkloadPartition([key], candidate => candidate == key);
            return run(() => partition, new WorkloadOwnership(ownership));
        }, ct);
    }

    sealed class CoordinatorWorker(
        IWorkloadCoordinator coordinator,
        Func<ValueTask>? dispose = null) : IWorkloadCoordinatorConformanceWorker
    {
        public IWorkloadCoordinator Coordinator { get; } = new KeyPartitions(coordinator);

        public ValueTask DisposeAsync() => dispose?.Invoke() ?? ValueTask.CompletedTask;
    }
}
