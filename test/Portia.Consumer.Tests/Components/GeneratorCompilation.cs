using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cntryl.Portia.Consumer;

static class GeneratorCompilation
{
    // Bytes the calling thread allocates running a generator once. Roslyn holds the nodes of long statement
    // lists weakly and rebuilds the ones a collection drops, which would add an arbitrary share of the tree
    // to the measurement. Every node is therefore built and held first, so the run only finds them.
    public static long Allocated(IIncrementalGenerator generator, CSharpCompilation compilation, CancellationToken ct)
    {
        var driver = CSharpGeneratorDriver.Create([generator.AsSourceGenerator()],
            parseOptions: (CSharpParseOptions)compilation.SyntaxTrees.First().Options);
        var nodes = compilation.SyntaxTrees.SelectMany(tree => tree.GetRoot(ct).DescendantNodesAndSelf()).ToList();
        var before = GC.GetAllocatedBytesForCurrentThread();
        _ = driver.RunGenerators(compilation, ct);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        GC.KeepAlive(nodes);
        return allocated;
    }

    public static IReadOnlyList<Diagnostic> WarningsAsErrorsDiagnostics(string source)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Aggregate).Assembly.Location)
            .Append(typeof(IRequestQueuePublisher).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(path => TestReferences.For(path));
        var compilation = CSharpCompilation.Create(
            "WarningsAsErrors_" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(source, parseOptions, "ConsumerScenario.cs")],
            references,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable,
                generalDiagnosticOption: ReportDiagnostic.Error));
        return compilation.GetDiagnostics();
    }

    public static IReadOnlyList<Diagnostic> Diagnostics(string source, params IIncrementalGenerator[] generators)
        => Diagnostics(source, [], generators);

    public static IReadOnlyList<Diagnostic> Diagnostics(
        string source,
        IReadOnlyCollection<MetadataReference> additionalReferences,
        params IIncrementalGenerator[] generators
    )
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest).WithFeatures(
            [new KeyValuePair<string, string>("InterceptorsNamespaces", "Cntryl.Portia.Generated")]);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Aggregate).Assembly.Location)
            .Append(typeof(IRequestQueuePublisher).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(path => TestReferences.For(path))
            .Concat(additionalReferences);
        var compilation = CSharpCompilation.Create("Diagnostics",
            [CSharpSyntaxTree.ParseText(source, parseOptions, "DiagnosticScenario.cs")], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver =
            CSharpGeneratorDriver.Create(generators.Select(generator => generator.AsSourceGenerator()),
                parseOptions: parseOptions);
        driver = driver.RunGenerators(compilation);
        return driver.GetRunResult().Diagnostics;
    }

    public static IReadOnlyList<Diagnostic> Diagnostics(string source, params DiagnosticAnalyzer[] analyzers)
        => Diagnostics(source, [], analyzers);

    public static IReadOnlyList<Diagnostic> DiagnosticsWithSeverity(
        string source,
        string diagnosticId,
        ReportDiagnostic severity,
        params DiagnosticAnalyzer[] analyzers
    )
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest).WithFeatures(
            [new KeyValuePair<string, string>("InterceptorsNamespaces", "Cntryl.Portia.Generated")]);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Aggregate).Assembly.Location)
            .Append(typeof(IRequestQueuePublisher).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(path => TestReferences.For(path));
        var compilationOptions = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
            specificDiagnosticOptions: new[] { KeyValuePair.Create(diagnosticId, severity) });
        var compilation = CSharpCompilation.Create("Diagnostics", [
            CSharpSyntaxTree.ParseText(source, parseOptions, "DiagnosticScenario.cs")
        ], references, compilationOptions);
        return compilation.WithAnalyzers([.. analyzers]).GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult();
    }

    public static IReadOnlyList<Diagnostic> DiagnosticsWithOptions(
        string source,
        IReadOnlyDictionary<string, ReportDiagnostic> severities,
        ImmutableDictionary<string, string> analyzerOptions,
        params DiagnosticAnalyzer[] analyzers
    )
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest).WithFeatures(
            [new KeyValuePair<string, string>("InterceptorsNamespaces", "Cntryl.Portia.Generated")]);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Aggregate).Assembly.Location)
            .Append(typeof(IRequestQueuePublisher).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(path => TestReferences.For(path));
        var compilationOptions = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
            specificDiagnosticOptions: severities);
        var compilation = CSharpCompilation.Create("Diagnostics", [
            CSharpSyntaxTree.ParseText(source, parseOptions, "DiagnosticScenario.cs")
        ], references, compilationOptions);
        var options = new AnalyzerOptions([], new ApplicationAnalyzerOptionsProvider(analyzerOptions));
        return compilation.WithAnalyzers([.. analyzers], options).GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult();
    }

    // Analyzers report through the compiler's analyzer driver, which is also what applies their severity
    // configuration and pragma suppressions.
    public static IReadOnlyList<Diagnostic> Diagnostics(
        string source,
        IReadOnlyCollection<MetadataReference> additionalReferences,
        params DiagnosticAnalyzer[] analyzers
    )
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest).WithFeatures(
            [new KeyValuePair<string, string>("InterceptorsNamespaces", "Cntryl.Portia.Generated")]);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Aggregate).Assembly.Location)
            .Append(typeof(IRequestQueuePublisher).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(path => TestReferences.For(path))
            .Concat(additionalReferences);
        var compilation = CSharpCompilation.Create("Diagnostics",
            [CSharpSyntaxTree.ParseText(source, parseOptions, "DiagnosticScenario.cs")], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        return compilation.WithAnalyzers([.. analyzers]).GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult();
    }

    public static IReadOnlyList<Diagnostic> OutputDiagnostics(
        string source,
        params IIncrementalGenerator[] generators
    )
        => OutputDiagnostics(source, [], generators);

    public static IReadOnlyList<Diagnostic> OutputDiagnostics(
        string source,
        IReadOnlyCollection<MetadataReference> additionalReferences,
        params IIncrementalGenerator[] generators
    )
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest).WithFeatures(
            [new KeyValuePair<string, string>("InterceptorsNamespaces", "Cntryl.Portia.Generated")]);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Aggregate).Assembly.Location)
            .Append(typeof(IRequestQueuePublisher).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(path => TestReferences.For(path))
            .Concat(additionalReferences);
        var compilation = CSharpCompilation.Create("OutputDiagnostics",
            [CSharpSyntaxTree.ParseText(source, parseOptions, "OutputDiagnosticScenario.cs")], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver =
            CSharpGeneratorDriver.Create(generators.Select(generator => generator.AsSourceGenerator()),
                parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generatorDiagnostics);
        Assert.All(driver.GetRunResult().Results, result => Assert.Null(result.Exception));
        return [.. generatorDiagnostics, .. output.GetDiagnostics()];
    }

    public static Assembly Compile(string source, params IIncrementalGenerator[] generators)
        => Compile(source, null, generators);

    public static Assembly CompileSuppressing(
        string source,
        string diagnosticId,
        params IIncrementalGenerator[] generators
    )
        => Compile(source, diagnosticId, generators);

    static Assembly Compile(string source, string? suppressedDiagnostic, params IIncrementalGenerator[] generators)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest).WithFeatures(
            [new KeyValuePair<string, string>("InterceptorsNamespaces", "Cntryl.Portia.Generated")]);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Aggregate).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(path => TestReferences.For(path));
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
            nullableContextOptions: NullableContextOptions.Enable);

        if (suppressedDiagnostic is not null)
        {
            options = options.WithSpecificDiagnosticOptions(
                options.SpecificDiagnosticOptions.SetItem(suppressedDiagnostic, ReportDiagnostic.Suppress));
        }


        var compilation = CSharpCompilation.Create(
            "Consumer_" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(source, parseOptions, "ConsumerScenario.cs")],
            references,
            options);
        GeneratorDriver driver =
            CSharpGeneratorDriver.Create(generators.Select(generator => generator.AsSourceGenerator()),
                parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        Assert.All(driver.GetRunResult().Results, result => Assert.Null(result.Exception));
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        using var stream = new MemoryStream();
        var result = output.Emit(stream);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        stream.Position = 0;
        return AssemblyLoadContext.Default.LoadFromStream(stream);
    }

    public static string GeneratedSource(string source, params IIncrementalGenerator[] generators)
        => GeneratedSource(source, [], generators);

    public static string GeneratedSource(
        string source,
        IReadOnlyCollection<MetadataReference> additionalReferences,
        params IIncrementalGenerator[] generators
    )
        => string.Join(Environment.NewLine,
            GeneratedFiles(source, additionalReferences, generators).Select(file => file.SourceText.ToString()));

    public static IReadOnlyList<GeneratedSourceResult> GeneratedFiles(
        string source,
        IReadOnlyCollection<MetadataReference> additionalReferences,
        params IIncrementalGenerator[] generators
    )
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest).WithFeatures(
            [new KeyValuePair<string, string>("InterceptorsNamespaces", "Cntryl.Portia.Generated")]);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Aggregate).Assembly.Location)
            .Append(typeof(IRequestQueuePublisher).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(path => TestReferences.For(path))
            .Concat(additionalReferences);
        var compilation = CSharpCompilation.Create("GeneratedSource",
            [CSharpSyntaxTree.ParseText(source, parseOptions)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver =
            CSharpGeneratorDriver.Create(generators.Select(generator => generator.AsSourceGenerator()),
                parseOptions: parseOptions);
        driver = driver.RunGenerators(compilation);
        Assert.All(driver.GetRunResult().Results, result => Assert.Null(result.Exception));
        return driver.GetRunResult().Results.SelectMany(result => result.GeneratedSources).ToArray();
    }

    public static MetadataReference Reference(string source, params IIncrementalGenerator[] generators) =>
        ReferenceNamed("Reference_" + Guid.NewGuid().ToString("N"), source, generators);

    public static MetadataReference ReferenceNamed(
        string assemblyName,
        string source,
        params IIncrementalGenerator[] generators
    ) => ReferenceNamed(assemblyName, source, [], generators);

    public static MetadataReference ReferenceNamed(
        string assemblyName,
        string source,
        IReadOnlyCollection<MetadataReference> additionalReferences,
        params IIncrementalGenerator[] generators
    )
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest).WithFeatures(
            [new KeyValuePair<string, string>("InterceptorsNamespaces", "Cntryl.Portia.Generated")]);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Aggregate).Assembly.Location)
            .Append(typeof(IRequestQueuePublisher).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(path => TestReferences.For(path))
            .Concat(additionalReferences);
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source, parseOptions, "ReferenceScenario.cs")],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        if (generators.Length != 0)
        {
            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                generators.Select(generator => generator.AsSourceGenerator()), parseOptions: parseOptions);
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
            Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            compilation = (CSharpCompilation)generated;
        }


        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    // Generated contract facts for a type in a compiled scenario, as the runtime registry resolves them.
    public static PortiaContractMetadata? Facts(Assembly assembly, string typeName)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(assembly.ManifestModule.ModuleHandle);
        var facts = typeof(Cntryl.Portia.Generated.PortiaJson).GetMethod("Facts",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        return (PortiaContractMetadata?)facts.Invoke(null, [assembly.GetType(typeName, throwOnError: true)!]);
    }

    // The SDK's trim analyzer is not loaded here; TrimWarningAnalyzer stands in for it on JsonSerializer calls.
    public static IReadOnlyList<(string Id, int Line, bool Suppressed)> SuppressedTrimWarnings(
        string source,
        IIncrementalGenerator generator,
        DiagnosticSuppressor suppressor
    )
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest).WithFeatures(
            [new KeyValuePair<string, string>("InterceptorsNamespaces", "Cntryl.Portia.Generated")]);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Aggregate).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(path => TestReferences.For(path));
        var compilation = CSharpCompilation.Create("TrimWarnings",
            [CSharpSyntaxTree.ParseText(source, parseOptions, "TrimScenario.cs")], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        CSharpGeneratorDriver.Create([generator.AsSourceGenerator()], parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        var diagnostics = output.WithAnalyzers([new TrimWarningAnalyzer(), suppressor],
                new CompilationWithAnalyzersOptions(new AnalyzerOptions([]), null, true, false, reportSuppressedDiagnostics: true))
            .GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult();
        return [.. diagnostics.Where(diagnostic => diagnostic.Id is "IL2026" or "IL3050")
            .Select(diagnostic => (diagnostic.Id, diagnostic.Location.GetLineSpan().StartLinePosition.Line, diagnostic.IsSuppressed))];
    }
}

