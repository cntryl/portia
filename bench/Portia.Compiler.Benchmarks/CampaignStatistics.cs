namespace Cntryl.Portia.Compiler.Benchmarks;

sealed record QuantileRatio(double Baseline, double Candidate, double? Ratio, double? Lower, double? Upper);

sealed record AnalyzerTargetRatio(string Case, string Metric, double Target, QuantileRatio Comparison, bool EnoughSamples);

static partial class Campaign
{
    public static QuantileRatio CompareRatio((double[] Baseline, double[] Candidate)[] pairs, double quantile)
    {
        ValidateProcessPairs(pairs);

        if (!double.IsFinite(quantile) || quantile is <= 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(quantile));

        var baseline = Quantile(pairs.SelectMany(pair => pair.Baseline), quantile);
        var candidate = Quantile(pairs.SelectMany(pair => pair.Candidate), quantile);
        var ratio = candidate / baseline;

        if (!double.IsFinite(ratio))
            return new QuantileRatio(baseline, candidate, null, null, null);

        var distribution = ResamplePairs(pairs, selected => Quantile(selected.SelectMany(pair => pair.Candidate), quantile)
            / Quantile(selected.SelectMany(pair => pair.Baseline), quantile));

        return distribution.All(double.IsFinite)
            ? new QuantileRatio(baseline, candidate, ratio, Quantile(distribution, .025), Quantile(distribution, .975))
            : new QuantileRatio(baseline, candidate, ratio, null, null);
    }

    public static AnalyzerTargetRatio[] CompareAnalyzerTargets(IEnumerable<WorkerResult> results)
    {
        var comparisons = new List<AnalyzerTargetRatio>();

        foreach (var group in results.GroupBy(result => result.Report!.Case))
        {
            var (metric, quantile, target) = group.Key switch
            {
                "analyzers/ApplicationStructureAnalyzer/ownership-wide" => ("median-cpu-ms", .5, .50),
                "applications/analyzer/helper" => ("p95-ms", .95, .75),
                "applications/all/body" => ("p95-ms", .95, 1.0),
                _ => default
            };

            if (metric is null)
                continue;

            var pairs = group.GroupBy(result => result.Pair).Select(pair =>
                (Baseline: Samples(pair.Single(result => result.Side == "baseline")),
                    Candidate: Samples(pair.Single(result => result.Side == "candidate")))).ToArray();
            var comparison = CompareRatio(pairs, quantile);
            var enough = pairs.Length >= 10 && pairs.All(pair => pair.Baseline.Length >= 20 && pair.Candidate.Length >= 20);
            comparisons.Add(new AnalyzerTargetRatio(group.Key, metric, target, comparison, enough));

            double[] Samples(WorkerResult result) => result.Report!.Samples.Select(row =>
                metric == "median-cpu-ms" ? row.CpuMilliseconds : row.Milliseconds).ToArray();
        }

        return comparisons.ToArray();
    }

    public static Comparison[] CompareFirstRequests(IReadOnlyList<WorkerResult> results)
    {
        return results.GroupBy(result => result.Report?.Case ?? throw new InvalidOperationException("Missing worker report."))
            .SelectMany(group =>
            {
                var pairs = group.GroupBy(result => result.Pair).Select(pair =>
                {
                    var baseline = pair.Single(row => row.Side == "baseline");
                    var candidate = pair.Single(row => row.Side == "candidate");

                    if (baseline.Report!.Warmup != 0 || candidate.Report!.Warmup != 0
                        || baseline.Report.Samples.Length != 1 || candidate.Report.Samples.Length != 1
                        || baseline.FirstRequestMilliseconds is not { } first || candidate.FirstRequestMilliseconds is not { } second
                        || !double.IsFinite(first) || !double.IsFinite(second) || first <= 0 || second <= 0)
                    {
                        throw new InvalidOperationException("First-load report has no valid cold request completion boundary.");
                    }

                    return (first, second);
                }).ToArray();
                var median = CompareMetric(group.Key, "first-request-median-ms", pairs, 10);
                var p95 = CompareP95(group.Key, pairs.Select(pair => (new[] { pair.first }, new[] { pair.second })).ToArray(), 10, 100)
                    with
                { Metric = "first-request-p95-ms" };

                if (pairs.Length < 100)
                    p95 = p95 with { Result = "insufficient-cold-processes" };

                return new[] { median, p95 };
            }).ToArray();
    }

