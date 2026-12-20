using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Cntryl.Portia.Compiler.Benchmarks;

static partial class SdkBuildCampaign
{
    static readonly JsonSerializerOptions ReportJson = new() { WriteIndented = true };
    static readonly string[] BuildSettings =
    [
        "--configuration", "Release", "--no-restore", "--disable-build-servers", "--nologo", "-m:4",
        "-p:UseSharedCompilation=false", "-clp:PerformanceSummary;Summary"
    ];

    public static async Task<string> RunAsync(
        string root,
        string packageDirectory,
        string version,
        string directory,
        SdkFixtureProfile profile,
        int samples,
        bool reportCompilerTimings,
        CancellationToken ct
    )
    {
        root = Path.GetFullPath(root);
        packageDirectory = Path.GetFullPath(packageDirectory);
        directory = Path.GetFullPath(directory);

        var prepared = await PrepareAsync(root, packageDirectory, version, directory, profile, ct).ConfigureAwait(false);
        var fixture = prepared.Fixture;
        var runs = new List<SdkBuildSample>();

        for (var sample = 1; sample <= samples; sample++)
        {
            File.WriteAllText(fixture.EditPath, fixture.OriginalSource);
            CleanOutputs(fixture);
            var clean = await BuildAsync(fixture, directory, sample, "clean", ct).ConfigureAwait(false);
            var (unchanged, edited) = await VerifyIncrementalBuildsAsync(prepared, clean, ct).ConfigureAwait(false);
            runs.AddRange([clean, unchanged, edited]);
            Console.WriteLine(FormattableString.Invariant(
                $"SDK sample {sample}: clean {clean.Milliseconds:F0} ms, unchanged {unchanged.Milliseconds:F0} ms, body edit {edited.Milliseconds:F0} ms"));
        }

        File.WriteAllText(fixture.EditPath, fixture.OriginalSource);
        var report = new
        {
            Profile = profile.Name,
            Projects = fixture.Projects,
            fixture.Features,
            fixture.CoreSources,
            SourceFiles = Directory.EnumerateFiles(fixture.Directory, "*.cs", SearchOption.AllDirectories)
                .Count(path => !Path.GetRelativePath(fixture.Directory, path).Split(Path.DirectorySeparatorChar).Contains("obj")),
            EditedFile = Path.GetRelativePath(fixture.Directory, fixture.EditPath),
            prepared.Sdk,
            PortiaVersion = version,
            prepared.Packages,
            Settings = BuildSettings,
            Samples = runs,
            CompilerTimings = reportCompilerTimings ? "compiler-timings.txt" : null
        };

        if (reportCompilerTimings)
        {
            CleanOutputs(fixture);
            var (_, log) = await RunLoggedAsync(directory, fixture.Directory, "compiler-report",
                ["build", fixture.Solution, .. BuildSettings, "--verbosity", "diagnostic", "-p:ReportAnalyzer=true",
                    "-bl:" + Path.Combine(directory, "compiler-report.binlog")], ct).ConfigureAwait(false);
            var lines = CompilerTimingLines(log);

            if (!lines.Any(line => line.Contains("analyzer execution time", StringComparison.OrdinalIgnoreCase))
                || !lines.Any(line => line.Contains("generator execution time", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("The SDK report must contain separate analyzer and generator timings.");
            }

            await File.WriteAllLinesAsync(Path.Combine(directory, "compiler-timings.txt"), lines, ct).ConfigureAwait(false);
        }

        var path = Path.Combine(directory, "sdk-build.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(report, ReportJson), ct).ConfigureAwait(false);
        return path;
    }

    static async Task<PreparedSdkBuild> PrepareAsync(
        string root,
        string packageDirectory,
        string version,
        string directory,
        SdkFixtureProfile profile,
        CancellationToken ct
    )
    {
        if (string.IsNullOrWhiteSpace(version))
            throw new ArgumentException("Specify an exact packed Portia version.", nameof(version));

        CheckNewDirectory(directory);
        var hasLayoutPackage = File.Exists(Path.Combine(packageDirectory, $"Cntryl.Portia.Analyzers.Layout.{version}.nupkg"));
        var fixture = SdkBuildFixture.Create(Path.Combine(directory, "solution"), profile, version, hasLayoutPackage);
        File.Copy(Path.Combine(root, "global.json"), Path.Combine(fixture.Directory, "global.json"));
        var config = WriteNuGetConfig(root, packageDirectory, fixture.Directory);
        var sdk = (await CompilerProcess.RunAsync("dotnet", ["--version"], fixture.Directory, ct).ConfigureAwait(false)).Trim();
        var sdkInfo = await CompilerProcess.RunAsync("dotnet", ["--info"], fixture.Directory, ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(directory, "sdk.txt"), sdkInfo, ct).ConfigureAwait(false);
        _ = await RunLoggedAsync(directory, fixture.Directory, "restore",
            ["restore", fixture.Solution, "--configfile", config, "--packages", Path.Combine(directory, "packages"),
                "--use-lock-file", "--disable-build-servers", "--nologo", "-warnaserror"], ct).ConfigureAwait(false);
        var packages = PackageIdentities(fixture, packageDirectory, version);
        await VerifyOwnershipAsync(fixture, directory, ct).ConfigureAwait(false);
        return new PreparedSdkBuild(fixture, directory, sdk, packages);
    }

    static void CheckNewDirectory(string directory)
    {
        if (File.Exists(directory) || Directory.Exists(directory))
            throw new ArgumentException("The SDK build campaign requires a new output directory.", nameof(directory));
    }

    static async Task<(SdkBuildSample Unchanged, SdkBuildSample Edited)> VerifyIncrementalBuildsAsync(
        PreparedSdkBuild prepared,
        SdkBuildSample clean,
        CancellationToken ct
    )
    {
        var fixture = prepared.Fixture;
        var cleanAssembly = CompilerHost.FileHash(fixture.EditAssembly);
        var unchanged = await BuildAsync(fixture, prepared.Directory, clean.Sample, "unchanged", ct).ConfigureAwait(false);
        File.WriteAllText(fixture.EditPath, fixture.EditedSource);
        var edited = await BuildAsync(fixture, prepared.Directory, clean.Sample, "body-edit", ct).ConfigureAwait(false);

        if (clean.CompilerCalls != fixture.Projects.Length || unchanged.CompilerCalls != 0 || edited.CompilerCalls < 1
            || CompilerHost.FileHash(fixture.EditAssembly) == cleanAssembly)
        {
            throw new InvalidOperationException(
                $"Expected {fixture.Projects.Length} clean Csc calls, zero unchanged calls, and a compiled handler edit. "
                + $"Observed {clean.CompilerCalls}, {unchanged.CompilerCalls}, and {edited.CompilerCalls} calls.");
        }

        if (fixture.ExpectGeneratedSources && clean.GeneratedFiles == 0
            || clean.GeneratedHash != unchanged.GeneratedHash || clean.GeneratedHash != edited.GeneratedHash)
        {
            throw new InvalidOperationException("The SDK generated sources changed after an unchanged or body-only build.");
        }

        return (unchanged, edited);
    }

    static async Task VerifyOwnershipAsync(SdkBuildFixture fixture, string directory, CancellationToken ct)
    {
        // Compile an unattached helper on the same SDK path as the workload. A clean build can
        // succeed when analyzer execution or project structure options are missing.
        var feature = Path.GetDirectoryName(Path.GetDirectoryName(fixture.EditPath))!;
        var file = Path.Combine(feature, "Aggregates", "PortiaOwnershipProbe.cs");
        var project = Path.Combine(fixture.EditProject, fixture.EditProject + ".csproj");
        var space = fixture.EditProject + ".Features." + Path.GetFileName(feature) + ".Aggregates";

        try
        {
            await File.WriteAllTextAsync(file, $"namespace {space};\ninternal sealed class PortiaOwnershipProbe;\n", ct)
                .ConfigureAwait(false);
            var (_, log) = await RunLoggedAsync(directory, fixture.Directory, "ownership-probe",
                ["build", project, .. BuildSettings, "--verbosity", "minimal", "-p:WarningsNotAsErrors=PORTIA204"], ct)
                .ConfigureAwait(false);

            if (!OwnershipProbeWarning().IsMatch(log))
                throw new InvalidOperationException("The packed structure analyzer did not report PORTIA204 for the ownership probe.");
        }
        finally
        {
            File.Delete(file);
        }
    }

    static string WriteNuGetConfig(string root, string packages, string directory)
    {
        var config = XDocument.Load(Path.Combine(root, "NuGet.Config"));
        var rootElement = config.Root!;
        rootElement.Element("packageSources")!.Add(new XElement("add",
            new XAttribute("key", "portia-build"), new XAttribute("value", packages)));
        rootElement.Element("packageSourceMapping")!.Add(new XElement("packageSource",
            new XAttribute("key", "portia-build"), new XElement("package", new XAttribute("pattern", "Cntryl.Portia.*"))));
        var path = Path.Combine(directory, "NuGet.Config");
        config.Save(path);
        return path;
    }

    static SdkPackage[] PackageIdentities(SdkBuildFixture fixture, string packageDirectory, string version)
    {
        var packages = new HashSet<SdkPackage>();

        foreach (var project in fixture.Projects)
        {
            using var assets = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixture.Directory, project, "obj", "project.assets.json")));

            foreach (var library in assets.RootElement.GetProperty("libraries").EnumerateObject())
            {
                if (library.Value.GetProperty("type").GetString() == "package")
                    _ = packages.Add(new SdkPackage(library.Name, library.Value.GetProperty("sha512").GetString()!));
            }
        }

        foreach (var package in packages.Where(package => package.Identity.StartsWith("Cntryl.Portia.", StringComparison.OrdinalIgnoreCase)))
        {
            var parts = package.Identity.Split('/');
            var file = Path.Combine(packageDirectory, parts[0] + "." + version + ".nupkg");

            if (parts[1] != version || Convert.ToBase64String(SHA512.HashData(File.ReadAllBytes(file))) != package.Sha512)
                throw new InvalidOperationException("Restore did not use the pinned packed artifact for " + package.Identity);
        }

        return packages.OrderBy(package => package.Identity, StringComparer.Ordinal).ToArray();
    }

