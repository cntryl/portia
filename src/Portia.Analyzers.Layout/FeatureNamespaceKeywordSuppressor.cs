using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cntryl.Portia;

/// <summary>
///     Allows a feature named after a reserved word of another .NET language, such as <c>Shared</c>. A Portia
///     application's namespaces follow its folders, so CA1716 on <c>{Root}.Features.{Feature}</c> and the namespaces
///     below it would otherwise rule out a domain name for the feature. The diagnostic stays when the reserved word is
///     anywhere else in the namespace, such as its root.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class FeatureNamespaceKeywordSuppressor : DiagnosticSuppressor
{
    static readonly SuppressionDescriptor FeatureNamespace = new("PORTIASPR1716", "CA1716",
        "A feature namespace follows its folder, and the feature is named for the application's domain.");

    /// <inheritdoc />
    public override ImmutableArray<SuppressionDescriptor> SupportedSuppressions { get; } = [FeatureNamespace];

    /// <inheritdoc />
    public override void ReportSuppressions(SuppressionAnalysisContext context)
    {
        if (ApplicationProject.From(context.Options.AnalyzerConfigOptionsProvider) is null)
            return;

        foreach (var diagnostic in context.ReportedDiagnostics)
        {
            context.CancellationToken.ThrowIfCancellationRequested();

            if (diagnostic.Location.SourceTree is { } tree
                && tree.GetRoot(context.CancellationToken)
                    .FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true) is IdentifierNameSyntax name
                && Namespace(name) is { } segments
                && Keyword(diagnostic) is { } keyword
                && OnlyFeatureIsKeyword(segments, keyword))
            {
                context.ReportSuppression(Suppression.Create(FeatureNamespace, diagnostic));
            }
        }
    }

    // CA1716 quotes the reserved word it matched; the invariant message is the stable one.
    static string? Keyword(Diagnostic diagnostic)
    {
        var message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        var end = message.LastIndexOf('\'');
        var start = end > 0 ? message.LastIndexOf('\'', end - 1) : -1;
        return start >= 0 ? message.Substring(start + 1, end - start - 1) : null;
    }

    // Reserved words are matched without case, as Visual Basic reads them.
    static bool OnlyFeatureIsKeyword(List<string> segments, string keyword)
    {
        var feature = false;

        for (var index = 0; index < segments.Count; index++)
        {
            if (!string.Equals(segments[index], keyword, StringComparison.OrdinalIgnoreCase))
                continue;

            if (index == 0 || segments[index - 1] != "Features")
                return false;

            feature = true;
        }

        return feature;
    }

    // The segments of the namespace a name in a namespace declaration denotes, outer declarations included. CA1716
    // reports a namespace at its own name, so the namespace ends with that name.
    static List<string>? Namespace(IdentifierNameSyntax name)
    {
        var declared = name.Parent is QualifiedNameSyntax qualified && qualified.Right == name ? qualified : (NameSyntax)name;

        if (declared.Parent is not (BaseNamespaceDeclarationSyntax or QualifiedNameSyntax)
            || declared.FirstAncestorOrSelf<BaseNamespaceDeclarationSyntax>() is not { } declaration
            || !declaration.Name.Span.Contains(declared.Span))
        {
            return null;
        }

        var segments = new List<string>();

        foreach (var outer in declaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse())
            segments.AddRange(Segments(outer.Name));

        segments.AddRange(Segments(declared));
        return segments;
    }

    static IEnumerable<string> Segments(NameSyntax name) => name switch
    {
        QualifiedNameSyntax qualified => Segments(qualified.Left).Append(qualified.Right.Identifier.ValueText),
        AliasQualifiedNameSyntax alias => [alias.Name.Identifier.ValueText],
        SimpleNameSyntax simple => [simple.Identifier.ValueText],
        _ => []
    };
}
