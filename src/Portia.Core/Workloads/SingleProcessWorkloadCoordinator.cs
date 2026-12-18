using System.Runtime.ExceptionServices;

namespace Cntryl.Portia;

/// <summary>
///     Owns every declared workload unconditionally, without leases or competition. This is the
///     default coordinator for a host that runs one worker replica: it lets projectors and reactors
///     registered with <c>AddProjector</c>/<c>AddReactor</c> run with no coordination infrastructure
///     at all.
///     It is safe only while exactly one replica is running. A deployment that scales workers beyond
///     one replica must register a distributed <see cref="IWorkloadCoordinator" /> — Fitz supplies one
///     through <c>AddFitz</c> — because this implementation cannot detect a second owner of the
///     same workload.
/// </summary>
public sealed class SingleProcessWorkloadCoordinator : IWorkloadCoordinator
{
    readonly TimeProvider _clock;
    readonly TimeSpan _reconcileInterval;
    readonly TimeSpan _stopTimeout;
    readonly int _maximumConcurrentStarts;

    internal int MaximumConcurrentStarts => _maximumConcurrentStarts;

    /// <summary>Creates a coordinator that reconciles the declared workloads on an interval.</summary>
    /// <param name="reconcileInterval">
    ///     How long to wait between snapshots of the declared
    ///     workloads; defaults to one second. Per-tenant workloads appearing after start are picked up
    ///     on the next reconcile.
    /// </param>
    /// <param name="timeProvider">
    ///     The clock used for the reconcile delay, or
    ///     <see langword="null" /> for the system clock.
    /// </param>
    /// <param name="maximumConcurrentStarts">
    ///     Maximum number of workload callbacks allowed to perform synchronous startup at once;
    ///     defaults to processor count, capped at eight.
    /// </param>
    public SingleProcessWorkloadCoordinator(
        TimeSpan? reconcileInterval = null,
        TimeProvider? timeProvider = null,
        int? maximumConcurrentStarts = null
    )
    {
        _reconcileInterval = reconcileInterval ?? TimeSpan.FromSeconds(1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_reconcileInterval, TimeSpan.Zero,
            nameof(reconcileInterval));
        _clock = timeProvider ?? TimeProvider.System;
        _stopTimeout = TimeSpan.FromSeconds(30);
        _maximumConcurrentStarts = maximumConcurrentStarts ?? Math.Min(Environment.ProcessorCount, 8);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_maximumConcurrentStarts, 0,
            nameof(maximumConcurrentStarts));
    }

    /// <inheritdoc />
    public async Task RunAsync(
        Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
        Func<WorkloadIdentity, CancellationToken, Task> run,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(workloads);
        ArgumentNullException.ThrowIfNull(run);

        var owned = new Dictionary<WorkloadIdentity, OwnedWorkload>();
        IReadOnlyCollection<WorkloadIdentity>? previousSnapshot = null;
        HashSet<WorkloadIdentity> current = [];
        // Keep the gate alive for callbacks that can outlast the bounded cleanup timeout.
        var startGate = new SemaphoreSlim(_maximumConcurrentStarts, _maximumConcurrentStarts);

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                var declared = workloads()
                               ?? throw new InvalidOperationException("The workload snapshot cannot be null.");

                if (!ReferenceEquals(declared, previousSnapshot))
                {
                    current = [.. declared];
                    previousSnapshot = declared;
                }

                // Cancel the entire release set before awaiting cleanup. One callback may need
                // a sibling's cancellation signal to finish releasing their shared resources.
                await ReleaseAsync(owned, [
                    .. owned.Keys.Where(identity =>
                        !current.Contains(identity) || owned[identity].Run.IsCompleted)
                ]).ConfigureAwait(false);

                var starting = new List<Task>();

                foreach (var identity in current)
                {
                    if (owned.ContainsKey(identity))
                    {
                        continue;
                    }

                    var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);

                    try
                    {
                        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        var execution = Task.Run(async () =>
                        {
                            started.TrySetResult();

                            await startGate.WaitAsync(cancellation.Token).ConfigureAwait(false);

                            Task workload;

                            try
                            {
                                workload = run(identity, cancellation.Token);
                            }
                            finally
                            {
                                _ = startGate.Release();
                            }

                            await workload.ConfigureAwait(false);
                        }, CancellationToken.None);
                        owned[identity] = new OwnedWorkload(identity, cancellation, execution);
                        starting.Add(started.Task);
                    }
                    catch
                    {
                        cancellation.Dispose();
                        throw;
                    }
                }

                await Task.WhenAll(starting).ConfigureAwait(false);
                await Task.Delay(_reconcileInterval, _clock, ct).ConfigureAwait(false);
            }
        }
        catch (Exception failure)
        {
            // Every remaining workload is cancelled and awaited, whatever ended coordination.
            List<Exception> faults = [];

            try
            {
                await ReleaseAsync(owned, [.. owned.Keys]).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                faults.Add(ex);
            }

            if (faults.Count == 0)
                throw;

            faults.Insert(0, failure);
            throw new AggregateException(faults);
        }
    }

    async Task ReleaseAsync(Dictionary<WorkloadIdentity, OwnedWorkload> owned, WorkloadIdentity[] identities)
    {
        if (identities.Length == 0)
            return;
        // A run that ended before its token was cancelled was not stopped by this coordinator, so
        // any cancellation it ended with is its own failure, not a requested stop.
        var releasing = identities.Select(identity => owned[identity]).Select(workload =>
            (Workload: workload,
                StopRequested: !workload.Run.IsCompleted || workload.Cancellation.IsCancellationRequested)).ToArray();

        foreach (var identity in identities)
            _ = owned.Remove(identity);

        var stops = releasing.Select(item => Task.Run(() => StopAsync(item.Workload, item.StopRequested)))
            .ToArray();
        Exception[][] results;

        try
        {
            results = await Task.WhenAll(stops).WaitAsync(_stopTimeout, _clock).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            foreach (var stop in stops)
                _ = ObserveLateAsync(stop);

            throw new WorkloadTerminationTimeoutException(
                [.. releasing.Select(item => item.Workload.Identity)], _stopTimeout);
        }

        List<Exception> faults = [];

        foreach (var errors in results)
        {
            faults.AddRange(errors);
        }


        if (faults.Count == 1)
            ExceptionDispatchInfo.Capture(faults[0]).Throw();

        if (faults.Count > 1)
            throw new AggregateException(faults);
    }

    static async Task<Exception[]> StopAsync(OwnedWorkload workload, bool stopRequested)
    {
        List<Exception> faults = [];

        try
        {
            await workload.Cancellation.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            faults.Add(error);
        }

        try
        {
            await workload.Run.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopRequested)
        {
        }
        catch (Exception error)
        {
            faults.Add(error);
        }
        finally
        {
            workload.Cancellation.Dispose();
        }

        return [.. faults];
    }

    static async Task ObserveLateAsync(Task<Exception[]> stop)
    {
        try
        {
            var errors = await stop.ConfigureAwait(false);

            foreach (var error in errors)
            {
                PortiaTelemetry.RecordRunnerFault(nameof(SingleProcessWorkloadCoordinator),
                    RunnerFaultStage.Cleanup, error);
            }
        }
        catch (Exception error)
        {
            PortiaTelemetry.RecordRunnerFault(nameof(SingleProcessWorkloadCoordinator),
                RunnerFaultStage.Cleanup, error);
        }
    }

    sealed record OwnedWorkload(WorkloadIdentity Identity, CancellationTokenSource Cancellation, Task Run);
}
