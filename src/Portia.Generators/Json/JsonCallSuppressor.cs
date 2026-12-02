using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cntryl.Portia;

/// <summary>
/// Suppresses the trimming and native AOT warnings on reflection-based serializer calls that Portia intercepts, because
/// the intercepted call uses generated metadata. Calls Portia leaves alone keep their warnings.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class JsonCallSuppressor : DiagnosticSuppressor
{
    static readonly SuppressionDescriptor Trimming = new("PORTIASPR2026", "IL2026",
        "Portia intercepts this call and serializes with generated metadata instead of reflection.");

    static readonly SuppressionDescriptor DynamicCode = new("PORTIASPR3050", "IL3050",
        "Portia intercepts this call and serializes with generated metadata instead of reflection.");

    /// <inheritdoc />
    public override ImmutableArray<SuppressionDescriptor> SupportedSuppressions => [Trimming, DynamicCode];

    /// <inheritdoc />
    public override void ReportSuppressions(SuppressionAnalysisContext context)
    {
        foreach (var diagnostic in context.ReportedDiagnostics)
        {
            if (diagnostic.Location.SourceTree is not { } tree)
                continue;

            var node = tree.GetRoot(context.CancellationToken).FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);
            var invocation = node.AncestorsAndSelf().OfType<InvocationExpressionSyntax>().FirstOrDefault();

            if (invocation is null || !JsonCallInterception.Candidate(invocation))
                continue;

            var model = context.GetSemanticModel(tree);

            // Only calls the generator intercepts; it declines calls whose types it cannot describe.
            if (JsonShapeReader.Called(model, invocation, context.CancellationToken).Call is null)
                continue;

            context.ReportSuppression(Suppression.Create(diagnostic.Id == "IL2026" ? Trimming : DynamicCode, diagnostic));
        }
    }
}
