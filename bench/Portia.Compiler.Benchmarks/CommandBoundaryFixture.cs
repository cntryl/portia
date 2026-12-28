using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cntryl.Portia.Compiler.Benchmarks;

sealed partial class BenchmarkCase
{
    static readonly string[] CommandBoundaryFindings =
        ["PORTIA218", "PORTIA219", "PORTIA220", "PORTIA221", "PORTIA222", "PORTIA223", "PORTIA224", "PORTIA225"];

    static async Task<BenchmarkCase> PrepareCommandBoundariesAsync(CaseSpec spec, string size, CancellationToken ct)
    {
        var input = CommandBoundaryInput(spec, size, ct);
        var options = new CompilationWithAnalyzersOptions(new AnalyzerOptions([], new FixtureOptions("Core", commandBoundaries: true)),
            null, concurrentAnalysis: true, logAnalyzerExecutionTime: false, reportSuppressedDiagnostics: false);
        var analyzer = new ApplicationBoundaryAnalyzer();

        if (input.Original is { } original)
            _ = await original.WithAnalyzers([analyzer], options).GetAnalyzerDiagnosticsAsync(ct).ConfigureAwait(false);

        ImmutableArray<Diagnostic> diagnostics = [];
        return new BenchmarkCase(async () =>
        {
            diagnostics = await input.Compilation.WithAnalyzers([analyzer], options).GetAnalyzerDiagnosticsAsync(ct)
                .ConfigureAwait(false);
        }, () =>
        {
            var errors = input.Compilation.GetDiagnostics(ct).Where(item => item.Severity == DiagnosticSeverity.Error);
            var actual = diagnostics.Select(item => item.Id).Order(StringComparer.Ordinal);
            var expected = spec.Operation switch
            {
                "command-boundaries-findings" => CommandBoundaryFindings,
                "command-boundaries-conditional-findings" => Enumerable.Repeat("PORTIA224", input.Handlers / 2)
                    .Concat(Enumerable.Repeat("PORTIA225", input.Handlers / 2)),
                _ => Array.Empty<string>()
            };

            if (errors.Any() || !actual.SequenceEqual(expected))
                throw new InvalidOperationException(string.Join("\n", errors.Concat(diagnostics)));

            return Task.FromResult(new Evidence(CompilerHost.Hash(string.Join("\n", DiagnosticKeys(diagnostics))),
                input.Compilation.SyntaxTrees.Length, 0, diagnostics.Length, "Command boundaries, " + size + ", " + spec.Operation));
        });
    }

    internal static string CommandBoundaryInputHash(CaseSpec spec, string size)
    {
        var (compilation, original, _) = CommandBoundaryInput(spec, size, default);
        return CompilerHost.Hash(string.Join("\n", (original?.SyntaxTrees ?? []).Concat(compilation.SyntaxTrees)
            .Select(tree => tree.FilePath + "|" + tree.GetText())));
    }

