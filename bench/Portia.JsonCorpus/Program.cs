using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cntryl.Portia.JsonCorpus;

// Usage:
//   write <dir> [--types 4500] [--mode contexts|portia]
//   measure <dir> [--runs 3] [--out result.json]
//   generator <dir> [--runs 5]   runs only Portia's JSON generator in process: thread CPU time and allocations
if (args.Length < 2)
{
    await Console.Error.WriteLineAsync("usage: write <dir> [--types N] [--mode contexts|portia] | measure <dir> [--runs N] [--out file]");
    return 2;
}

var directory = Path.GetFullPath(args[1]);
var repository = FindRepository();
switch (args[0])
{
    case "write":
        var types = int.Parse(Option(args, "--types") ?? "4500", CultureInfo.InvariantCulture);
        var mode = Enum.Parse<CorpusMode>(Option(args, "--mode") ?? "contexts", ignoreCase: true);
        CorpusWriter.Write(directory, types, mode, repository);
        Console.WriteLine($"wrote {types} types ({mode}) to {directory}");
        return 0;
    case "measure":
        var runs = int.Parse(Option(args, "--runs") ?? "3", CultureInfo.InvariantCulture);
        var result = await Measurement.RunAsync(directory, runs);
        var json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
        Console.WriteLine(json);
        if (Option(args, "--out") is { } output)
            await File.WriteAllTextAsync(output, json);
        return 0;
    case "stages":
        GeneratorProbe.Stages(directory);
        return 0;
    case "generator":
        GeneratorProbe.Run(directory, int.Parse(Option(args, "--runs") ?? "5", CultureInfo.InvariantCulture));
        return 0;
    default:
        await Console.Error.WriteLineAsync("unknown command " + args[0]);
        return 2;
}

static string? Option(string[] args, string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}

static string FindRepository()
{
    for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
    {
        if (File.Exists(Path.Combine(directory.FullName, "Portia.slnx")))
            return directory.FullName;
    }

    throw new InvalidOperationException("Run from inside the Portia repository.");
}

sealed record BuildRun(double CscMilliseconds, double AnalyzerSeconds, double GeneratorSeconds, Dictionary<string, double> Generators, Dictionary<string, double> Analyzers);

sealed record CorpusResult(
    int Runs,
    double CscMilliseconds,
    double AnalyzerSeconds,
    double GeneratorSeconds,
    Dictionary<string, double> Generators,
    Dictionary<string, double> Analyzers,
    Dictionary<string, long> GeneratedBytes,
    int Types);

static partial class Measurement
{
    public static async Task<CorpusResult> RunAsync(string directory, int runs)
    {
        var project = Path.Combine(directory, "Shop.Contracts.csproj");
        await RunAsync(["build", project, "-c", "Release", "-nologo", "-v:q"], directory);

        var generated = Path.Combine(directory, "obj", "generated-files");

        if (Directory.Exists(generated))
            Directory.Delete(generated, recursive: true);

        await RunAsync(["build", project, "-c", "Release", "-nologo", "-v:q", "--no-dependencies", "--no-incremental",
            "-p:EmitCompilerGeneratedFiles=true", "-p:CompilerGeneratedFilesOutputPath=" + generated], directory);
        var bytes = Directory.Exists(generated)
            ? Directory.EnumerateFiles(generated, "*.cs", SearchOption.AllDirectories)
                .GroupBy(file => Path.GetFileName(Path.GetDirectoryName(file)!))
                .ToDictionary(group => group.Key, group => group.Sum(file => new FileInfo(file).Length), StringComparer.Ordinal)
            : [];

        var samples = new List<BuildRun>();

        for (var run = 0; run < runs; run++)
        {
            var output = await RunAsync(["build", project, "-c", "Release", "-nologo", "-v:diag", "--no-dependencies", "--no-incremental",
                "-p:ReportAnalyzer=true", "-clp:PerformanceSummary"], directory);
            samples.Add(Parse(output));
        }


        return new CorpusResult(
            runs,
            Median(samples.Select(s => s.CscMilliseconds)),
            Median(samples.Select(s => s.AnalyzerSeconds)),
            Median(samples.Select(s => s.GeneratorSeconds)),
            MedianByName(samples.Select(s => s.Generators)),
            MedianByName(samples.Select(s => s.Analyzers)),
            bytes,
            Directory.EnumerateFiles(directory, "*.cs").Sum(file => MyRegex.Count(File.ReadAllText(file))));
    }

    static BuildRun Parse(string output)
    {
        double csc = 0, analyzers = 0, generators = 0;
        var generatorTimes = new Dictionary<string, double>(StringComparer.Ordinal);
        var analyzerTimes = new Dictionary<string, double>(StringComparer.Ordinal);
        var section = "";

        foreach (var line in output.Split('\n'))
        {
            if (CscLine().Match(line) is { Success: true } c)
            {
                csc = double.Parse(c.Groups[1].Value, CultureInfo.InvariantCulture);
            }
            else if (TotalLine().Match(line) is { Success: true } t)
            {
                section = t.Groups[1].Value;
                var seconds = double.Parse(t.Groups[2].Value, CultureInfo.InvariantCulture);

                if (section == "analyzer")
                    analyzers = seconds;
                else
                    generators = seconds;
            }
            else if (EntryLine().Match(line) is { Success: true } e)
            {
                var target = section == "analyzer" ? analyzerTimes : generatorTimes;
                var seconds = e.Groups[1].Value.StartsWith('<') ? 0 : double.Parse(e.Groups[1].Value, CultureInfo.InvariantCulture);
                _ = target.TryAdd(e.Groups[2].Value, seconds);
            }
        }

        return new BuildRun(csc, analyzers, generators, generatorTimes, analyzerTimes);
    }

    static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
    }

    static Dictionary<string, double> MedianByName(IEnumerable<Dictionary<string, double>> runs)
    {
        var all = runs.ToArray();
        return all.SelectMany(run => run.Keys).Distinct(StringComparer.Ordinal)
            .ToDictionary(name => name, name => Median(all.Select(run => run.GetValueOrDefault(name))), StringComparer.Ordinal);
    }

    static async Task<string> RunAsync(string[] arguments, string directory)
    {
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };

        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var text = await output + await error;

        if (process.ExitCode != 0)
            throw new InvalidOperationException("dotnet " + string.Join(' ', arguments) + " failed:\n" + string.Join('\n', text.Split('\n').Where(l => l.Contains("error", StringComparison.Ordinal)).Take(20)));

        return text;
    }

    [GeneratedRegex(@"(\d+) ms\s+Csc\s+\d+ calls")]
    private static partial Regex CscLine();

    [GeneratedRegex(@"Total (analyzer|generator) execution time: ([\d.]+) seconds")]
    private static partial Regex TotalLine();

    // Top-level assemblies and their analyzers/generators: "  12.345   67   Name (...)".
    [GeneratedRegex(@"^\s+(<?[\d.]+)\s+<?\d+\s+((?:Cntryl\.Portia|System\.Text\.Json|Microsoft\.CodeAnalysis\.CSharp\.RemoveUnnecessaryImports)[\w.]*)")]
    private static partial Regex EntryLine();

    [GeneratedRegex(@"public sealed record ")]
    static partial Regex MyRegex { get; }
}
