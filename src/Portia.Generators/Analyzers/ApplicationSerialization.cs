using Microsoft.CodeAnalysis;

namespace Cntryl.Portia;

static class ApplicationSerialization
{
    public static bool IsSerializationType(INamedTypeSymbol symbol) =>
        IsContext(symbol) || IsConverter(symbol) || IsJsonOptionsHolder(symbol);

    public static bool SupportsBehavior(ISymbol member) =>
        member.ContainingType is { ContainingType: null } owner
        && (IsJsonOptionsHolder(owner)
            || (IsContext(owner) || IsConverter(owner))
            && (member.IsOverride || member.DeclaredAccessibility == Accessibility.Private
                || member is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor }));

    static bool IsConverter(INamedTypeSymbol symbol) =>
        InheritsJsonType(symbol, "System.Text.Json.Serialization.JsonConverter");

    public static bool IsContext(INamedTypeSymbol symbol) =>
        InheritsJsonType(symbol, "System.Text.Json.Serialization.JsonSerializerContext");

    static bool InheritsJsonType(INamedTypeSymbol symbol, string metadataName)
    {
        for (var current = symbol.BaseType; current is not null; current = current.BaseType)
        {
            if (SymbolNames.Is(current, metadataName))
                return true;
        }

        return false;
    }

    static bool IsJsonOptionsHolder(INamedTypeSymbol symbol)
    {
        if (!symbol.IsStatic)
            return false;

        var hasOptions = false;

        foreach (var member in symbol.GetMembers())
        {
            if (member.IsImplicitlyDeclared || member is IMethodSymbol
                { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.StaticConstructor }
                || member.DeclaredAccessibility == Accessibility.Private || member is IFieldSymbol { IsConst: true })
            {
                continue;
            }

            var type = member switch
            {
                IPropertySymbol property => property.Type,
                IFieldSymbol field => field.Type,
                _ => null
            };

            if (type is not INamedTypeSymbol named
                || !(SymbolNames.Is(named, "System.Text.Json.JsonSerializerOptions") || IsContext(named)
                     || SymbolNames.Is(named, "System.Text.Json.Serialization.JsonSerializerContext")))
            {
                return false;
            }

            hasOptions = true;
        }

        return hasOptions;
    }
}
