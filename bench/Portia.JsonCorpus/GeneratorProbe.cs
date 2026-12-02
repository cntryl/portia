using System.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cntryl.Portia.JsonCorpus;

/// <summary>
/// Runs Portia's JSON metadata generator alone over a written corpus, cold each time, and reports thread CPU time,
/// allocations and output size. Process CPU time stays meaningful while other builds load the machine; wall time does not.
/// </summary>
static class GeneratorProbe
{
    public static void Run(string directory, int runs)
    {
        var parse = new CSharpParseOptions(LanguageVersion.Latest);
        var usings = CSharpSyntaxTree.ParseText(
            "global using System; global using System.Collections.Generic; global using System.Linq; global using Cntryl.Portia; " +
            "global using Shop.Common; global using System.Text.Json; global using System.Text.Json.Serialization;", parse);
        var trees = Directory.EnumerateFiles(directory, "*.cs").Order(StringComparer.Ordinal)
            .Select(file => CSharpSyntaxTree.ParseText(File.ReadAllText(file), parse, file)).Prepend(usings).ToArray();
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(DecimalString).Assembly.Location).Distinct(StringComparer.Ordinal)
            .Select(path => MetadataReference.CreateFromFile(path)).ToArray();
        var compilation = CSharpCompilation.Create("Shop.Contracts", trees, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var errors = compilation.GetDiagnostics().Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

        for (var run = 0; run <= runs; run++)
        {
            // A fresh compilation per run, so nothing the previous run bound is reused. Declarations are completed first:
            // the compiler pays for symbols and attributes regardless, so only the generator's marginal cost is measured.
            var fresh = compilation.RemoveAllSyntaxTrees().AddSyntaxTrees(trees);
            _ = fresh.GetDeclarationDiagnostics();
            GeneratorDriver driver = CSharpGeneratorDriver.Create([new PortiaJsonMetadataGenerator().AsSourceGenerator()], parseOptions: parse);
            var cpu = Process.GetCurrentProcess().TotalProcessorTime;
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var wall = Stopwatch.StartNew();
            driver = driver.RunGenerators(fresh);
            wall.Stop();
            var bytes = driver.GetRunResult().GeneratedTrees.Sum(tree => (long)tree.GetText().Length);

            if (run == 0)
            {
                Console.WriteLine($"compile errors before generation: {errors}; warm-up run discarded");
                continue;
            }

            Console.WriteLine($"run {run}: process CPU {(Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalMilliseconds,8:F0} ms  " +
                              $"wall {wall.ElapsedMilliseconds,6} ms  allocated {(GC.GetAllocatedBytesForCurrentThread() - allocated) / 1048576.0,7:F1} MB  output {bytes / 1048576.0:F2} MB");
        }
    }

    /// <summary>Allocation per stage of describing every declaration, to find where the generator's cost goes.</summary>
    public static void Stages(string directory)
    {
        var parse = new CSharpParseOptions(LanguageVersion.Latest);
        var usings = CSharpSyntaxTree.ParseText(
            "global using System; global using System.Collections.Generic; global using System.Linq; global using Cntryl.Portia; " +
            "global using Shop.Common; global using System.Text.Json; global using System.Text.Json.Serialization;", parse);
        var trees = Directory.EnumerateFiles(directory, "*.cs").Order(StringComparer.Ordinal)
            .Select(file => CSharpSyntaxTree.ParseText(File.ReadAllText(file), parse, file)).Prepend(usings).ToArray();
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(DecimalString).Assembly.Location).Distinct(StringComparer.Ordinal)
            .Select(path => MetadataReference.CreateFromFile(path)).ToArray();
        var reader = typeof(PortiaJsonMetadataGenerator).Assembly.GetType("Cntryl.Portia.JsonShapeReader")!;
        var declared = reader.GetMethod("Declared")!;
        var facts = typeof(PortiaJsonMetadataGenerator).Assembly.GetType("Cntryl.Portia.JsonDescriptionEmission")!
            .GetMethod("Facts", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;

        for (var run = 0; run < 3; run++)
        {
            var compilation = CSharpCompilation.Create("Shop.Contracts", trees, references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
            var start = GC.GetAllocatedBytesForCurrentThread();
            var symbols = new List<INamedTypeSymbol>();

            foreach (var tree in trees)
            {
                var model = compilation.GetSemanticModel(tree);

                foreach (var node in tree.GetRoot().DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.BaseTypeDeclarationSyntax>())
                {
                    if (model.GetDeclaredSymbol(node) is INamedTypeSymbol symbol)
                        symbols.Add(symbol);
                }
            }

            var bound = GC.GetAllocatedBytesForCurrentThread();
            var factsOnly = 0L;

            foreach (var symbol in symbols)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                _ = facts.Invoke(null, [symbol, compilation]);
                factsOnly += GC.GetAllocatedBytesForCurrentThread() - before;
            }

            var factsDone = GC.GetAllocatedBytesForCurrentThread();

            foreach (var symbol in symbols)
                _ = declared.Invoke(null, [symbol, compilation, CancellationToken.None]);

            var end = GC.GetAllocatedBytesForCurrentThread();
            Console.WriteLine($"run {run}: {symbols.Count} types; symbols+models {(bound - start) / 1048576.0:F1} MB; facts (cold) {factsOnly / 1048576.0:F1} MB; " +
                              $"reader incl. cached facts {(end - factsDone) / 1048576.0:F1} MB");
        }
    }
}