// Passed to the compilation directly, never loaded as a compiler extension.
#pragma warning disable RS1001
sealed class TrimWarningAnalyzer : DiagnosticAnalyzer
#pragma warning restore RS1001
{
#pragma warning disable RS2008 // A stand-in for the SDK's own rules; nothing ships here.
    static readonly DiagnosticDescriptor Trim = new("IL2026", "Trim", "Requires unreferenced code", "Trimming", DiagnosticSeverity.Warning, true);
    static readonly DiagnosticDescriptor Aot = new("IL3050", "Aot", "Requires dynamic code", "AOT", DiagnosticSeverity.Warning, true);
#pragma warning restore RS2008

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Trim, Aot];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(operation =>
        {
            var invocation = (Microsoft.CodeAnalysis.Operations.IInvocationOperation)operation.Operation;

            if (invocation.TargetMethod.GetAttributes().Any(attribute => attribute.AttributeClass?.Name == "RequiresUnreferencedCodeAttribute"))
            {
                operation.ReportDiagnostic(Diagnostic.Create(Trim, operation.Operation.Syntax.GetLocation()));
                operation.ReportDiagnostic(Diagnostic.Create(Aot, operation.Operation.Syntax.GetLocation()));
            }
        }, OperationKind.Invocation);
    }
}