    internal static bool P95IsDiagnosticOnly(string scenario, bool complete, IEnumerable<Comparison> comparisons) =>
        !complete || !comparisons.Any(comparison => comparison.Case == scenario && comparison.Metric == "p95-ms"
            && comparison.Result != "insufficient-processes-or-samples");

    static void ValidateManifests(IEnumerable<WorkerResult> results, bool calibration)
    {
        foreach (var side in results.GroupBy(result => calibration ? "A/A" : result.Side, StringComparer.Ordinal))
        {
            var first = side.First().Report ?? throw new InvalidOperationException("Missing worker report.");

            foreach (var worker in side)
            {
                var report = worker.Report ?? throw new InvalidOperationException("Missing worker report.");

                if (report.Format != first.Format || report.Size != first.Size || report.FixtureHash != first.FixtureHash
                    || report.Warmup != first.Warmup || report.WarmupSize != first.WarmupSize
                    || report.HarnessHash != first.HarnessHash || report.Runtime != first.Runtime || report.OS != first.OS
                    || report.Architecture != first.Architecture || report.Roslyn != first.Roslyn
                    || report.Samples.Length != first.Samples.Length
                    || !report.Assemblies.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                        .SequenceEqual(first.Assemblies.OrderBy(pair => pair.Key, StringComparer.Ordinal)))
                {
                    throw new InvalidOperationException(calibration
                        ? "A/A calibration requires identical worker manifests and compiler tooling."
                        : "Campaign changed its fixture, warmup, host, or revision between process pairs.");
                }
            }
        }
    }

    public static Comparison CompareP95(string scenario, (double[] Baseline, double[] Candidate)[] pairs, double absolute = 1, int minimumProcesses = 10)
    {
        ValidateProcessPairs(pairs);
        var baseline = Quantile(pairs.SelectMany(pair => pair.Baseline), .95);
        var delta = Quantile(pairs.SelectMany(pair => pair.Candidate), .95) - baseline;
        var distribution = ResamplePairs(pairs, selected => Quantile(selected.SelectMany(pair => pair.Candidate), .95)
            - Quantile(selected.SelectMany(pair => pair.Baseline), .95));
        var lower = Quantile(distribution, .025);
        var upper = Quantile(distribution, .975);
        var allowance = Math.Max(baseline * .05, absolute);
        var enough = pairs.Length >= minimumProcesses && pairs.Sum(pair => pair.Baseline.Length) >= 100
            && pairs.Sum(pair => pair.Candidate.Length) >= 100;
        var result = !enough ? "insufficient-processes-or-samples" : upper <= allowance ? "within-margin"
            : lower > allowance ? "regression" : "inconclusive";
        return new Comparison(scenario, "p95-ms", delta, lower, upper, allowance, result);
    }

    static void ValidateProcessPairs((double[] Baseline, double[] Candidate)[] pairs)
    {
        if (pairs.Length == 0 || pairs.Any(pair => pair.Baseline.Length == 0 || pair.Baseline.Length != pair.Candidate.Length
            || pair.Baseline.Concat(pair.Candidate).Any(value => !double.IsFinite(value) || value < 0)))
        {
            throw new InvalidOperationException("Comparison requires finite complete process pairs.");
        }
    }

    static double[] ResamplePairs(
        (double[] Baseline, double[] Candidate)[] pairs,
        Func<(double[] Baseline, double[] Candidate)[], double> measure
    )
    {
        var distribution = new double[2000];
        var random = new Random(175);
        var selected = new (double[] Baseline, double[] Candidate)[pairs.Length];

        for (var i = 0; i < distribution.Length; i++)
        {
            for (var pair = 0; pair < selected.Length; pair++)
                selected[pair] = pairs[random.Next(pairs.Length)];

            distribution[i] = measure(selected);
        }

        return distribution;
    }
}
