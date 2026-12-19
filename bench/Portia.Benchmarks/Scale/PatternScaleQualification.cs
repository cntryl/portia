namespace Cntryl.Portia;

/// <summary>Fail-closed checks shared by the scale command and its focused tests.</summary>
static class PatternScaleQualification
{
    /// <summary>Rejects an incomplete probe phase.</summary>
    internal static void RequireAllProbesHandled(string phase, int expected, IReadOnlyDictionary<string, int> failures)
    {
        var failed = failures.Values.Sum();

        if (expected <= 0 || failed != 0)
        {
            var details = string.Join(", ", failures.Select(pair => $"{pair.Key}={pair.Value}"));
            throw new InvalidOperationException($"Scale qualification phase '{phase}' handled {expected - failed}/{expected} probes ({details}).");
        }
    }

    /// <summary>Rejects recovery that did not restore every workload.</summary>
    internal static void RequireRecovery(bool recovered, long ready, long expected)
    {
        if (!recovered || ready != expected)
            throw new InvalidOperationException($"Scale qualification recovery reached {ready}/{expected} ready workloads.");
    }

    internal static void RequireMemoryHeadroom(IEnumerable<(long PeakBytes, bool LimitsVerified)> readings, int expectedWorkers)
    {
        var workers = readings.ToArray();
        const long limit = 512L * 1_048_576;

        if (workers.Length != expectedWorkers || workers.Any(worker =>
                !worker.LimitsVerified || worker.PeakBytes <= 0 || worker.PeakBytes > limit * 9 / 10))
        {
            var details = string.Join(", ", workers.Select((worker, index) =>
                $"worker {index} peak={worker.PeakBytes} bytes limitsVerified={worker.LimitsVerified}"));
            throw new InvalidOperationException($"Each of {expectedWorkers} workers needs verified 0.5 CPU, 512 MiB and no swap " +
                                                $"with at least 10% memory headroom ({details}).");
        }
    }
}