    static void CleanOutputs(SdkBuildFixture fixture)
    {
        foreach (var project in fixture.Projects)
        {
            foreach (var relative in new[] { "bin", Path.Combine("obj", "Release") })
            {
                var directory = Path.Combine(fixture.Directory, project, relative);

                if (Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
            }
        }
    }

    static async Task<SdkBuildSample> BuildAsync(
        SdkBuildFixture fixture,
        string directory,
        int sample,
        string condition,
        CancellationToken ct
    )
    {
        var name = FormattableString.Invariant($"{sample:D2}-{condition}");
        var binlog = name + ".binlog";
        var (milliseconds, log) = await RunLoggedAsync(directory, fixture.Directory, name, BuildArguments(fixture, directory, binlog),
            ct).ConfigureAwait(false);
        return ReadSample(fixture, sample, condition, binlog, milliseconds, log);
    }

    static string[] BuildArguments(SdkBuildFixture fixture, string directory, string binlog) =>
        ["build", fixture.Solution, .. BuildSettings, "--verbosity", "minimal", "-bl:" + Path.Combine(directory, binlog)];

    static SdkBuildSample ReadSample(SdkBuildFixture fixture, int sample, string condition, string binlog, double milliseconds, string log)
    {
        var compiler = CscCalls().Match(log);
        var calls = compiler.Success ? int.Parse(compiler.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        var generated = fixture.Projects.SelectMany(project =>
        {
            var output = Path.Combine(fixture.Directory, project, "obj", "Release", "net11.0", "generated");
            return Directory.Exists(output) ? Directory.EnumerateFiles(output, "*.cs", SearchOption.AllDirectories) : [];
        }).Order(StringComparer.Ordinal).ToArray();
        var hash = CompilerHost.Hash(string.Join('\n', generated.Select(file =>
            Path.GetRelativePath(fixture.Directory, file) + "|" + CompilerHost.FileHash(file))));
        return new SdkBuildSample(sample, condition, milliseconds, calls, generated.Length, hash, binlog);
    }

    static async Task<(double Milliseconds, string Log)> RunLoggedAsync(
        string directory,
        string workingDirectory,
        string name,
        string[] arguments,
        CancellationToken ct
    )
    {
        var path = Path.Combine(directory, name + ".log");
        var timer = Stopwatch.StartNew();

        try
        {
            var log = await CompilerProcess.RunAsync("dotnet", arguments, workingDirectory, ct).ConfigureAwait(false);
            var milliseconds = timer.Elapsed.TotalMilliseconds;
            await File.WriteAllTextAsync(path, log, ct).ConfigureAwait(false);
            return (milliseconds, log);
        }
        catch (InvalidOperationException error)
        {
            await File.WriteAllTextAsync(path, error.Message, ct).ConfigureAwait(false);
            throw new InvalidOperationException("SDK command failed. See " + path, error);
        }
    }

    static string[] CompilerTimingLines(string log) => log.Split('\n').Select(line => line.TrimEnd('\r'))
        .Where(line => line.Contains("Total analyzer execution time", StringComparison.Ordinal)
            || line.Contains("Total generator execution time", StringComparison.Ordinal)
            || CompilerTimingEntry().IsMatch(line)).ToArray();

    [GeneratedRegex(@"^\s+<?[\d.]+\s+<?\d+\s+(Cntryl\.Portia|System\.Text\.Json)\.", RegexOptions.CultureInvariant)]
    private static partial Regex CompilerTimingEntry();

    [GeneratedRegex(@"^[ \t]+\d+\s+ms\s+Csc\s+(\d+)\s+calls?\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex CscCalls();

    [GeneratedRegex(@"PortiaOwnershipProbe\.cs\([^\r\n]*\): warning PORTIA204:", RegexOptions.CultureInvariant)]
    private static partial Regex OwnershipProbeWarning();

    sealed record PreparedSdkBuild(SdkBuildFixture Fixture, string Directory, string Sdk, SdkPackage[] Packages);
    sealed record SdkPackage(string Identity, string Sha512);
    sealed record SdkBuildSample(int Sample, string Condition, double Milliseconds, int CompilerCalls, int GeneratedFiles,
        string GeneratedHash, string Binlog);
}
