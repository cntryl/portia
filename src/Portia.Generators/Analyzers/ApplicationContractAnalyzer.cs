using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cntryl.Portia;

/// <summary>Checks explicit event and request discriminators.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ApplicationContractAnalyzer : DiagnosticAnalyzer
{
    static readonly DiagnosticDescriptor Discriminator = new("PORTIA210",
        "Contract requires an explicit wire discriminator",
        "Contract '{0}' needs a discriminator with two snake_case parts and an explicit positive schema version",
        "PortiaContracts", DiagnosticSeverity.Warning, true);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [Discriminator];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (ApplicationProject.From(start.Options.AnalyzerConfigOptionsProvider) is not
                { Role: "Common", IsTest: false } project)
            {
                return;
            }

            start.RegisterSymbolAction(symbol => AnalyzeDiscriminator(symbol, project), SymbolKind.NamedType);
        });
    }

    static void AnalyzeDiscriminator(SymbolAnalysisContext context, ApplicationProject project)
    {
        var symbol = (INamedTypeSymbol)context.Symbol;

        if (symbol.TypeKind != TypeKind.Class
            || !ApplicationProject.IsRequest(symbol) && !ApplicationProject.DerivesFrom(symbol, "Cntryl.Portia.DomainEvent"))
        {
            return;
        }

        var declaration = symbol.DeclaringSyntaxReferences.FirstOrDefault();

        if (declaration is null)
            return;

        var path = project.RelativePath(declaration.SyntaxTree);

        if (path.Length < 3 || path[0] != "Features")
            return;

        var attribute = symbol.GetAttributes().FirstOrDefault(item => item.AttributeClass is { } type
                                                                      && SymbolNames.Is(type,
                                                                          "Cntryl.Portia.DiscriminatorAttribute"));
        var syntax = attribute?.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken) as AttributeSyntax;
        var arguments = syntax?.ArgumentList?.Arguments;
        var explicitVersion = arguments is { } list &&
                              (list.Any(argument => argument.NameColon?.Name.Identifier.ValueText == "version")
                               || list.Count > 1 && list[1].NameColon is null && list[1].NameEquals is null);
        var constructorArguments = attribute?.ConstructorArguments ?? [];
        var name = constructorArguments.Length > 0 ? constructorArguments[0].Value as string : null;
        var version = constructorArguments.Length > 1 && constructorArguments[1].Value is int value ? value : 0;
        var identityValid = version > 0 && name is not null && IsWireName(name);

        if (!identityValid || !explicitVersion)
        {
            var properties = identityValid && !explicitVersion
                ? ImmutableDictionary<string, string?>.Empty.Add("ImplicitVersion",
                    version.ToString(CultureInfo.InvariantCulture))
                : ImmutableDictionary<string, string?>.Empty;
            context.ReportDiagnostic(Diagnostic.Create(Discriminator, syntax?.GetLocation() ?? symbol.Locations[0],
                properties, symbol.Name));
        }
    }

    static bool IsWireName(string value)
    {
        var separator = value.IndexOf('.');

        return separator > 0 && value.IndexOf('.', separator + 1) < 0
                            && IsSnakeCasePart(value.AsSpan(0, separator))
                            && IsSnakeCasePart(value.AsSpan(separator + 1));
    }

    static bool IsSnakeCasePart(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty || value[0] is < 'a' or > 'z')
            return false;

        for (var index = 1; index < value.Length; index++)
        {
            var current = value[index];

            if (current is >= 'a' and <= 'z' or >= '0' and <= '9')
                continue;

            if (current != '_' || index + 1 == value.Length
                               || value[index + 1] is not (>= 'a' and <= 'z' or >= '0' and <= '9'))
            {
                return false;
            }
        }

        return true;
    }
}
