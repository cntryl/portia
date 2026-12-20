using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Cntryl.Portia.Compiler.Benchmarks;

sealed partial class BenchmarkCase
{
    static BenchmarkCase PrepareAnalyzerScenario(CaseSpec spec, string size, CancellationToken ct)
    {
        var active = spec.Operation == "active";
        var inputs = AnalyzerInputs(size, active);
        var keyword = spec.Component is "all" or "keyword-producer" or nameof(FeatureNamespaceKeywordSuppressor);
        var trim = spec.Component is "all" or "trim-producer" or nameof(JsonCallSuppressor);
        Diagnostic[] diagnostics = [];
        return new BenchmarkCase(async () =>
        {
            var results = new List<Diagnostic>();

            foreach (var (role, compilation) in inputs)
            {
                if (spec.Component == "compiler")
                {
                    results.AddRange(compilation.GetDiagnostics(ct));
                    continue;
                }

                var analyzers = new List<DiagnosticAnalyzer>();

                if (spec.Component == "all" || CompilerHost.Analyzers.Any(type => type.Name == spec.Component))
                    analyzers.AddRange(CompilerHost.CreateAnalyzers(spec.Component));

                if (role == "Core" && keyword)
                    analyzers.Add(new KeywordWarningProducer());

                if (role == "Core" && trim)
                    analyzers.Add(new TrimWarningProducer());

                if (spec.Component == "all" || CompilerHost.Suppressors.Any(type => type.Name == spec.Component))
                {
                    analyzers.AddRange(CompilerHost.Suppressors
                        .Where(type => spec.Component == "all" || type.Name == spec.Component)
                        .Select(type => (DiagnosticAnalyzer)Activator.CreateInstance(type)!));
                }

                if (analyzers.Count == 0)
                    continue;

                var options = new CompilationWithAnalyzersOptions(
                    new AnalyzerOptions([], new FixtureOptions(role)), null,
                    concurrentAnalysis: true, logAnalyzerExecutionTime: false, reportSuppressedDiagnostics: true);
                results.AddRange(await compilation.WithAnalyzers([.. analyzers], options)
                    .GetAnalyzerDiagnosticsAsync(ct).ConfigureAwait(false));
            }

            diagnostics = results.Where(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning
                || diagnostic.Id is "PORTIA108" or "PORTIA212").ToArray();
        }, () =>
        {
            var expected = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [nameof(ApplicationStructureAnalyzer)] = "PORTIA200",
                [nameof(ApplicationBoundaryAnalyzer)] = "PORTIA214",
                [nameof(ApplicationLayoutBoundaryAnalyzer)] = "PORTIA211",
                [nameof(ApplicationContractAnalyzer)] = "PORTIA209",
                [nameof(ComponentPracticeAnalyzer)] = "PORTIA102",
                [nameof(AggregateOnHandlerAnalyzer)] = "PORTIA108",
                [nameof(ReadOnlyRequestAnalyzer)] = "PORTIA034"
            };

            foreach (var (component, id) in expected)
            {
                if ((spec.Component == "all" || spec.Component == component)
                    && diagnostics.Any(diagnostic => diagnostic.Id == id) != active)
                {
                    throw new InvalidOperationException($"{spec.Id} expected {id} activation={active}.");
                }
            }

            ExpectWarning("CA1716", keyword, nameof(FeatureNamespaceKeywordSuppressor));
            ExpectWarning("IL2026", trim, nameof(JsonCallSuppressor));
            ExpectWarning("IL3050", trim, nameof(JsonCallSuppressor));

            var errors = inputs.SelectMany(input => input.Compilation.GetDiagnostics(ct))
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .Concat(diagnostics.Where(diagnostic => diagnostic.Id == "AD0001")).ToArray();

            if (errors.Length != 0 || !active && diagnostics.Any(diagnostic => diagnostic.Id.StartsWith("PORTIA", StringComparison.Ordinal)))
                throw new InvalidOperationException(string.Join("\n", diagnostics.Concat(errors)));

            return Task.FromResult(new Evidence(CompilerHost.Hash(string.Join("\n", DiagnosticKeys(diagnostics))),
                0, 0, diagnostics.Length, "equivalent Common/Core inputs; concurrent Roslyn callbacks; "
                + diagnostics.Count(diagnostic => diagnostic.IsSuppressed) + " suppressed"));

            void ExpectWarning(string id, bool produced, string suppressor)
            {
                var findings = diagnostics.Where(diagnostic => diagnostic.Id == id).ToArray();
                var suppressed = active && (spec.Component == "all" || spec.Component == suppressor);

                if (findings.Length != (produced ? active ? 2 : 1 : 0)
                    || findings.Count(diagnostic => diagnostic.IsSuppressed) != (suppressed ? 1 : 0)
                    || findings.Any(diagnostic => diagnostic.IsSuppressed
                        && !diagnostic.Location.SourceTree!.FilePath.Contains("/Features/Shared/", StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException($"{spec.Id} produced unexpected {id} suppression decisions: "
                        + string.Join("; ", DiagnosticKeys(findings)));
                }
            }
        });
    }

    internal static string AnalyzerInputHash(string size, bool active) => CompilerHost.Hash(string.Join("\n",
        AnalyzerInputs(size, active).SelectMany(input => input.Compilation.SyntaxTrees)
            .Select(tree => tree.FilePath + "|" + tree.GetText())));

    static (string Role, CSharpCompilation Compilation)[] AnalyzerInputs(string size, bool active)
    {
        var common = new List<SyntaxTree>();
        var core = new List<SyntaxTree>();
        Add(core, "Core", "Features/Work/Models/IOrdinaryOfT.cs",
            "namespace Bench.Core.Features.Work.Models; public interface IOrdinary<T> { T Value { get; } }");

        for (var i = 0; i < FixtureSize.Named(size).Unrelated; i++)
        {
            Add(core, "Core", $"Features/Work/Models/Ordinary{i}.cs",
                $"namespace Bench.Core.Features.Work.Models; public sealed record Ordinary{i}(int Value) : IOrdinary<int>;");
        }

        Add(core, "Core", "Features/Work/Serialization/Shared/Warnings.cs", """
            using System.Text.Json;
            namespace Bench.Core.Features.Work.Serialization.Shared;
            public static class Warnings { public static string Run() => JsonSerializer.Serialize(new { Text = "hi" }); }
            """);

        if (active)
        {
            Add(common, "Common", "Features/Work/Models/Unclassified.cs", """
                using Cntryl.Portia;
                namespace Bench.Common.Features.Work.Models;
                public sealed record Unclassified : IRequest { public bool Allows() => true; }
                """);
            Add(core, "Core", "Features/Work/Models/Controls.cs", """
                using System;
                using System.Threading;
                using System.Threading.Tasks;
                using Cntryl.Portia;
                namespace Bench.Core.Features.Work.Models;
                public sealed record ReadOnly : IRequest, IReadOnlyRequest;
                public sealed class ServiceAggregate(Uuid id, IServiceProvider services) : Aggregate(id, new EventStreamAddress("r", "a", id.ToString()))
                {
                    public IServiceProvider Services => services;
                }
                public sealed record ReplayEvent : DomainEvent;
                public sealed class ReplayAggregate : Aggregate
                {
                    public ReplayAggregate(Uuid id) : base(id, new EventStreamAddress("r", "replay", id.ToString()))
                    {
                        On<ReplayEvent>(_ => throw new InvalidOperationException());
                    }
                }
                public sealed class StubHandler : IRequestHandler<Bench.Core.Features.Work.Commands.Execute>
                {
                    public ValueTask<Result> HandleAsync(IRequestContext<Bench.Core.Features.Work.Commands.Execute> context, CancellationToken ct) => throw new NotImplementedException();
                }
                public sealed class ReadOnlyHandler(IAggregateExecutor executor) : IRequestHandler<ReadOnly>
                {
                    public IAggregateExecutor Executor => executor;
                    public ValueTask<Result> HandleAsync(IRequestContext<ReadOnly> context, CancellationToken ct) => ValueTask.FromResult(Result.Success);
                }
                """);
            Add(core, "Core", "Features/Work/Commands/Execute.cs", """
                using Cntryl.Portia;
                namespace Bench.Core.Features.Work.Commands;
                public sealed record Execute : IRequest;
                public static class ExecutePolicies
                {
                    public static void Add(PortiaBuilder builder) =>
                        builder.AddRequestActorPolicy<Execute>(RequestActorPolicy.System);
                }
                """);
            Add(core, "Core", "Features/Shared/Serialization/Scenario.cs", """
                using System.Text.Json;
                namespace Bench.Core.Features.Shared.Serialization;
                public sealed record Note(string Text);
                public static class Scenario { public static string Run() => JsonSerializer.Serialize(new Note("hi")); }
                """);
        }

        var shared = CSharpCompilation.Create("Bench.Common", common, ApplicationFixture.References("Common"), CompilerHost.CompilationOptions);
        return [("Common", shared), ("Core", CSharpCompilation.Create("Bench.Core", core,
            ApplicationFixture.References("Core").Append(shared.ToMetadataReference()), CompilerHost.CompilationOptions))];

        static void Add(List<SyntaxTree> trees, string role, string path, string source) =>
            trees.Add(CSharpSyntaxTree.ParseText(source, CompilerHost.ParseOptions, "/benchmark/Bench." + role + "/" + path));
    }

    // Deterministic producers preserve the diagnostic IDs, locations and inputs consumed by the suppressors.
#pragma warning disable RS1001, RS1029, RS2008 // Fixture analyzers passed directly to Roslyn, with the producers' diagnostic IDs.
    sealed class KeywordWarningProducer : DiagnosticAnalyzer
    {
        static readonly DiagnosticDescriptor Keyword = new("CA1716", "Reserved keyword", "Namespace contains 'Shared'",
            "Naming", DiagnosticSeverity.Warning, true);

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Keyword];

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterSyntaxTreeAction(tree =>
            {
                foreach (var declaration in tree.Tree.GetRoot(tree.CancellationToken).DescendantNodes()
                             .OfType<BaseNamespaceDeclarationSyntax>())
                {
                    foreach (var name in declaration.Name.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
                                 .Where(name => name.Identifier.ValueText == "Shared"))
                    {
                        tree.ReportDiagnostic(Diagnostic.Create(Keyword, name.GetLocation()));
                    }
                }
            });
        }
    }

    sealed class TrimWarningProducer : DiagnosticAnalyzer
    {
        static readonly DiagnosticDescriptor Trim = new("IL2026", "Trim", "Requires unreferenced code",
            "Trimming", DiagnosticSeverity.Warning, true);
        static readonly DiagnosticDescriptor Aot = new("IL3050", "AOT", "Requires dynamic code",
            "AOT", DiagnosticSeverity.Warning, true);

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Trim, Aot];

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterOperationAction(operation =>
            {
                var invocation = (IInvocationOperation)operation.Operation;

                foreach (var attribute in invocation.TargetMethod.GetAttributes())
                {
                    var descriptor = attribute.AttributeClass?.Name switch
                    {
                        "RequiresUnreferencedCodeAttribute" => Trim,
                        "RequiresDynamicCodeAttribute" => Aot,
                        _ => null
                    };

                    if (descriptor is not null)
                        operation.ReportDiagnostic(Diagnostic.Create(descriptor, invocation.Syntax.GetLocation()));
                }
            }, OperationKind.Invocation);
        }
    }
#pragma warning restore RS1001, RS1029, RS2008
}
