using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cntryl.Portia;

/// <summary>Reports unsupported component declarations before registration generation.</summary>
[Generator(LanguageNames.CSharp)]
public sealed class RequestShapeDiagnosticsGenerator : IIncrementalGenerator
{
    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var types = context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => CouldHaveUnsupportedShape(node),
                static (syntaxContext, ct) => Analyze(syntaxContext, ct))
            .Where(static model => model is not null)
            .Select(static (model, _) => model!);
        context.RegisterSourceOutput(types, static (output, model) =>
        {
            output.ReportDiagnostic(Diagnostic.Create(GeneratedTypeShape.Unsupported,
                model.Location.ToLocation(), model.TypeName, model.Reason));
        });
    }

    static bool CouldHaveUnsupportedShape(SyntaxNode node)
    {
        if (node is not ClassDeclarationSyntax declaration || !SyntaxFilters.HasBaseListOrPartial(declaration))
            return false;

        for (TypeDeclarationSyntax? type = declaration; type is not null; type = type.Parent as TypeDeclarationSyntax)
        {
            var modifiers = type.Modifiers;

            if (type.TypeParameterList is not null ||
                modifiers.Any(SyntaxKind.PartialKeyword) ||
                modifiers.Any(SyntaxKind.FileKeyword) ||
                modifiers.Any(SyntaxKind.PrivateKeyword) ||
                modifiers.Any(SyntaxKind.ProtectedKeyword))
            {
                return true;
            }

            if (type.Parent is TypeDeclarationSyntax &&
                !modifiers.Any(SyntaxKind.PublicKeyword) && !modifiers.Any(SyntaxKind.InternalKeyword))
            {
                return true;
            }
        }

        return false;
    }

    static Model? Analyze(GeneratorSyntaxContext context, CancellationToken ct)
    {
        var symbol = context.SemanticModel.GetDeclaredSymbol((ClassDeclarationSyntax)context.Node, ct) as
            INamedTypeSymbol;
        var reason = symbol is null ? null : GeneratedTypeShape.UnsupportedReason(symbol);
        return symbol is null || symbol.IsAbstract || reason is null || !PortiaComponentRoles.IsComponent(symbol)
            ? null
            : new Model(symbol.ToDisplayString(), reason,
                DiagnosticLocation.From(symbol.Locations.FirstOrDefault()));
    }

    sealed record Model(string TypeName, string Reason, DiagnosticLocation Location);
}
