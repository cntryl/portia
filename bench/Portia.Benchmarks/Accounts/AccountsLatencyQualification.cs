using System.Text.Json;

namespace Cntryl.Portia;

readonly record struct AccountsLatency(double CommandP95, double VisibilityP99);

static class AccountsLatencyQualification
{
    const int Pairs = 6;
    const double MaximumRatio = 1.10;

    static readonly string[] MatchingFields =
        ["provider", "harnessRevision", "fitzImage", "postgresImage", "settings", "runtime", "architecture", "processors"];

    internal static int Compare(string directory)
    {
        var latency = new (AccountsLatency Baseline, AccountsLatency Candidate)[Pairs];

        for (var index = 0; index < Pairs; index++)
        {
            var pair = index + 1;
            using var baseline = Open(directory, $"pair-{pair}-baseline.json");
            using var candidate = Open(directory, $"pair-{pair}-candidate.json");
            var previous = baseline.RootElement;
            var current = candidate.RootElement;

            foreach (var field in MatchingFields)
            {
                if (!JsonElement.DeepEquals(previous.GetProperty(field), current.GetProperty(field)))
                    throw new InvalidOperationException($"Accounts benchmark pair {pair} has different {field} values.");
            }

            var before = ReadLatency(previous);
            var after = ReadLatency(current);
            latency[index] = (before, after);
            Console.WriteLine(FormattableString.Invariant($"Pair {pair} command p95 {before.CommandP95:F2} → {after.CommandP95:F2} ms, visibility p99 {before.VisibilityP99:F2} → {after.VisibilityP99:F2} ms"));
        }

        RequireWithinBudget(latency);
        return 0;
    }

    internal static void RequireWithinBudget(IReadOnlyList<(AccountsLatency Baseline, AccountsLatency Candidate)> pairs)
    {
        if (pairs.Count != Pairs)
            throw new InvalidOperationException("Accounts latency qualification requires six complete baseline and candidate pairs.");

        RequireMetric(pairs.Select(pair => Ratio(pair.Baseline.CommandP95, pair.Candidate.CommandP95)), "command p95");
        RequireMetric(pairs.Select(pair => Ratio(pair.Baseline.VisibilityP99, pair.Candidate.VisibilityP99)), "visibility p99");
    }

    static double Ratio(double baseline, double candidate)
    {
        if (!double.IsFinite(baseline) || !double.IsFinite(candidate) || baseline <= 0 || candidate <= 0)
            throw new InvalidOperationException("Accounts latency qualification requires positive, finite measurements.");

        return candidate / baseline;
    }

    static void RequireMetric(IEnumerable<double> ratios, string metric)
    {
        var ordered = ratios.Order().ToArray();
        var median = (ordered[Pairs / 2 - 1] + ordered[Pairs / 2]) / 2;
        Console.WriteLine(FormattableString.Invariant($"Median paired {metric} ratio {median:F3}. Budget {MaximumRatio:F2}."));

        if (median > MaximumRatio)
            throw new InvalidOperationException(FormattableString.Invariant($"Accounts {metric} regressed by {median - 1:P1}, exceeding the 10% budget."));
    }

    static JsonDocument Open(string directory, string file)
    {
        using var stream = File.OpenRead(Path.Combine(directory, file));
        var document = JsonDocument.Parse(stream);

        if (document.RootElement.TryGetProperty("complete", out var complete) && complete.ValueKind == JsonValueKind.True)
            return document;

        document.Dispose();
        throw new InvalidOperationException($"Accounts benchmark artifact '{file}' is incomplete.");
    }

    static AccountsLatency ReadLatency(JsonElement run)
    {
        var command = Samples(run, "command-append", "Requests").Select(value => value.GetProperty("Milliseconds").GetDouble());
        var visibility = Samples(run, "mixed", "VisibilityMilliseconds").Select(value => value.GetDouble());
        return new AccountsLatency(Percentile(command, 0.95), Percentile(visibility, 0.99));
    }

    static JsonElement.ArrayEnumerator Samples(JsonElement run, string row, string field) => run.GetProperty("rows").EnumerateArray()
        .Single(value => value.GetProperty("Name").GetString() == row).GetProperty("Observations").GetProperty(field).EnumerateArray();

    static double Percentile(IEnumerable<double> samples, double percentile)
    {
        var values = samples.Order().ToArray();

        if (values.Length == 0)
            throw new InvalidOperationException("An Accounts latency observation has no samples.");

        return values[(int)Math.Ceiling(values.Length * percentile) - 1];
    }
}
