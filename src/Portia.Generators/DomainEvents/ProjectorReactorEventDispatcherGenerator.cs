using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cntryl.Portia;

/// <summary>
///     Generates ordered, typed event and batch dispatch for projectors and reactors. The dispatch is a static
///     delegate registered in a module initializer; Portia wraps it in its own internal projector or reactor,
///     so application types never subclass a Portia base.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class ProjectorReactorEventDispatcherGenerator : IIncrementalGenerator
{
    static readonly DiagnosticDescriptor AmbiguousHandlerMode = new("PORTIA028", "Ambiguous event handler mode",
        "Processor '{0}' selects both single and batch handling for event '{1}'",
        "Portia", DiagnosticSeverity.Error, true);

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var processors = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is ClassDeclarationSyntax && SyntaxFilters.HasBaseListOrPartial(node),
            static (ctx, ct) => GetProcessor(ctx, ct)).Where(static item => item is not null);
        context.RegisterSourceOutput(processors, static (ctx, item) => ReportDiagnostics(ctx, item!));
        var implementations = processors.Where(static processor => IsValid(processor!))
            .Select(static (processor, _) => processor!.WithoutLocation())
            .WithTrackingName("PortiaProcessorImplementations");
        context.RegisterSourceOutput(implementations, static (ctx, processor) => Generate(ctx, processor));
    }

    static Processor? GetProcessor(GeneratorSyntaxContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var declaration = (ClassDeclarationSyntax)context.Node;

        if (context.SemanticModel.GetDeclaredSymbol(declaration, ct) is not INamedTypeSymbol symbol ||
            symbol.IsAbstract ||
            !IsFirstDeclaration(symbol, declaration))
        {
            return null;
        }


        var projector = symbol.AllInterfaces.Any(i => SymbolNames.Is(i, "Cntryl.Portia.IProjector"));

        if (!projector && !symbol.AllInterfaces.Any(i => SymbolNames.Is(i, "Cntryl.Portia.IReactor")))
            return null;


        var singleName = projector ? "IProjectorHandler" : "IReactorHandler";
        var batchName = projector ? "IBatchProjectorHandler" : "IBatchReactorHandler";
        var handlers = symbol.AllInterfaces.Where(i => SymbolNames.IsInNamespace(i, "Cntryl.Portia")
                                                       && i.TypeArguments.Length == 1 &&
                                                       (i.Name == singleName || i.Name == batchName))
            .OrderByDescending(i => GetInheritanceDepth(i.TypeArguments[0]))
            .ThenBy(i => i.TypeArguments[0].ToDisplayString(), StringComparer.Ordinal)
            .Select(i => new Handler(i.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                i.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
                i.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat), i.Name == batchName)).ToArray();
        return handlers.Length == 0
            ? null
            : new Processor(symbol.Name, symbol.ToDisplayString(),
                symbol.ContainingNamespace.IsGlobalNamespace ? null : symbol.ContainingNamespace.ToDisplayString(),
                GeneratedTypeShape.HintName(symbol),
                DiagnosticLocation.From(symbol.Locations.FirstOrDefault()),
                GeneratedTypeShape.UnsupportedReason(symbol), projector, handlers);
    }

    static void ReportDiagnostics(SourceProductionContext context, Processor processor)
    {
        if (processor.UnsupportedReason is { } unsupportedReason)
        {
            context.ReportDiagnostic(Diagnostic.Create(GeneratedTypeShape.Unsupported,
                processor.Location.ToLocation(), processor.DisplayName, unsupportedReason));
            return;
        }

        var ambiguousEvent = processor.Handlers.GroupBy(h => h.Type).FirstOrDefault(g => g.Count() > 1);

        if (ambiguousEvent is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(AmbiguousHandlerMode, processor.Location.ToLocation(),
                processor.Name, ambiguousEvent.First().DisplayType));
        }
    }

    static bool IsValid(Processor processor) => processor.UnsupportedReason is null
                                                && !processor.Handlers
                                                    .GroupBy(handler => handler.Type)
                                                    .Any(group => group.Count() > 1);

    static void Generate(SourceProductionContext context, Processor processor)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        var source = new StringBuilder("// <auto-generated />\n#nullable enable\n");

        if (processor.Namespace is not null)
            _ = source.Append("namespace ").Append(processor.Namespace).Append(";\n");

        var target = "global::" + processor.DisplayName;
        var adapter = processor.HintName + "_PortiaDispatch";
        var role = processor.Projector ? "Projector" : "Reactor";
        var subscriptions = string.Join(", ", processor.Handlers.Select(handler =>
        {
            var description = SymbolDisplay.FormatLiteral(
                handler.DisplayType + (handler.Batch ? " [batch]" : " [single]"), true);
            return $"(typeof({handler.Type}), {description})";
        }));
        var batchRegistration = processor.Projector
            ? ""
            : (processor.Handlers.Any(handler => handler.Batch) ? "true" : "false") + ", ";
        Line(source, 0, $"internal static class {adapter}");
        Line(source, 0, "{");
        Line(source, 1, "[global::System.Runtime.CompilerServices.ModuleInitializer]");
        Line(source, 1,
            $"internal static void Register() => global::Cntryl.Portia.{role}Dispatch<{target}>.RegisterGenerated(Dispatch, {batchRegistration}{subscriptions});");
        _ = source.Append('\n');
        AppendDispatch(source, processor, target, context.CancellationToken);
        _ = source.Append('\n');

        if (processor.Handlers.Any(h => h.Batch))
            AppendKind(source, processor);
        else
            AppendDispatchOne(source, processor, target, context.CancellationToken);

        Line(source, 0, "}");
        GeneratedSource.Add(context, processor.HintName + ".EventDispatcher.g.cs", source.ToString());
    }

    static void AppendDispatchOne(StringBuilder source, Processor processor, string target, CancellationToken ct)
    {
        Line(source, 1, processor.Projector
            ? $"static global::System.Threading.Tasks.ValueTask<global::Cntryl.Portia.Result> DispatchOne({target} target, global::Cntryl.Portia.DomainEventRecord record, global::Cntryl.Portia.IProjectorContext context, global::System.Threading.CancellationToken ct)"
            : $"static global::System.Threading.Tasks.ValueTask<global::Cntryl.Portia.Result> DispatchOne({target} target, global::Cntryl.Portia.DomainEventRecord record, global::Cntryl.Portia.IExecutionContext execution, global::System.Threading.CancellationToken ct)");
        Line(source, 1, "{");
        Line(source, 2, "switch (record.Event)");
        Line(source, 2, "{");

        foreach (var handler in processor.Handlers)
        {
            ct.ThrowIfCancellationRequested();
            Line(source, 3, "case " + handler.Type + " typed:");
            AppendInvocation(source, 4, processor, handler, "return ", SingleContext(processor, handler, "typed"),
                ";");
        }


        Line(source, 3, "default:");
        Line(source, 4,
            "return global::System.Threading.Tasks.ValueTask.FromResult(global::Cntryl.Portia.Result.Success);");
        Line(source, 2, "}");
        Line(source, 1, "}");
    }

    static void AppendKind(StringBuilder source, Processor processor)
    {
        Line(source, 1, "static int Kind(global::Cntryl.Portia.DomainEvent ev) => ev switch");
        Line(source, 1, "{");

        for (var i = 0; i < processor.Handlers.Length; i++)
        {
            _ = source.Append(' ', 8).Append(processor.Handlers[i].Type).Append(" => ").Append(i)
                .Append(",\n");
        }

        Line(source, 2, "_ => -1");
        Line(source, 1, "};");
    }

    static void AppendDispatch(StringBuilder source, Processor processor, string target, CancellationToken ct)
    {
        var records = processor.Projector
            ? "global::System.Collections.Generic.IReadOnlyList<global::Cntryl.Portia.DomainEventRecord> records"
            : "global::System.Collections.Generic.IReadOnlyList<global::Cntryl.Portia.IReactorContext> records";
        var context = processor.Projector ? ", global::Cntryl.Portia.IProjectorContext context" : "";
        Line(source, 1,
            $"static async global::System.Threading.Tasks.ValueTask<global::Cntryl.Portia.Result> Dispatch({target} target, {records}{context}, global::System.Threading.CancellationToken ct)");
        Line(source, 1, "{");
        Line(source, 2, "var count = records.Count;");

        if (!processor.Handlers.Any(h => h.Batch))
        {
            Line(source, 2, "for (var i = 0; i < count; i++)");
            Line(source, 2, "{");

            if (!processor.Projector)
                Line(source, 3, "ct.ThrowIfCancellationRequested();");

            Line(source, 3, processor.Projector
                ? "var result = await DispatchOne(target, records[i], context, ct).ConfigureAwait(false);"
                : "var result = await DispatchOne(target, records[i].Source, records[i], ct).ConfigureAwait(false);");
            Line(source, 3, "if (!result.IsSuccess)");
            Line(source, 4, "return result;");
            Line(source, 2, "}");
            Line(source, 2, "return global::Cntryl.Portia.Result.Success;");
            Line(source, 1, "}");
            return;
        }

        Line(source, 2, "for (var i = 0; i < count;)");
        Line(source, 2, "{");
        Line(source, 3, "ct.ThrowIfCancellationRequested();");
        var ev = processor.Projector ? "records[i].Event" : "records[i].Source.Event";
        Line(source, 3, "switch (Kind(" + ev + "))");
        Line(source, 3, "{");

        for (var i = 0; i < processor.Handlers.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var handler = processor.Handlers[i];

            if (!handler.Batch)
            {
                Line(source, 4, $"case {i}:");
                Line(source, 4, "{");
                Line(source, 5, "var item = records[i++];");
                Line(source, 5, processor.Projector ? "var record = item;" : "var record = item.Source;");

                if (!processor.Projector)
                    Line(source, 5, "var execution = item;");

                AppendInvocation(source, 5, processor, handler, "var result = await ",
                    SingleContext(processor, handler, "(" + handler.Type + ")record.Event"), ".ConfigureAwait(false);");
                Line(source, 5, "if (!result.IsSuccess)");
                Line(source, 6, "return result;");
                Line(source, 5, "break;");
                Line(source, 4, "}");
                continue;
            }

            var type = processor.Projector
                ? "global::Cntryl.Portia.IProjectorContext<" + handler.Type + ">"
                : "global::Cntryl.Portia.IReactorContext<" + handler.Type + ">";
            _ = source.Append(' ', 16).Append("case ").Append(i).Append(":\n");
            Line(source, 4, "{");
            Line(source, 5, "var start = i++;");
            _ = source.Append(' ', 20).Append("while (i < count && Kind(")
                .Append(ev).Append(") == ").Append(i).Append(")\n");
            Line(source, 6, "i++;");
            Line(source, 5, "var batch = new " + type + "[i - start];");
            Line(source, 5, "for (var index = start; index < i; index++)");
            Line(source, 5, "{");
            Line(source, 6, "var item = records[index];");

            if (!processor.Projector)
                Line(source, 6, "var record = item.Source;");

            Line(source, 6, "batch[index - start] = " + (processor.Projector
                ? "new global::Cntryl.Portia.ProjectorContext<" + handler.Type + ">((" + handler.Type + ")item.Event, item, context);"
                : "new global::Cntryl.Portia.ReactorContext<" + handler.Type + ">((" + handler.Type + ")record.Event, record, item);"));
            Line(source, 5, "}");
            AppendInvocation(source, 5, processor, handler, "var result = await ", "batch", ".ConfigureAwait(false);");
            Line(source, 5, "if (!result.IsSuccess)");
            Line(source, 6, "return result;");
            Line(source, 5, "break;");
            Line(source, 4, "}");
        }


        Line(source, 4, "default:");
        Line(source, 5, "i++;");
        Line(source, 5, "break;");
        Line(source, 3, "}");
        Line(source, 2, "}");
        Line(source, 2, "return global::Cntryl.Portia.Result.Success;");
        Line(source, 1, "}");
    }

    static string SingleContext(Processor processor, Handler handler, string trigger) =>
        processor.Projector
            ? $"new global::Cntryl.Portia.ProjectorContext<{handler.Type}>({trigger}, record, context)"
            : $"new global::Cntryl.Portia.ReactorContext<{handler.Type}>({trigger}, record, execution)";

    static void AppendInvocation(
        StringBuilder source,
        int depth,
        Processor processor,
        Handler handler,
        string prefix,
        string context,
        string suffix
    )
    {
        _ = source.Append(' ', depth * 4).Append(prefix)
            .Append("global::Cntryl.Portia.ProcessingObservation.InvokeAsync(")
            .Append(SymbolDisplay.FormatLiteral(handler.InterfaceType, true))
            .Append(", ((global::Cntryl.Portia.I")
            .Append(handler.Batch ? "Batch" : "")
            .Append(processor.Projector ? "Projector" : "Reactor")
            .Append("Handler<").Append(handler.Type).Append(">)target), ")
            .Append(context).Append(", ct)").Append(suffix).Append('\n');
    }

    static bool IsFirstDeclaration(INamedTypeSymbol symbol, ClassDeclarationSyntax declaration) =>
        symbol.DeclaringSyntaxReferences[0].SyntaxTree == declaration.SyntaxTree
        && symbol.DeclaringSyntaxReferences[0].Span == declaration.Span;

    static void Line(StringBuilder source, int depth, string text) =>
        source.Append(' ', depth * 4).Append(text).Append('\n');

    /// <summary>
    ///     Counts the number of base types between <paramref name="symbol" /> and <see cref="object" />,
    ///     used to order generated switch cases from most to least derived so a subtype's case is never
    ///     shadowed by an ancestor's case.
    /// </summary>
    static int GetInheritanceDepth(ITypeSymbol? symbol)
    {
        var depth = 0;

        for (var current = symbol?.BaseType; current is not null; current = current.BaseType)
            depth++;

        return depth;
    }

    sealed record Handler(string Type, string DisplayType, string InterfaceType, bool Batch);

    sealed class Processor(
        string name,
        string displayName,
        string? @namespace,
        string hintName,
        DiagnosticLocation location,
        string? unsupportedReason,
        bool projector,
        Handler[] handlers) : IEquatable<Processor>
    {
        public string Name { get; } = name;
        public string DisplayName { get; } = displayName;
        public string? Namespace { get; } = @namespace;
        public string HintName { get; } = hintName;
        public DiagnosticLocation Location { get; } = location;
        public string? UnsupportedReason { get; } = unsupportedReason;
        public bool Projector { get; } = projector;
        public Handler[] Handlers { get; } = handlers;

        public Processor WithoutLocation() => new(Name, DisplayName, Namespace, HintName,
            default, UnsupportedReason, Projector, Handlers);

        public bool Equals(Processor? other) => other is not null && Name == other.Name &&
                                                DisplayName == other.DisplayName && Namespace == other.Namespace &&
                                                HintName == other.HintName &&
                                                Location.Equals(other.Location) &&
                                                UnsupportedReason == other.UnsupportedReason &&
                                                Projector == other.Projector &&
                                                Handlers.SequenceEqual(other.Handlers);

        public override bool Equals(object? obj) => Equals(obj as Processor);
        public override int GetHashCode() => (Name, DisplayName, Namespace, HintName).GetHashCode();
    }
}
