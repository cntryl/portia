using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;

namespace Cntryl.Portia;

// What a referenced assembly exposes as a Core layer. Metadata assembly symbols are shared by the compilations of a
// project while its references are unchanged, so each one is walked once; only type names are kept.
static class CoreLayers
{
    const string LayerCompositionPrefix = "Portia.LayerComposition:";
    static readonly ConditionalWeakTable<IAssemblySymbol, string[]> HostingByAssembly = new();
    static readonly ConditionalWeakTable<IAssemblySymbol, Dictionary<string, (string Assembly, string Type)[]>>
        CompositionByAssembly = new();

    // The public static {Layer}HostingExtensions classes in a Hosting namespace beside a Features namespace: the
    // shape of a Core layer. Only assemblies built against Portia are walked. Sorted, for a stable message.
    public static string[] HostingClasses(IAssemblySymbol assembly) => HostingByAssembly.GetValue(assembly, Read);

    public static string MetadataName(INamedTypeSymbol type) =>
        type.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    public static string? MethodMetadataName(IMethodSymbol method)
    {
        method = (method.ReducedFrom ?? method).OriginalDefinition;
        return method.MethodKind == MethodKind.LocalFunction && method.ContainingSymbol is IMethodSymbol owner
            ? MethodMetadataName(owner) + "|local:" + method.Name + "@" +
              method.Locations[0].SourceSpan.Start.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : method.GetDocumentationCommentId();
    }

    public static IEnumerable<(string Assembly, string Type)> LayersComposedBy(IMethodSymbol method)
    {
        var containing = method.ContainingAssembly;

        if (containing is null
            || CompositionByAssembly.GetValue(containing, ReadComposition) is not { Count: > 0 } composition
            || MethodMetadataName(method) is not { } name
            || !composition.TryGetValue(name, out var layers))
        {
            return [];
        }

        return layers;
    }

    public static bool IsHostingExtension(INamedTypeSymbol type) =>
        type.IsStatic && type.DeclaredAccessibility == Accessibility.Public
        && type.Name.EndsWith("HostingExtensions", StringComparison.Ordinal);

    public static bool HasTypes(INamespaceSymbol space) =>
        space.GetTypeMembers().Length != 0 || space.GetNamespaceMembers().Any(HasTypes);

    static string[] Read(IAssemblySymbol assembly)
    {
        if (!assembly.Modules.Any(module => module.ReferencedAssemblySymbols.Any(reference =>
                reference.Name is "Portia.Abstractions" or "Cntryl.Portia.Abstractions")))
        {
            return [];
        }

        var classes = new List<string>();
        var pending = new Stack<INamespaceSymbol>();
        pending.Push(assembly.GlobalNamespace);

        while (pending.Count > 0)
        {
            var space = pending.Pop();
            var children = space.GetNamespaceMembers().ToArray();

            foreach (var child in children)
                pending.Push(child);

            if (!children.Any(child => child.Name == "Features" && HasTypes(child)))
                continue;

            foreach (var hosting in children.Where(child => child.Name == "Hosting"))
            {
                classes.AddRange(hosting.GetTypeMembers().Where(IsHostingExtension)
                    .Select(MetadataName));
            }
        }

        classes.Sort(StringComparer.Ordinal);
        return [.. classes];
    }

    static Dictionary<string, (string Assembly, string Type)[]> ReadComposition(IAssemblySymbol assembly)
    {
        var methods = new Dictionary<string, List<(string Assembly, string Type)>>(StringComparer.Ordinal);

        foreach (var attribute in assembly.GetAttributes().Where(attribute =>
                     attribute.AttributeClass?.ToDisplayString() == "System.Reflection.AssemblyMetadataAttribute"))
        {
            var arguments = attribute.ConstructorArguments;

            if (arguments.Length != 2 ||
                arguments[0].Value is not string key ||
                arguments[1].Value is not string value ||
                !key.StartsWith(LayerCompositionPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var separator = value.IndexOf('|');

            if (separator <= 0 || separator == value.Length - 1)
                continue;

            var method = key.Substring(LayerCompositionPrefix.Length);
            var layer = (value.Substring(0, separator), value.Substring(separator + 1));

            if (!methods.TryGetValue(method, out var layers))
                methods.Add(method, layers = []);

            layers.Add(layer);
        }

        return methods.ToDictionary(item => item.Key,
            item => item.Value.Distinct().ToArray(),
            StringComparer.Ordinal);
    }
}
