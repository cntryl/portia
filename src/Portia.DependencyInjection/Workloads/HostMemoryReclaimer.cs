namespace Cntryl.Portia;

// An induced collection affects the whole process. Hosts share one cooldown and never collect under admission locks.
sealed class HostMemoryReclaimer(TimeProvider clock, Action collect)
{
    static readonly TimeSpan MinimumDelay = TimeSpan.FromSeconds(30);
    static readonly TimeSpan MaximumDelay = TimeSpan.FromMinutes(5);
    static readonly TimeSpan SlowCollection = TimeSpan.FromMilliseconds(250);
    const long UsefulHeadroom = 8L * 1024 * 1024;

    internal static HostMemoryReclaimer Process { get; } = new(TimeProvider.System, static () =>
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true));

    readonly Lock _sync = new();
    bool _running;
    long? _finishedAt;
    TimeSpan _delay = MinimumDelay;

    internal Attempt? TryReclaim(WorkerHostPressureSample before, IWorkerHostPressureSampler sampler, CancellationToken ct)
    {
        if (!before.MemoryLow)
            return null;

        lock (_sync)
        {
            if (_running || _finishedAt is { } last && clock.GetElapsedTime(last) < _delay)
                return null;

            ct.ThrowIfCancellationRequested();
            _running = true;
        }

        var start = clock.GetTimestamp();
        var duration = TimeSpan.Zero;
        var after = before;
        var additionalHeadroom = 0L;
        Exception? failure = null;
        var outcome = "failed";

        try
        {
            collect();
            duration = clock.GetElapsedTime(start);
            ct.ThrowIfCancellationRequested();
            var sampled = sampler.Sample();

            if (before.TrustedMemoryHeadroom && !sampled.TrustedMemoryHeadroom)
                throw new InvalidOperationException("Trusted memory headroom was unavailable after collection.");

            after = sampled.IncludeCpuThrottling(before.CpuThrottled);

            if (before.MemoryLimitBytes == after.MemoryLimitBytes && before.TrustedMemoryHeadroom == after.TrustedMemoryHeadroom)
                additionalHeadroom = after.AvailableMemoryBytes - before.AvailableMemoryBytes;

            outcome = duration > SlowCollection ? "slow" : additionalHeadroom >= UsefulHeadroom ? "useful" : "little_headroom";
        }
        catch (Exception exception) when (!FatalFailure.Contains(exception) &&
            (exception is not OperationCanceledException || !ct.IsCancellationRequested))
        {
            failure = exception;
            duration = clock.GetElapsedTime(start);
        }
        finally
        {
            lock (_sync)
            {
                _running = false;
                _finishedAt = clock.GetTimestamp();
                _delay = outcome == "useful" ? MinimumDelay : TimeSpan.FromTicks(Math.Min(_delay.Ticks * 2, MaximumDelay.Ticks));
            }
        }

        return new Attempt(after, duration, additionalHeadroom, GC.GetTotalMemory(forceFullCollection: false),
            GC.GetGCMemoryInfo().TotalCommittedBytes, outcome, failure);
    }

    internal readonly record struct Attempt(WorkerHostPressureSample After, TimeSpan Duration, long AdditionalHeadroom,
        long ManagedBytes, long ManagedCommittedBytes, string Outcome, Exception? Failure);
}
