using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cntryl.Portia.Compiler.Benchmarks;

sealed record WorkerReport(
    string Format,
    string Case,
    string Size,
    int Warmup,
    string WarmupSize,
    int ProcessId,
    string FixtureHash,
    string HarnessHash,
    string Runtime,
    string Roslyn,
    string OS,
    string Architecture,
    Dictionary<string, string> Assemblies,
    Sample[] Samples,
    double LifetimeCpuMilliseconds = 0);

sealed record WorkerResult(
    int Pair,
    string Side,
    string Assembly,
    double ProcessMilliseconds,
    WorkerReport? Report,
    string? Error,
    HostRun? Host = null,
    double? FirstRequestMilliseconds = null);

sealed record Comparison(
    string Case,
    string Metric,
    double Delta,
    double Lower,
    double Upper,
    double Allowance,
    string Result);

static partial class Campaign
{
    public const string Format = "portia-compiler-benchmarks-5";
    public static readonly JsonSerializerOptions Json = new()
    {
        // Missing host telemetry is represented by non-finite counters and must survive in rejected reports.
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };
    static readonly JsonSerializerOptions PrettyJson = new(Json) { WriteIndented = true };

    public static async Task<WorkerReport> WorkerAsync(
        CaseSpec spec,
        string size,
        int samples,
        int warmup,
        CancellationToken ct,
        Action<Sample>? completed = null,
        bool completionAck = false
    )
    {
        CompilerHost.VerifyInventory();

        for (var i = 0; i < warmup; i++)
            _ = await BenchmarkCase.MeasureAsync(spec, size, -1, ct: ct).ConfigureAwait(false);

        var rows = new List<Sample>();

        for (var i = 0; i < samples; i++)
        {
            ct.ThrowIfCancellationRequested();
            var row = await BenchmarkCase.MeasureAsync(spec, size, i,
                () =>
                {
                    Console.WriteLine(JsonSerializer.Serialize(new { RequestCompleted = i }, Json));

                    if (completionAck && Console.ReadLine() != "continue:" + i.ToString(System.Globalization.CultureInfo.InvariantCulture))
                        throw new InvalidOperationException("Controller did not acknowledge the request boundary.");
                }, ct).ConfigureAwait(false);
            rows.Add(row);
            completed?.Invoke(row);
        }


        var identity = Identity();
        using var process = Process.GetCurrentProcess();
        return new WorkerReport(Format, spec.Id, size, warmup, warmup == 0 ? "none" : size, Environment.ProcessId,
            FixtureHash(spec, size), identity.HarnessHash, identity.Runtime, identity.Roslyn, identity.OS,
            identity.Architecture, identity.Assemblies, rows.ToArray(), process.TotalProcessorTime.TotalMilliseconds);
    }

    public static string FixtureHash(CaseSpec spec, string size) => spec.Kind == "accounts" ? AccountsFixture.Load(spec.Component).Identity :
        spec.Kind == "applications" ? ApplicationFixture.Create(size).Identity :
        spec.Kind == "analyzers" && spec.Operation.StartsWith("command-boundaries", StringComparison.Ordinal) ?
            BenchmarkCase.CommandBoundaryInputHash(spec, size) :
        spec.Kind == "analyzers" && spec.Operation is "active" or "irrelevant" ? BenchmarkCase.AnalyzerInputHash(size, spec.Operation == "active") :
        CompilerHost.Hash(string.Join("\n", (spec.Operation is "ownership-wide" or "ownership-hot"
                ? BenchmarkCase.OwnershipInput(spec, size) : CompilerFixture.Create(size).Compilation).SyntaxTrees
            .Select(tree => tree.FilePath + "|" + tree.GetText())));

