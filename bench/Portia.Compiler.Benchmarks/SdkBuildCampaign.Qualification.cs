using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Cntryl.Portia.Compiler.Benchmarks;

static partial class SdkBuildCampaign
{
    const string QualificationFormat = "portia-sdk-qualification-1";
    const string CaseName = "sdk-build/dense/clean";
    const string AnalyzerPackage = "Cntryl.Portia.Analyzers";
    const string TimedAnalyzer = "analyzers/dotnet/cs/Portia.Generators.dll";

    public static async Task<(int Code, string Path)> QualifyAsync(
        string root,
        string baselinePackages,
        string candidatePackages,
        string version,
        string cgroup,
        string directory,
        int pairs,
        TimeSpan budget,
        CancellationToken ct
    )
    {
        if (!HostMonitor.LinuxArm64Vm)
            throw new InvalidOperationException("SDK qualification requires the linux-arm64-vm host policy on Linux Arm64.");

        cgroup = Path.GetFullPath(cgroup);
        SdkBuildCgroup.ValidateParent(cgroup);

        directory = Path.GetFullPath(directory);
        CheckNewDirectory(directory);
        Directory.CreateDirectory(directory);
        var rawPath = Path.Combine(directory, "sdk-qualification.jsonl");
        await using var raw = new StreamWriter(File.Open(rawPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(budget);
        var token = deadline.Token;
        Comparison? calibration = null;
        QuantileRatio? comparison = null;
        string? failure = null;
        var code = 1;

        try
        {
            var profile = SdkFixtureProfile.Named("dense");
            root = Path.GetFullPath(root);
            baselinePackages = Path.GetFullPath(baselinePackages);
            candidatePackages = Path.GetFullPath(candidatePackages);
            var baseline = await PrepareAsync(root, baselinePackages, version, Path.Combine(directory, "base-a"),
                profile, token).ConfigureAwait(false);
            var repeated = await PrepareAsync(root, baselinePackages, version, Path.Combine(directory, "base-b"),
                profile, token).ConfigureAwait(false);
            var candidate = await PrepareAsync(root, candidatePackages, version, Path.Combine(directory, "change"),
                profile, token).ConfigureAwait(false);
            var sourceHash = SourceHash(baseline.Fixture);
            var analyzerFile = AnalyzerPackage + "." + version + ".nupkg";
            var analyzerIdentity = AnalyzerPackage + "/" + version;
            var analyzers = CompareAnalyzerPackages(Path.Combine(baselinePackages, analyzerFile), Path.Combine(candidatePackages, analyzerFile));
            VerifyRestoredAnalyzer(baseline.Directory, version, analyzers.Baseline);
            VerifyRestoredAnalyzer(repeated.Directory, version, analyzers.Baseline);
            VerifyRestoredAnalyzer(candidate.Directory, version, analyzers.Candidate);

            await WriteAsync(new
            {
                Format = QualificationFormat,
                HostMonitor.Policy,
                Case = CaseName,
                profile,
                pairs,
                BuildSettings,
                Harness = CompilerHost.FileHash(typeof(SdkBuildCampaign).Assembly.Location),
                SourceHash = sourceHash,
                Analyzers = new { analyzers.Baseline, analyzers.Candidate },
                Version = version,
                Baseline = new { baseline.Sdk, baseline.Packages },
                Repeated = new { repeated.Sdk, repeated.Packages },
                Candidate = new { candidate.Sdk, candidate.Packages }
            }).ConfigureAwait(false);

            if (baseline.Sdk != repeated.Sdk || baseline.Sdk != candidate.Sdk
                || !baseline.Packages.SequenceEqual(repeated.Packages)
                || !baseline.Packages.Where(package => package.Identity != analyzerIdentity)
                    .SequenceEqual(candidate.Packages.Where(package => package.Identity != analyzerIdentity))
                || sourceHash != SourceHash(repeated.Fixture) || sourceHash != SourceHash(candidate.Fixture))
            {
                throw new InvalidOperationException("SDK qualification requires identical SDKs, fixture sources and packages outside the timed analyzer.");
            }

            var baselineOutput = await CheckIncrementalAsync(baseline, "baseline").ConfigureAwait(false);
            var candidateOutput = await CheckIncrementalAsync(candidate, "candidate").ConfigureAwait(false);

            if (baselineOutput != candidateOutput)
                throw new InvalidOperationException("SDK qualification requires identical generated outputs across sides.");

            var aa = await CollectAsync(baseline, repeated, "A/A", baselineOutput, (analyzers.Baseline, analyzers.Baseline))
                .ConfigureAwait(false);
            calibration = Campaign.CompareMetric(CaseName, "median-ms", aa, 10);

            if (calibration.Upper <= calibration.Allowance && calibration.Lower >= -calibration.Allowance)
            {
                if (analyzers.Baseline == analyzers.Candidate)
                    throw new InvalidOperationException("A/B qualification requires a changed analyzer. A/A calibration was recorded.");

                var ab = await CollectAsync(baseline, candidate, "A/B", baselineOutput, analyzers).ConfigureAwait(false);
                comparison = Campaign.CompareRatio(ab.Select(pair => (new[] { pair.Baseline }, new[] { pair.Candidate })).ToArray(), .5);
                code = comparison.Upper <= .85 ? 0 : 2;
                failure = code == 0 ? null : "The clean-build interval did not establish a 15% reduction.";
            }
            else
            {
                failure = "A/A calibration did not establish parity within the clean-build noise margin.";
                code = 2;
            }
        }
        catch (Exception error) when (error is OperationCanceledException or InvalidOperationException or IOException
            or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            failure = error is OperationCanceledException && !ct.IsCancellationRequested ? "SDK qualification time budget elapsed." : error.Message;
        }

        var report = Path.Combine(directory, "sdk-qualification.json");
        await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new
        {
            Format = QualificationFormat,
            Policy = HostMonitor.Policy,
            Case = CaseName,
            ExpectedPairs = pairs,
            Complete = comparison is not null,
            Qualified = code == 0,
            Calibration = calibration,
            Comparison = comparison,
            Failure = failure
        }, ReportJson), CancellationToken.None).ConfigureAwait(false);
        return (code, report);

        async Task<(double Baseline, double Candidate)[]> CollectAsync(
            PreparedSdkBuild first,
            PreparedSdkBuild second,
            string stage,
            string generatedHash,
            (string Baseline, string Candidate) analyzers
        )
        {
            var preflight = await HostMonitor.IdleAsync(10, token).ConfigureAwait(false);
            await WriteAsync(new { stage, Preflight = preflight }).ConfigureAwait(false);

            if (!preflight.Accepted)
                throw new InvalidOperationException("SDK host preflight rejected: " + string.Join("; ", preflight.Reasons));

            var observations = new (double Baseline, double Candidate)[pairs];

            for (var i = 0; i < pairs; i++)
            {
                foreach (var measureBaseline in i % 2 == 0 ? new[] { true, false } : new[] { false, true })
                {
                    var prepared = measureBaseline ? first : second;
                    var role = measureBaseline ? "baseline" : "candidate";
                    var analyzer = measureBaseline ? analyzers.Baseline : analyzers.Candidate;
                    var fixture = prepared.Fixture;
                    VerifyRestoredAnalyzer(prepared.Directory, version, analyzer);
                    CleanOutputs(fixture);
                    var idle = await HostMonitor.IdleAsync(1, token).ConfigureAwait(false);
                    await WriteAsync(new { stage, Pair = i + 1, Side = role, Idle = idle }).ConfigureAwait(false);

                    if (!idle.Accepted)
                        throw new InvalidOperationException("SDK host rejected the build preflight: " + string.Join("; ", idle.Reasons));

                    var name = FormattableString.Invariant($"qualified-{(stage == "A/A" ? "aa" : "ab")}-{i + 1:D2}");
                    var binlog = name + ".binlog";
                    var observed = await SdkBuildCgroup.RunAsync(cgroup, fixture.Directory,
                        BuildArguments(fixture, prepared.Directory, binlog), token).ConfigureAwait(false);
                    await WriteAsync(new { stage, Pair = i + 1, Side = role, observed.Host, observed.Error }).ConfigureAwait(false);

                    if (observed.Command is not { } command)
                        throw new InvalidOperationException(observed.Error);

                    await File.WriteAllTextAsync(Path.Combine(prepared.Directory, name + ".log"), command.Log, CancellationToken.None)
                        .ConfigureAwait(false);
                    var sample = ReadSample(fixture, i + 1, "clean", binlog, command.Milliseconds, command.Log);
                    await WriteAsync(new { stage, Pair = i + 1, Side = role, Sample = sample }).ConfigureAwait(false);
                    VerifyRestoredAnalyzer(prepared.Directory, version, analyzer);

                    if (observed.Error is { } error)
                        throw new InvalidOperationException(error);

                    if (sample.CompilerCalls != fixture.Projects.Length || sample.GeneratedHash != generatedHash)
                        throw new InvalidOperationException("SDK clean comparison requires real compiler calls and identical generated output.");

                    if (measureBaseline)
                        observations[i].Baseline = sample.Milliseconds;
                    else
                        observations[i].Candidate = sample.Milliseconds;
                }
            }

            return observations;
        }

        Task WriteAsync<T>(T row) => raw.WriteLineAsync(JsonSerializer.Serialize(row, Campaign.Json));

        async Task<string> CheckIncrementalAsync(PreparedSdkBuild build, string side)
        {
            var fixture = build.Fixture;
            CleanOutputs(fixture);
            var clean = await BuildAsync(fixture, build.Directory, 0, "clean", token).ConfigureAwait(false);
            var (unchanged, edited) = await VerifyIncrementalBuildsAsync(build, clean, token).ConfigureAwait(false);
            File.WriteAllText(fixture.EditPath, fixture.OriginalSource);
            await WriteAsync(new { Side = side, IncrementalChecks = new[] { clean, unchanged, edited } }).ConfigureAwait(false);
            return clean.GeneratedHash;
        }
    }

