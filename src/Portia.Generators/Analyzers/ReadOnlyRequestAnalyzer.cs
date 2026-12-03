using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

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

            var mappings = compilation.GetTypeByMetadataName("Cntryl.Portia.PortiaEndpointRouteBuilderExtensions");
            var optOut = compilation.GetTypeByMetadataName("Cntryl.Portia.AllowGetSideEffectsAttribute");
            var builder = compilation.GetTypeByMetadataName("Cntryl.Portia.PortiaBuilder");

            if (mappings is not null || builder is not null)
            {
                start.RegisterSyntaxNodeAction(node => AnalyzeCallSite(node, marker, handlers, dependencies, mappings, optOut, builder),
                    SyntaxKind.GenericName);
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

        if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct) || !HandlesReadOnly(type, marker, handlers))
            return;

        var location = type.Locations.FirstOrDefault(location => location.IsInSource);

        foreach (var dependency in WriteDependencies(type, dependencies))
            context.ReportDiagnostic(Diagnostic.Create(Dependency, location, type.Name, dependency.Name));
    }

    static IEnumerable<INamedTypeSymbol> WriteDependencies(INamedTypeSymbol type, INamedTypeSymbol?[] dependencies)
    {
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
                    case IMethodSymbol method when method.MethodKind == MethodKind.Ordinary ||
                                                   (method.MethodKind == MethodKind.Constructor && ReferenceEquals(declaring, type)):
                        memberTypes.AddRange(method.Parameters.Select(parameter => parameter.Type));
                        break;
                }
            }
        }

        foreach (var dependency in dependencies)
        {
            if (dependency is not null && memberTypes.Any(member => Implements(member, dependency)))
            {
                yield return dependency;
            }
        }
    }

    static void AnalyzeCallSite(
        SyntaxNodeAnalysisContext context,
        INamedTypeSymbol marker,
        INamedTypeSymbol?[] handlers,
        INamedTypeSymbol?[] dependencies,
        INamedTypeSymbol? mappings,
        INamedTypeSymbol? optOut,
        INamedTypeSymbol? builder
    )
    {
        var name = (GenericNameSyntax)context.Node;

        // Filter by name before binding to avoid inspecting unrelated calls and types.
        if (name.Identifier.ValueText is not ("MapPortiaGet" or "MapPortiaGetStream" or "MapPortiaGetSse" or "AddRequestHandler"))
            return;

        if (context.SemanticModel.GetSymbolInfo(name, context.CancellationToken).Symbol is not IMethodSymbol { TypeArguments.Length: > 0 } method)
            return;

        var argument = method.TypeArguments[0];

        if (method.Name == "AddRequestHandler" && SymbolEqualityComparer.Default.Equals(method.ContainingType, builder))
        {
            if (argument is INamedTypeSymbol { IsGenericType: true } handler && HandlesReadOnly(handler, marker, handlers))
            {
                var definition = handler.OriginalDefinition;
                var declared = definition.Locations.Any(location => location.IsInSource) && HandlesReadOnly(definition, marker, handlers)
                    ? WriteDependencies(definition, dependencies)
                    : [];

                foreach (var dependency in WriteDependencies(handler, dependencies).Except<INamedTypeSymbol>(declared, SymbolEqualityComparer.Default))
                    context.ReportDiagnostic(Diagnostic.Create(Dependency, name.GetLocation(), handler.Name, dependency.Name));
            }

            return;
        }

        if (!SymbolEqualityComparer.Default.Equals(method.ContainingType, mappings) || argument.TypeKind == TypeKind.Error ||
            Implements(argument, marker) || argument.GetAttributes().Any(attribute =>
                SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, optOut)))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(GetMapping, name.GetLocation(), argument.Name, method.Name));
    }

    static bool HandlesReadOnly(INamedTypeSymbol type, INamedTypeSymbol marker, INamedTypeSymbol?[] handlers) =>
        type.AllInterfaces.Any(handler =>
            handlers.Any(definition => SymbolEqualityComparer.Default.Equals(handler.OriginalDefinition, definition)) &&
            Implements(handler.TypeArguments[0], marker));

    static bool Implements(ITypeSymbol type, INamedTypeSymbol contract) =>
        SymbolEqualityComparer.Default.Equals(type, contract) ||
        type.AllInterfaces.Any(iface => SymbolEqualityComparer.Default.Equals(iface, contract));
}