    public static ToolingIdentity Identity()
    {
        var assemblies = CompilerHost.Generators.Concat(CompilerHost.Analyzers).Concat(CompilerHost.CodeFixes)
            .Select(type => type.Assembly).Append(typeof(Aggregate).Assembly).Append(typeof(PortiaBuilder).Assembly)
            .Append(typeof(Microsoft.CodeAnalysis.Compilation).Assembly).Distinct()
            .ToDictionary(assembly => assembly.GetName().Name!, assembly => CompilerHost.FileHash(assembly.Location),
                StringComparer.Ordinal);
        assemblies.Add("System.Text.Json.SourceGeneration", CompilerHost.FileHash(CompilerHost.JsonGeneratorPath));
        assemblies.Add("harness-il", CompilerHost.Hash(string.Join("\n", typeof(Campaign).Assembly.GetTypes()
            .OrderBy(type => type.FullName, StringComparer.Ordinal).SelectMany(type => type
                .GetMethods(BindingFlags.Public
                            | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance |
                            BindingFlags.DeclaredOnly)
                .Cast<MethodBase>().Concat(type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic |
                                                                BindingFlags.Static | BindingFlags.Instance))
                .OrderBy(method => method.MetadataToken).Select(method => type.FullName + "|" + method + "|"
                                                                          + Convert.ToHexString(method.GetMethodBody()
                                                                              ?.GetILAsByteArray() ?? []))))));
        assemblies.Add("fixture-references", CompilerHost.Hash(string.Join("\n", CompilerHost.References
            .Select(reference => CompilerHost.FileHash(reference.Display!)).Order(StringComparer.Ordinal))));
        return new ToolingIdentity(CompilerHost.FileHash(typeof(Campaign).Assembly.Location),
            RuntimeInformation.FrameworkDescription, typeof(Microsoft.CodeAnalysis.Compilation).Assembly.GetName().Version!.ToString(),
            RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture.ToString(), assemblies);
    }

    public static async Task<WorkerResult> LaunchAsync(
        string assembly,
        CaseSpec spec,
        string size,
        int samples,
        int warmup,
        int pair,
        string side,
        TimeSpan timeout,
        CancellationToken ct,
        Func<string, Task>? progress = null
    )
    {
        var start = new ProcessStartInfo("dotnet")
        { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };

        foreach (var argument in new[]
                 {
                     Path.GetFullPath(assembly), "worker", "--corpus", spec.Kind == "accounts" ? "accounts" : "core", "--case", spec.Id, "--size", size,
                     "--samples", samples.ToString(System.Globalization.CultureInfo.InvariantCulture),
                     "--warmup", warmup.ToString(System.Globalization.CultureInfo.InvariantCulture), "--completion-ack", "true"
                 })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = start };
        using var monitor = new HostMonitor(process);
        var watch = Stopwatch.StartNew();

        if (!process.Start())
            throw new InvalidOperationException("Could not launch worker.");

        double? firstRequest = null;
        var stdout = ReadWorkerAsync(process.StandardOutput, samples, progress, async index =>
        {
            firstRequest ??= watch.Elapsed.TotalMilliseconds;
            await process.StandardInput.WriteLineAsync("continue:" + index.ToString(System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        });
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);

        try
        {
            var exited = process.WaitForExitAsync(deadline.Token);

            while (!exited.IsCompleted)
            {
                _ = await Task.WhenAny(exited, Task.Delay(1000, CancellationToken.None)).ConfigureAwait(false);
                deadline.Token.ThrowIfCancellationRequested();

                if (stdout.IsFaulted)
                    _ = await stdout.ConfigureAwait(false);

                if (!exited.IsCompleted && !monitor.Observe())
                {
                    process.Kill(entireProcessTree: true);
                    break;
                }
            }

            await exited.ConfigureAwait(false);
            var output = await stdout.ConfigureAwait(false);
            var error = await stderr.ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                return new WorkerResult(pair, side, assembly, watch.Elapsed.TotalMilliseconds, null,
                    "exit=" + process.ExitCode + "; " + error + output, monitor.Complete());
            }

            var report = JsonSerializer.Deserialize<WorkerReport>(output, Json) ??
                         throw new InvalidOperationException("Empty worker report.");

            if (report.Format != Format || report.Case != spec.Id || report.Size != size || report.Samples.Length != samples
                || !double.IsFinite(report.LifetimeCpuMilliseconds) || report.LifetimeCpuMilliseconds <= 0)
            {
                throw new InvalidOperationException("Worker did not report the requested case and sample count.");
            }

            var host = monitor.Complete(report.LifetimeCpuMilliseconds);
            return new WorkerResult(pair, side, assembly, watch.Elapsed.TotalMilliseconds, report,
                host.Accepted ? null : "host rejected: " + string.Join("; ", host.Reasons), host, firstRequest);
        }
        catch (Exception error) when (error is OperationCanceledException or JsonException or InvalidOperationException or IOException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);

            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);

            try
            { _ = await stdout.ConfigureAwait(false); }
            catch (Exception readError) when (readError is JsonException or InvalidOperationException or IOException)
            { /* Completed progress records have already been flushed to the raw log. */ }

            _ = await stderr.ConfigureAwait(false);
            var host = monitor.Complete();
            var failure = error is OperationCanceledException
                ? ct.IsCancellationRequested ? "campaign canceled" : "worker timed out"
                : error.Message;

            if (!host.Accepted && error is not OperationCanceledException)
                failure += " (host rejected: " + string.Join("; ", host.Reasons) + ")";

            return new WorkerResult(pair, side, assembly, watch.Elapsed.TotalMilliseconds, null, failure, host);
        }
    }

    public static async Task<int> RunAsync(
        string baseline,
        string candidate,
        CaseSpec[] cases,
        string size,
        string directory,
        int pairs,
        int samples,
        int warmup,
        int seconds,
        CancellationToken ct,
        bool calibration = false,
        bool firstLoad = false
    )
    {
        if (firstLoad && (samples != 1 || warmup != 0))
            throw new InvalidOperationException("First-load collection requires one sample and no warmup per process.");


        if (calibration && CompilerHost.FileHash(baseline) != CompilerHost.FileHash(candidate))
            throw new InvalidOperationException("A/A calibration requires the same immutable executable.");

        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "run-" + Guid.NewGuid().ToString("N"));
        await using var stream = new FileStream(path + ".jsonl", FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        await using var writer = new StreamWriter(stream) { AutoFlush = true };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        var results = new List<WorkerResult>();
        var preflight = await HostMonitor.IdleAsync(10, deadline.Token).ConfigureAwait(false);
        await writer.WriteLineAsync(JsonSerializer.Serialize(new { Preflight = preflight }, Json)).ConfigureAwait(false);
        var complete = preflight.Accepted;

        if (!complete)
            Console.Error.WriteLine("Host preflight rejected: " + string.Join("; ", preflight.Reasons));

        foreach (var spec in cases)
        {
            if (!complete)
                break;

            for (var pair = 0; pair < pairs; pair++)
            {
                foreach (var side in pair % 2 == 0
                             ? new[] { "baseline", "candidate" }
                             : new[] { "candidate", "baseline" })
                {
                    if (deadline.IsCancellationRequested)
                    {
                        complete = false;
                        break;
                    }

                    var idle = await HostMonitor.IdleAsync(1, deadline.Token).ConfigureAwait(false);
                    await writer.WriteLineAsync(JsonSerializer.Serialize(new { pair, side, Idle = idle }, Json)).ConfigureAwait(false);

                    if (!idle.Accepted)
                    { complete = false; break; }

                    var result = await LaunchAsync(side == "baseline" ? baseline : candidate, spec, size, samples,
                        warmup, pair, side, TimeSpan.FromSeconds(seconds), deadline.Token, async line =>
                        {
                            await writer
                                .WriteLineAsync(
                                    JsonSerializer.Serialize(new { pair, side, sample = JsonElement.Parse(line) },
                                        Json)).ConfigureAwait(false);
                            await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                            stream.Flush(flushToDisk: true);
                        }).ConfigureAwait(false);
                    results.Add(result);
                    await writer.WriteLineAsync(JsonSerializer.Serialize(result, Json)).ConfigureAwait(false);
                    Console.Error.WriteLine(
                        $"{spec.Id} pair {pair + 1}/{pairs} {side}: {(result.Error is null ? "verified" : result.Error)}");

                    if (result.Error is not null)
                    {
                        complete = false;
                        break;
                    }
                }

                if (!complete)
                    break;
            }

            if (!complete)
                break;
        }

        Comparison[] comparisons = [];
        string? comparisonError = null;

        if (complete)
        {
            try
            {
                comparisons = Compare(results, calibration);

                if (firstLoad)
                {
                    var first = CompareFirstRequests(results);
                    comparisons = [.. comparisons, .. first];
                }
            }
            catch (InvalidOperationException error)
            {
                complete = false;
                comparisonError = error.Message;
            }
        }


        var calibrated = calibration && complete && pairs >= 10 && samples * pairs >= 100 && CalibrationAccepted(comparisons);
        var report = new
        {
            format = Format,
            mode = firstLoad ? "first-load" : calibration ? "calibration" : "comparison",
            status = !complete ? "incomplete" : calibration ? (calibrated ? "calibrated" : "calibration-inconclusive") : "diagnostic-comparison",
            hostPolicy = HostMonitor.Policy,
            preflight,
            hostAccepted = complete && results.All(result => result.Host is { Accepted: true }),
            qualification = "pending controlled-host acceptance, A/A calibration, and complete design coverage",
            baseline = Path.GetFullPath(baseline),
            candidate = Path.GetFullPath(candidate),
            pairs,
            samples,
            warmup,
            size,
            comparisons,
            analyzerTargetRatios = complete && size == "standard" && !calibration && !firstLoad
                ? CompareAnalyzerTargets(results) : [],
            comparisonError,
            observations = results.Where(result => result.Report is not null)
                .GroupBy(result => (result.Report!.Case, result.Side))
                .Select(group => new
                {
                    group.Key.Case,
                    group.Key.Side,
                    processes = group.Count(),
                    operations = group.Sum(result => result.Report!.Samples.Length),
                    medianMilliseconds =
                        Quantile(group.SelectMany(result => result.Report!.Samples.Select(row => row.Milliseconds)),
                            .5),
                    p95Milliseconds =
                        Quantile(group.SelectMany(result => result.Report!.Samples.Select(row => row.Milliseconds)),
                            .95),
                    p95IsDiagnosticOnly = P95IsDiagnosticOnly(group.Key.Case, complete, comparisons)
                }).ToArray(),
            raw = Path.GetFileName(path + ".jsonl")
        };
        await File.WriteAllTextAsync(path + ".summary.json", JsonSerializer.Serialize(report, PrettyJson),
            CancellationToken.None).ConfigureAwait(false);
        Console.WriteLine(path + ".summary.json");
        return !complete ? 1 : calibration && !calibrated ? 2 : 0;
    }

    internal static async Task<string> ReadWorkerAsync(TextReader reader, int samples, Func<string, Task>? progress, Func<int, Task> requestCompleted)
    {
        var report = "";
        var requests = 0;

        while (await reader.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
        {
            if (line.StartsWith("{\"RequestCompleted\":", StringComparison.Ordinal))
            {
                using var marker = JsonDocument.Parse(line);

                if (requests >= samples || marker.RootElement.GetProperty("RequestCompleted").GetInt32() != requests)
                    throw new InvalidOperationException("Worker reported an out-of-order request boundary.");

                await requestCompleted(requests++).ConfigureAwait(false);

                if (progress is not null)
                    await progress(line).ConfigureAwait(false);
            }
            else if (line.StartsWith("{\"Sample\":", StringComparison.Ordinal))
            {
                if (progress is not null)
                    await progress(line).ConfigureAwait(false);
            }
            else
            {
                report = line;
            }
        }



        if (requests != samples)
            throw new InvalidOperationException("Worker did not report every request boundary.");

        return report;
    }

    public static bool CalibrationAccepted(IEnumerable<Comparison> comparisons)
    {
        var rows = comparisons.ToArray();
        return rows.Length > 0 && rows.All(row => row.Result == "within-margin"
            && row.Lower >= -row.Allowance && row.Upper <= row.Allowance);
    }

    public static Comparison[] Compare(IReadOnlyList<WorkerResult> results, bool calibration = false)
    {
        var comparisons = new List<Comparison>();

        foreach (var group in results.GroupBy(result =>
                     result.Report?.Case ?? throw new InvalidOperationException("Cannot compare failed workers.")))
        {
            ValidateManifests(group, calibration);
            var blocks = group.GroupBy(result => result.Pair).Select(pair =>
            {
                var baseline = pair.Single(item => item.Side == "baseline").Report!;
                var candidate = pair.Single(item => item.Side == "candidate").Report!;

                foreach (var report in new[] { baseline, candidate })
                {
                    if (report.Samples.Where((row, index) =>
                            row.Index != index || row.Case != report.Case || row.Size != report.Size
                            || row.AllocatedBytes < 0 || !double.IsFinite(row.Milliseconds) || row.Milliseconds < 0
                            || !double.IsFinite(row.CpuMilliseconds) || row.CpuMilliseconds < 0
                            || !double.IsFinite(row.PreparationMilliseconds) || row.PreparationMilliseconds < 0
                            || !double.IsFinite(row.VerificationMilliseconds) || row.VerificationMilliseconds < 0
                            || row.Gen0 < 0 || row.Gen1 < 0 || row.Gen2 < 0)
                        .Any())
                    {
                        throw new InvalidOperationException(
                            "Worker report contains missing, invalid or misidentified samples.");
                    }
                }

                if (baseline.Format != candidate.Format || baseline.Format != Format ||
                    baseline.FixtureHash != candidate.FixtureHash || baseline.HarnessHash != candidate.HarnessHash
                    || baseline.Warmup != candidate.Warmup || baseline.WarmupSize != candidate.WarmupSize
                    || baseline.Runtime != candidate.Runtime || baseline.Roslyn != candidate.Roslyn ||
                    baseline.OS != candidate.OS
                    || baseline.Architecture != candidate.Architecture || baseline.Size != candidate.Size
                    || baseline.Samples.Length != candidate.Samples.Length || baseline.Samples.Length == 0
                    || baseline.Assemblies["harness-il"] != candidate.Assemblies["harness-il"]
                    || baseline.Assemblies["fixture-references"] != candidate.Assemblies["fixture-references"]
                    || baseline.Assemblies["System.Text.Json.SourceGeneration"] !=
                    candidate.Assemblies["System.Text.Json.SourceGeneration"])
                {
                    throw new InvalidOperationException(
                        "Baseline and candidate have incompatible workload or host manifests.");
                }

                if (!baseline.Samples.Select(row => row.Evidence.OutputHash)
                    .SequenceEqual(candidate.Samples.Select(row => row.Evidence.OutputHash)))
                {
                    throw new InvalidOperationException("Baseline/candidate outputs differ at a requested sample index.");
                }

                return (Baseline: baseline, Candidate: candidate);
            }).ToArray();
            comparisons.Add(CompareMetric(group.Key, "median-ms", blocks.Select(block =>
                    (Quantile(block.Baseline.Samples.Select(row => row.Milliseconds), .5),
                        Quantile(block.Candidate.Samples.Select(row => row.Milliseconds), .5))).ToArray(),
                1));
            comparisons.Add(CompareP95(group.Key, blocks.Select(block =>
                (block.Baseline.Samples.Select(row => row.Milliseconds).ToArray(),
                 block.Candidate.Samples.Select(row => row.Milliseconds).ToArray())).ToArray()));
            comparisons.Add(CompareMetric(group.Key, "allocated-bytes", blocks.Select(block =>
                    (Quantile(block.Baseline.Samples.Select(row => (double)row.AllocatedBytes), .5),
                        Quantile(block.Candidate.Samples.Select(row => (double)row.AllocatedBytes), .5))).ToArray(),
                65536));
            comparisons.Add(CompareMetric(group.Key, "cpu-ms", blocks.Select(block =>
                (Quantile(block.Baseline.Samples.Select(row => row.CpuMilliseconds), .5),
                 Quantile(block.Candidate.Samples.Select(row => row.CpuMilliseconds), .5))).ToArray(), 1));
        }


        return comparisons.ToArray();
    }

    public static Comparison CompareMetric(
        string scenario,
        string metric,
        (double Baseline, double Candidate)[] pairs,
        double absolute
    )
    {
        if (pairs.Length == 0 || pairs.Any(pair => !double.IsFinite(pair.Baseline) || !double.IsFinite(pair.Candidate)))
            throw new InvalidOperationException("Comparison requires finite complete pairs.");

        var deltas = pairs.Select(pair => pair.Candidate - pair.Baseline).ToArray();
        var random = new Random(175);
        var bootstrap = new double[2000];

        for (var i = 0; i < bootstrap.Length; i++)
        {
            bootstrap[i] = Quantile(Enumerable.Range(0, pairs.Length).Select(_ => deltas[random.Next(deltas.Length)]),
                .5);
        }

        var lower = Quantile(bootstrap, .025);
        var upper = Quantile(bootstrap, .975);
        var allowance = Math.Max(Quantile(pairs.Select(pair => pair.Baseline), .5) * .05, absolute);
        var decision = pairs.Length < 5 ? "insufficient-pairs" :
            upper <= allowance ? "within-margin" :
            lower > allowance ? "regression" : "inconclusive";
        return new Comparison(scenario, metric, Quantile(deltas, .5), lower, upper, allowance, decision);
    }

    public static double Quantile(IEnumerable<double> source, double fraction)
    {
        var values = source.Order().ToArray();

        if (values.Length == 0)
            throw new InvalidOperationException("No observations.");

        return values[Math.Clamp((int)Math.Ceiling(fraction * values.Length) - 1, 0, values.Length - 1)];
    }
}