    static (CSharpCompilation Compilation, CSharpCompilation? Original, int Handlers) CommandBoundaryInput(CaseSpec spec, string size, CancellationToken ct)
    {
        var handlers = size switch
        {
            "minimal" => 50,
            "small" => 200,
            "standard" => 500,
            "large" => 1000,
            _ => throw new ArgumentOutOfRangeException(nameof(size))
        };
        const string first = "await operations.Update(new Order(), context, ct)";
        const string second = "await operations.Update(new Draft(), context, ct)";
        const string conditional = "await executor.ExecuteAsync(new Order(), o => AggregateOutcome.CommitOnSuccess(o.Confirm(1)), context, ct)";
        const string conditionalDraft = "await executor.ExecuteAsync(new Draft(), d => AggregateOutcome.CommitOnSuccess(d.Confirm(1)), context, ct)";
        var commands = string.Join("\n", Enumerable.Range(0, handlers).Select(index => $"public sealed record Change{index}(bool First) : IRequest;"));
        var trees = new List<SyntaxTree>
        {
            Parse("Work/Commands/Changes.cs", "using Cntryl.Portia; namespace Bench.Core.Features.Work.Commands;\n" + commands),
            Parse("Work/Aggregates/Order.cs", AggregateSource("Work", "Order")),
            Parse("Work/Aggregates/Draft.cs", AggregateSource("Work", "Draft")),
            Parse("Other/Aggregates/Stock.cs", AggregateSource("Other", "Stock")),
            Parse("Work/Execution/Writes.cs", """
                using Cntryl.Portia;
                using System.Threading;
                using System.Threading.Tasks;
                using Bench.Core.Features.Work.Aggregates;
                namespace Bench.Core.Features.Work.Execution;
                public sealed class Writes(IAggregateExecutor executor)
                {
                    public ValueTask<Result> Update(Order order, IExecutionContext context, CancellationToken ct) =>
                        executor.ExecuteAsync(order, value => AggregateOutcome.Commit(value.Confirm(1)), context, ct);
                    public ValueTask<Result> Update(Draft draft, IExecutionContext context, CancellationToken ct) =>
                        executor.ExecuteAsync(draft, value => AggregateOutcome.Commit(value.Confirm(1)), context, ct);
                }
                """)
        };

        const string imports = """
            using Cntryl.Portia;
            using System.Threading;
            using System.Threading.Tasks;
            using Bench.Core.Features.Work.Commands;
            using Bench.Core.Features.Work.Aggregates;
            using Bench.Core.Features.Other.Aggregates;
            using Bench.Core.Features.Work.Execution;
            namespace Bench.Core.Features.Work.Handlers;
            """;
        SyntaxTree? edited = null;

        for (var index = 0; index < handlers; index++)
        {
            var body = index % 4 == 0 ? $"if (context.Request.First) return {first}; return {second};" : $"return {first};";

            if (index == 0 && spec.Operation == "command-boundaries-findings")
            {
                body = $"""
                    _ = events.ReadAsync(default(EventStreamAddress), 0, ct);
                    _ = await requests.SendAsync(new Change1(false), context, ct).ConfigureAwait(false);
                    {first};
                    return await executor.ExecuteAsync(new Stock(), stock => AggregateOutcome.Commit(stock.Confirm(1)), context, ct);
                    """;
            }

            if (index == 1 && spec.Operation == "command-boundaries-findings")
                body = "foreach (var id in new[] { 1, 2 }) await writer.SaveAsync(new Order(), context, ct); return Result.Success;";

            if (spec.Operation == "command-boundaries-conditional")
            {
                body = (index % 4) switch
                {
                    0 => $"var result = {conditional}; if (result.IsSuccess) return result; return {second};",
                    1 => $"foreach (var id in new[] {{ 1, 2 }}) {{ var result = {conditional}; if (result.IsSuccess) return result; }} return Result.Success;",
                    2 => $"if (context.Request.First) return {conditional}; return {second};",
                    _ => $"return {conditional};"
                };
            }

            if (spec.Operation == "command-boundaries-conditional-findings" || spec.Operation == "command-boundaries-findings" && index is 2 or 3)
            {
                body = index % 2 == 0
                    ? $"var result = {conditional}; if (!result.IsSuccess) return result; return {(index % 4 == 0 ? second : conditionalDraft)};"
                    : $"foreach (var id in new[] {{ 1, 2 }}) {{ var result = {conditional}; if (!result.IsSuccess) return result; }} return Result.Success;";
            }

            var source = imports + "\n" + $$"""
                public sealed class Change{{index}}Handler(Writes operations, IDomainEventReader events, IAggregateExecutor executor,
                    IRequestBus requests, IAggregateWriter writer) : IRequestHandler<Change{{index}}>
                {
                    public async ValueTask<Result> HandleAsync(IRequestContext<Change{{index}}> context, CancellationToken ct)
                    {
                        {{body}}
                    }
                }
                public static class Unrelated{{index}}
                {
                    public static int Compute(int value) => Twice(Twice(value) + 1);
                    static int Twice(int value) => 2 * value;
                }
                """;
            var path = $"Work/Handlers/Change{index}Handler.cs";
            trees.Add(Parse(path, source));

            if (index == 0 && spec.Operation == "command-boundaries-handler-edit")
                edited = Parse(path, source.Replace("context.Request.First", "!context.Request.First", StringComparison.Ordinal));
        }

        var compilation = CSharpCompilation.Create("Bench.Core", trees, ApplicationFixture.References("Core"),
            CompilerHost.CompilationOptions);

        if (edited is not null)
            return (compilation.ReplaceSyntaxTree(trees[5], edited), compilation, handlers);

        if (spec.Operation == "command-boundaries-helper-edit")
        {
            var helper = Parse("Work/Execution/Writes.cs", trees[4].GetText(ct).ToString()
                .Replace("Confirm(1)", "Confirm(2)", StringComparison.Ordinal));
            return (compilation.ReplaceSyntaxTree(trees[4], helper), compilation, handlers);
        }

        return (compilation, null, handlers);

        SyntaxTree Parse(string path, string source) => CSharpSyntaxTree.ParseText(source, CompilerHost.ParseOptions,
            "/benchmark/Bench.Core/Features/" + path, cancellationToken: ct);

        static string AggregateSource(string feature, string name) => $$"""
            using Cntryl.Portia;
            namespace Bench.Core.Features.{{feature}}.Aggregates;
            public sealed class {{name}}() : Aggregate(Uuid.Empty, new EventStreamAddress("bench", "commands", "{{name}}"))
            {
                public Result Confirm(int revision) => Result.Success;
            }
            """;
    }
}
