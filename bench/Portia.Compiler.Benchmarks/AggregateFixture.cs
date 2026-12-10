using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cntryl.Portia.Compiler.Benchmarks;

static class AggregateFixture
{
    public const string OriginalValue = "=> 1;";
    public const string EditedValue = "=> 2;";

    public static IEnumerable<(string Folder, string Name, string Body)> Files(
        int chains,
        int helpers,
        int density,
        bool sameFeature = false
    )
    {
        for (var chain = 0; chain < chains; chain++)
        {
            var feature = sameFeature ? "Sample000" : $"Sample{chain:D3}";
            var folder = $"Features/{feature}/Aggregates";
            var prefix = sameFeature ? $"Chain{chain:D3}" : "";
            yield return (folder, prefix + "SampleAggregate",
                $"public sealed class {prefix}SampleAggregate(Uuid id, EventStreamAddress stream)"
                + $" : Aggregate(id, stream) {{ public int Value => {prefix}Rule{helpers - 1:D2}.Value; }}");

            for (var rule = 0; rule < helpers; rule++)
            {
                var name = $"{prefix}Rule{rule:D2}";
                var value = rule == 0 ? "1" : string.Join(" + ", Enumerable.Repeat($"{prefix}Rule{rule - 1:D2}.Value", density));
                yield return (folder, name, $"internal static class {name} {{ public static int Value => {value}; }}");
            }
        }
    }

    public static string HelperPath => "Features/Sample000/Aggregates/Rule00.cs";
}

sealed partial class BenchmarkCase
{
    static BenchmarkCase PrepareOwnershipPublication(CaseSpec spec, string size, CancellationToken ct)
    {
        var workload = OwnershipInput(spec, size);
        var options = new CompilationWithAnalyzersOptions(new AnalyzerOptions([], new FixtureOptions("Core")),
            null, concurrentAnalysis: true, logAnalyzerExecutionTime: false, reportSuppressedDiagnostics: false);
        var driver = workload.WithAnalyzers([new ApplicationStructureAnalyzer()], options);
        ImmutableArray<Diagnostic> diagnostics = [];
        return new BenchmarkCase(async () =>
        {
            diagnostics = await driver.GetAnalyzerDiagnosticsAsync(ct).ConfigureAwait(false);
        }, () =>
        {
            Verification.Coverage([], DiagnosticKeys(diagnostics));
            var errors = workload.GetDiagnostics(ct).Where(item => item.Severity == DiagnosticSeverity.Error).ToArray();

            if (errors.Length != 0)
                throw new InvalidOperationException(string.Join("\n", errors.AsEnumerable()));

            return Task.FromResult(new Evidence(CompilerHost.Hash(string.Join("\n", DiagnosticKeys(diagnostics))),
                workload.SyntaxTrees.Length, 0, diagnostics.Length, "concurrent compiler analyzer driver; dense chains"));
        });
    }

    internal static CSharpCompilation OwnershipInput(CaseSpec spec, string size)
    {
        var chains = size switch
        {
            "minimal" => 2,
            "small" => 24,
            "standard" or "large" => 240,
            _ => throw new ArgumentOutOfRangeException(nameof(size))
        };
        var trees = AggregateFixture.Files(chains, 16, 24, sameFeature: spec.Operation == "ownership-hot")
            .Select(file => CSharpSyntaxTree.ParseText("using Cntryl.Portia; namespace Bench.Core."
                + file.Folder.Replace('/', '.') + ";\n" + file.Body, CompilerHost.ParseOptions,
                "/benchmark/Bench.Core/" + file.Folder + "/" + file.Name + ".cs"));
        return CSharpCompilation.Create("Bench.Core", trees, CompilerHost.References, CompilerHost.CompilationOptions);
    }
}
