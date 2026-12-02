using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Cntryl.Portia;

/// <summary>Checks write dependencies on read-only handlers and read-only declarations on HTTP GET mappings.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ReadOnlyRequestAnalyzer : DiagnosticAnalyzer
{
    static readonly DiagnosticDescriptor Dependency = new("PORTIA034", "Read-only request handler has a write dependency",
        "Read-only request handler '{0}' depends on '{1}'", "Portia", DiagnosticSeverity.Error, true);

    static readonly DiagnosticDescriptor GetMapping = new("PORTIA035", "GET mapping requires a read-only request",
        "Request '{0}' mapped by '{1}' must implement IReadOnlyRequest or declare [AllowGetSideEffects]", "Portia",
        DiagnosticSeverity.Error, true);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [Dependency, GetMapping];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var compilation = start.Compilation;

            if (compilation.GetTypeByMetadataName("Cntryl.Portia.IReadOnlyRequest") is not { } marker)
                return;

            var handlers = new[]
            {
                compilation.GetTypeByMetadataName("Cntryl.Portia.IRequestHandler`1"),
                compilation.GetTypeByMetadataName("Cntryl.Portia.IRequestHandler`2"),
                compilation.GetTypeByMetadataName("Cntryl.Portia.IStreamRequestHandler`2")
            };
            var dependencies = new[]
            {
                compilation.GetTypeByMetadataName("Cntryl.Portia.IAggregateExecutor"),
                compilation.GetTypeByMetadataName("Cntryl.Portia.IRequestBus")
            };
            start.RegisterSymbolAction(symbol => AnalyzeHandler(symbol, marker, handlers, dependencies), SymbolKind.NamedType);

            if (compilation.GetTypeByMetadataName("Cntryl.Portia.PortiaEndpointRouteBuilderExtensions") is { } mappings &&
                compilation.GetTypeByMetadataName("Cntryl.Portia.AllowGetSideEffectsAttribute") is { } optOut)
            {
                start.RegisterOperationAction(operation => AnalyzeMapping(operation, marker, mappings, optOut),
                    OperationKind.Invocation, OperationKind.MethodReference);
            }
        });
    }

    static void AnalyzeHandler(
        SymbolAnalysisContext context,
        INamedTypeSymbol marker,
        INamedTypeSymbol?[] handlers,
        INamedTypeSymbol?[] dependencies
    )
    {
        var type = (INamedTypeSymbol)context.Symbol;

        if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct) ||
            !type.AllInterfaces.Any(handler =>
                handlers.Any(definition => SymbolEqualityComparer.Default.Equals(handler.OriginalDefinition, definition)) &&
                Implements(handler.TypeArguments[0], marker)))
            return;

        var memberTypes = new List<ITypeSymbol>();

        for (var declaring = type; declaring is not null; declaring = declaring.BaseType)
        {
            foreach (var member in declaring.GetMembers())
            {
                switch (member)
                {
                    case IFieldSymbol field:
                        memberTypes.Add(field.Type);
                        break;
                    case IPropertySymbol property:
                        memberTypes.Add(property.Type);
                        memberTypes.AddRange(property.Parameters.Select(parameter => parameter.Type));
                        break;
                    case IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.Ordinary } method:
                        memberTypes.AddRange(method.Parameters.Select(parameter => parameter.Type));
                        break;
                }
            }
        }

        foreach (var dependency in dependencies)
        {
            if (dependency is not null && memberTypes.Any(member => Implements(member, dependency)))
            {
                context.ReportDiagnostic(Diagnostic.Create(Dependency, type.Locations.FirstOrDefault(location => location.IsInSource),
                    type.Name, dependency.Name));
            }
        }
    }

    static void AnalyzeMapping(
        OperationAnalysisContext context,
        INamedTypeSymbol marker,
        INamedTypeSymbol mappings,
        INamedTypeSymbol optOut
    )
    {
        var method = context.Operation switch
        {
            IInvocationOperation invocation => invocation.TargetMethod,
            IMethodReferenceOperation reference => reference.Method,
            _ => null
        };

        if (method is not { Name: "MapPortiaGet" or "MapPortiaGetStream" or "MapPortiaGetSse", TypeArguments.Length: > 0 } ||
            !SymbolEqualityComparer.Default.Equals(method.ContainingType, mappings))
            return;

        var request = method.TypeArguments[0];

        if (request.TypeKind == TypeKind.Error || Implements(request, marker) ||
            request.GetAttributes().Any(attribute => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, optOut)))
            return;

        context.ReportDiagnostic(Diagnostic.Create(GetMapping, context.Operation.Syntax.GetLocation(), request.Name, method.Name));
    }

    static bool Implements(ITypeSymbol type, INamedTypeSymbol contract) =>
        SymbolEqualityComparer.Default.Equals(type, contract) ||
        type.AllInterfaces.Any(iface => SymbolEqualityComparer.Default.Equals(iface, contract));
}
