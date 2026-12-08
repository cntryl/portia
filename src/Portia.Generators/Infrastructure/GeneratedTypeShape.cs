using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Cntryl.Portia;

static class GeneratedTypeShape
{
    public static readonly DiagnosticDescriptor Unsupported = new(
        "PORTIA015", "Unsupported component declaration",
        "Component '{0}' cannot be generated: {1}",
        "Portia", DiagnosticSeverity.Error, true);

    public static bool IsSupported(INamedTypeSymbol symbol) =>
        UnsupportedReason(symbol) is null;

    public static string? UnsupportedReason(INamedTypeSymbol symbol)
    {
        for (var current = symbol; current is not null; current = current.ContainingType)
        {
            if (current.IsGenericType)
            {
                return SymbolEqualityComparer.Default.Equals(current, symbol)
                    ? "generic component types are unsupported; use a closed, non-generic component class"
                    : $"enclosing type '{current.ToDisplayString()}' is generic; move the component to a non-generic type";
            }

            if (VisibilityReason(current) is { } hidden)
                return hidden;
        }

        return null;
    }

    /// <summary>
    ///     Why generated code, which lives in its own file, cannot name <paramref name="symbol" />; null when
    ///     it can. Every enclosing type counts, and a file-local type is invisible outside its own file.
    /// </summary>
    public static string? InaccessibleReason(INamedTypeSymbol symbol)
    {
        for (var current = symbol; current is not null; current = current.ContainingType)
        {
            if (VisibilityReason(current) is { } hidden)
                return hidden;
        }

        return null;
    }

    static string? VisibilityReason(INamedTypeSymbol type) =>
        type.IsFileLocal || type.DeclaredAccessibility is Accessibility.Private
            or Accessibility.Protected or Accessibility.ProtectedAndInternal
            ? $"'{type.ToDisplayString()}' is not visible to generated code; make it internal or public"
            : null;

    public static string HintName(INamedTypeSymbol symbol)
    {
        using var hash = SHA256.Create();
        var bytes = hash.ComputeHash(
            Encoding.UTF8.GetBytes(symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
        return symbol.Name + "_" + BitConverter.ToString(bytes).Replace("-", "");
    }
}
