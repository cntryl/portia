using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cntryl.Portia;

/// <summary>Discovers the Portia JSON serializer contexts declared in, or exported to, a compilation.</summary>
static class JsonContextDiscovery
{
    static readonly ConditionalWeakTable<IAssemblySymbol, DiscoveredJsonContext[]> ReferencedByAssembly = new();

    public static IncrementalValueProvider<ImmutableArray<DiscoveredJsonContext>> DeclaredContexts(
        IncrementalGeneratorInitializationContext context) =>
        context.SyntaxProvider.ForAttributeWithMetadataName("Cntryl.Portia.PortiaJsonContextAttribute",
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) => JsonContextModel((INamedTypeSymbol)ctx.TargetSymbol))
            .Where(static model => model is not null)
            .Select(static (model, _) => model!)
            .Collect();

    public static IncrementalValueProvider<ImmutableArray<DiscoveredJsonContext>> ReferencedContexts(
        IncrementalGeneratorInitializationContext context) =>
        context.CompilationProvider.Select(static (compilation, _) => ReferencedJsonContexts(compilation))
            // A compilation edit creates a new array even when its referenced factories did not change.
            .WithComparer(ContextsComparer.Instance)
            .WithTrackingName("PortiaReferencedJsonContexts");

    // A context with roots gets its metadata from the factory JsonRootMarkerGenerator emits beside it. Building
    // the body here as well walked the whole contract graph in every project, registering or not, and
    // doubled the generated metadata in those that register.
    static DiscoveredJsonContext? JsonContextModel(INamedTypeSymbol symbol) =>
        JsonContextShape.UnsupportedReason(symbol) is null
            ? new(symbol.ToDisplayString(), Type(symbol),
                symbol.GetAttributes().Any(attribute =>
                    attribute.AttributeClass is { } type &&
                    SymbolNames.Is(type, "System.Text.Json.Serialization.JsonSerializableAttribute") &&
                    attribute.ConstructorArguments.FirstOrDefault().Value is ITypeSymbol)
                    ? "global::Cntryl.Portia.Generated." + JsonContextShape.FactoryName(symbol) + ".GetMetadata"
                    : "null")
            : null;

    static ImmutableArray<DiscoveredJsonContext> ReferencedJsonContexts(Compilation compilation)
    {
        var contexts = ImmutableArray.CreateBuilder<DiscoveredJsonContext>();

        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols)
            contexts.AddRange(ReferencedByAssembly.GetValue(assembly, AssemblyContexts));

        return contexts.ToImmutable();
    }

    static DiscoveredJsonContext[] AssemblyContexts(IAssemblySymbol assembly)
    {
        var contexts = new List<DiscoveredJsonContext>();
        var factories = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);

        foreach (var attribute in assembly.GetAttributes())
        {
            if (attribute.AttributeClass is { } attributeType
                && SymbolNames.Is(attributeType, "Cntryl.Portia.PortiaJsonRootAttribute")
                && attribute.ConstructorArguments.Length > 2
                && attribute.ConstructorArguments[2].Value is INamedTypeSymbol factory
                && factories.Add(factory))
            {
                contexts.Add(new DiscoveredJsonContext(factory.ToDisplayString(), Type(factory) + ".Create",
                    factory.GetMembers("GetMetadata").Length > 0 ? Type(factory) + ".GetMetadata" : "null"));
            }
        }


        return [.. contexts];
    }

    static string Type(ITypeSymbol symbol) => symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    sealed class ContextsComparer : IEqualityComparer<ImmutableArray<DiscoveredJsonContext>>
    {
        internal static readonly ContextsComparer Instance = new();

        public bool Equals(ImmutableArray<DiscoveredJsonContext> x, ImmutableArray<DiscoveredJsonContext> y) =>
            x.IsDefault == y.IsDefault && (x.IsDefault || x.SequenceEqual(y));

        public int GetHashCode(ImmutableArray<DiscoveredJsonContext> contexts)
        {
            var hash = 17;

            if (!contexts.IsDefault)
            {
                foreach (var context in contexts)
                    hash = unchecked(hash * 31 + context.GetHashCode());
            }


            return hash;
        }
    }
}

sealed record DiscoveredJsonContext(string DisplayName, string TypeName, string Descriptions);
