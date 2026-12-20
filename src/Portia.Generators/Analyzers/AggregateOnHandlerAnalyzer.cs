using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cntryl.Portia;

/// <summary>Reports explicit throws and Result-returning calls in registered event-handler bodies.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class AggregateOnHandlerAnalyzer : DiagnosticAnalyzer
{
    static readonly DiagnosticDescriptor BusinessLogic = new("PORTIA108", "Aggregate event handler contains a throw or Result call",
        "On<TEvent> handler contains a throw or Result-returning call. Replay may validate recorded data. Make new business decisions in the command that raises the event.",
        "Portia", DiagnosticSeverity.Info, true, customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [BusinessLogic];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze |
                                               GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static startContext =>
        {
            var aggregateType = startContext.Compilation.GetTypeByMetadataName("Cntryl.Portia.Aggregate");
            var expectedMethod = aggregateType?.GetMembers("On").OfType<IMethodSymbol>()
                .FirstOrDefault(static candidate => candidate.TypeParameters.Length == 1);

            if (expectedMethod is null)
                return;


            var resultType = startContext.Compilation.GetTypeByMetadataName("Cntryl.Portia.Result");
            var genericResultType = startContext.Compilation.GetTypeByMetadataName("Cntryl.Portia.Result`1");
            var registeredHandlers = new ConcurrentDictionary<IMethodSymbol, byte>(SymbolEqualityComparer.Default);
            startContext.RegisterSyntaxNodeAction(syntaxContext => AnalyzeRegistration(syntaxContext, expectedMethod,
                    resultType, genericResultType, registeredHandlers), SyntaxKind.InvocationExpression);
            startContext.RegisterCompilationEndAction(endContext => AnalyzeRegisteredHandlers(endContext,
                resultType, genericResultType, registeredHandlers));
        });
    }

    static void AnalyzeRegistration(
        SyntaxNodeAnalysisContext context,
        IMethodSymbol expectedMethod,
        INamedTypeSymbol? resultType,
        INamedTypeSymbol? genericResultType,
        ConcurrentDictionary<IMethodSymbol, byte> registeredHandlers
    )
    {
        var invocation = (InvocationExpressionSyntax)context.Node;
        var name = invocation.Expression switch
        {
            MemberAccessExpressionSyntax memberAccess => memberAccess.Name.Identifier.ValueText,
            SimpleNameSyntax simpleName => simpleName.Identifier.ValueText,
            _ => string.Empty
        };

        if (name != "On" || invocation.ArgumentList.Arguments.Count != 1
            || context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol is not IMethodSymbol
                method
            || !SymbolEqualityComparer.Default.Equals(method.OriginalDefinition, expectedMethod.OriginalDefinition))
        {
            return;
        }

        var argument = invocation.ArgumentList.Arguments[0].Expression;

        while (argument is ParenthesizedExpressionSyntax parenthesized)
            argument = parenthesized.Expression;


        SyntaxNode? handlerBody;

        if (argument is LambdaExpressionSyntax lambda)
        {
            handlerBody = lambda.Body;
        }
        else if (argument is AnonymousMethodExpressionSyntax anonymousMethod)
        {
            handlerBody = anonymousMethod.Block;
        }
        else if (context.SemanticModel.GetSymbolInfo(argument, context.CancellationToken).Symbol is IMethodSymbol
                 handler && SymbolEqualityComparer.Default.Equals(handler.ContainingAssembly, context.Compilation.Assembly)
                 && handler.DeclaringSyntaxReferences.Length > 0
                 && handler.DeclaringSyntaxReferences[0].GetSyntax(context.CancellationToken) is
                     MethodDeclarationSyntax)
        {
            registeredHandlers.TryAdd(handler.OriginalDefinition, 0);
            return;
        }
        else
        {
            return;
        }


        if (handlerBody is null)
            return;

        if (FindDecision(handlerBody, context.SemanticModel, resultType, genericResultType,
                context.CancellationToken) is { } decision)
        {
            context.ReportDiagnostic(Diagnostic.Create(BusinessLogic, decision.GetLocation()));
        }
    }

    static void AnalyzeRegisteredHandlers(
        CompilationAnalysisContext context,
        INamedTypeSymbol? resultType,
        INamedTypeSymbol? genericResultType,
        ConcurrentDictionary<IMethodSymbol, byte> registeredHandlers
    )
    {
        if (registeredHandlers.IsEmpty)
            return;

        var models = new Dictionary<SyntaxTree, SemanticModel>();

        foreach (var handler in registeredHandlers.Keys)
        {
            foreach (var reference in handler.DeclaringSyntaxReferences)
            {
                context.CancellationToken.ThrowIfCancellationRequested();

                if (reference.GetSyntax(context.CancellationToken) is not MethodDeclarationSyntax syntax
                    || syntax.ReturnType is not PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.VoidKeyword }
                    || syntax.ParameterList.Parameters.Count != 1
                    || syntax.ParameterList.Parameters[0].Modifiers.Any(static modifier =>
                        modifier.IsKind(SyntaxKind.RefKeyword) || modifier.IsKind(SyntaxKind.OutKeyword)
                        || modifier.IsKind(SyntaxKind.InKeyword))
                    || syntax.Body is null && syntax.ExpressionBody is null)
                {
                    continue;
                }

                if (!models.TryGetValue(reference.SyntaxTree, out var model))
                {
#pragma warning disable RS1030 // The registration may name a replay handler in another file.
                    models.Add(reference.SyntaxTree, model = context.Compilation.GetSemanticModel(reference.SyntaxTree));
#pragma warning restore RS1030
                }

                var handlerBody = (SyntaxNode?)syntax.Body ?? syntax.ExpressionBody!.Expression;

                if (FindDecision(handlerBody, model, resultType, genericResultType, context.CancellationToken) is { } decision)
                {
                    context.ReportDiagnostic(Diagnostic.Create(BusinessLogic, decision.GetLocation()));
                    break;
                }
            }
        }
    }

    static SyntaxNode? FindDecision(
        SyntaxNode body,
        SemanticModel semanticModel,
        INamedTypeSymbol? resultType,
        INamedTypeSymbol? genericResultType,
        CancellationToken cancellationToken
    )
    {
        foreach (var node in body.DescendantNodesAndSelf(descendIntoChildren: child =>
                     child == body || child is not AnonymousFunctionExpressionSyntax
                         and not LocalFunctionStatementSyntax))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var hasDecision = node is ThrowStatementSyntax or ThrowExpressionSyntax
                              || node is InvocationExpressionSyntax call
                              && semanticModel.GetSymbolInfo(call, cancellationToken).Symbol is
                                  IMethodSymbol calledMethod
                              && ReturnsResult(calledMethod.ReturnType, resultType, genericResultType);

            if (!hasDecision)
                continue;


            return node;
        }

        return null;
    }

    static bool ReturnsResult(ITypeSymbol type, INamedTypeSymbol? result, INamedTypeSymbol? genericResult)
    {
        if (type is not INamedTypeSymbol named)
            return false;

        var definition = named.OriginalDefinition;
        return result is not null && SymbolEqualityComparer.Default.Equals(definition, result)
               || genericResult is not null && SymbolEqualityComparer.Default.Equals(definition, genericResult);
    }
}