    internal static void VerifyRestoredAnalyzer(string directory, string version, string expectedHash)
    {
        var analyzer = Path.Combine(directory, "packages", AnalyzerPackage.ToLowerInvariant(), version.ToLowerInvariant(), TimedAnalyzer);

        if (!File.Exists(analyzer) || CompilerHost.FileHash(analyzer) != expectedHash)
            throw new InvalidOperationException("Restored analyzer does not match the pinned archive: " + analyzer);
    }

    internal static (string Baseline, string Candidate) CompareAnalyzerPackages(string baseline, string candidate)
    {
        var first = ArchiveEntries(baseline);
        var second = ArchiveEntries(candidate);

        if (!first.TryGetValue(TimedAnalyzer, out var baselineAnalyzer) || !second.TryGetValue(TimedAnalyzer, out var candidateAnalyzer)
            || !first.Where(entry => entry.Key != TimedAnalyzer).SequenceEqual(second.Where(entry => entry.Key != TimedAnalyzer)))
        {
            throw new InvalidOperationException("The analyzer package entries must match outside " + TimedAnalyzer + ".");
        }

        return (baselineAnalyzer, candidateAnalyzer);

        static SortedDictionary<string, string> ArchiveEntries(string path)
        {
            using var archive = ZipFile.OpenRead(path);
            var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);

            foreach (var entry in archive.Entries.Where(entry => entry.Name.Length != 0))
            {
                using var content = entry.Open();
                hashes.Add(entry.FullName, Convert.ToHexString(SHA256.HashData(content)));
            }

            return hashes;
        }
    }

    static string SourceHash(SdkBuildFixture fixture) => CompilerHost.Hash(string.Join('\n', fixture.Projects
        .SelectMany(project => Directory.EnumerateFiles(Path.Combine(fixture.Directory, project), "*.cs", SearchOption.AllDirectories))
        .Select(file => Path.GetRelativePath(fixture.Directory, file))
        .Where(path => !path.Split(Path.DirectorySeparatorChar).Contains("obj"))
        .Order(StringComparer.Ordinal)
        .Select(path => path + "|" + CompilerHost.FileHash(Path.Combine(fixture.Directory, path)))));
}
