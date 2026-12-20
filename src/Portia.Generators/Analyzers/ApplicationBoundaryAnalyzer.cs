using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Cntryl.Portia;

/// <summary>Checks request handler registration and execution requirements.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ApplicationBoundaryAnalyzer : DiagnosticAnalyzer
{
    static readonly DiagnosticDescriptor CommandStub = new("PORTIA211", "Command handler is a stub",
        "Command handler '{0}' only throws NotImplementedException; implement the business operation or remove its surface",
        "PortiaRequests", DiagnosticSeverity.Warning, true);

    static readonly DiagnosticDescriptor Hydration = new("PORTIA212", "Query or reactor hydrates an aggregate",
        "'{0}' calls '{1}'. Use a read model for query data. When a reactor needs an aggregate decision, send a command to its owner. Command handlers can hydrate other aggregates for advisory validation. Completion still requires authoritative outcomes from the owning aggregates.",
        "PortiaRequests", DiagnosticSeverity.Warning, true, customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    static readonly DiagnosticDescriptor InternalRequestRegistration = new("PORTIA214",
        "System request handler is not registered",
        "System request handler '{0}' is not registered. Register it in the owning feature with AddRequestHandler<{0}> or activate a request group that declares its handler role.",
        "PortiaRequests", DiagnosticSeverity.Warning, true, customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        [CommandStub, Hydration, InternalRequestRegistration];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (ApplicationProject.From(start.Options.AnalyzerConfigOptionsProvider) is not { IsTest: false } project)
                return;

            var registeredHandlers = new ConcurrentBag<INamedTypeSymbol>();
            var registeredGroups = new ConcurrentBag<INamedTypeSymbol>();
            var hydrationCalls = project.Role == "Core"
                ? new HydrationCallGraph(start.Compilation.Assembly)
                : null;
            start.RegisterCompilationEndAction(end =>
            {
                ReportInternalRequestRegistrations(end, registeredHandlers, registeredGroups);
                hydrationCalls?.Report(end);
            });
            start.RegisterOperationAction(operation =>
            {
                var invocation = (IInvocationOperation)operation.Operation;
                var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;

                if (hydrationCalls is not null && operation.ContainingSymbol is IMethodSymbol caller)
                    hydrationCalls.Add(caller.OriginalDefinition, method.OriginalDefinition, invocation.Syntax, Hydrates(method));

                if (project.Role is not ("Core" or "Adapter") ||
                    !SymbolNames.Is(method.ContainingType, "Cntryl.Portia.PortiaBuilder") ||
                    method.TypeArguments.FirstOrDefault() is not INamedTypeSymbol member)
                {
                    return;
                }

                if (method.Name == "AddRequestHandler")
                    registeredHandlers.Add(member);

                if (method.Name == "AddRequestGroup" &&
                    SymbolEqualityComparer.Default.Equals(member.ContainingAssembly, operation.Compilation.Assembly))
                {
                    registeredGroups.Add(member);
                }
            }, OperationKind.Invocation);
            start.RegisterSyntaxNodeAction(AnalyzeStub, SyntaxKind.MethodDeclaration);
        });
    }

    sealed class HydrationCallGraph(IAssemblySymbol assembly)
    {
        readonly Dictionary<ISymbol, HashSet<ISymbol>> _callersByTarget = [with(SymbolEqualityComparer.Default)];
        readonly HashSet<ISymbol> _reachesHydration = [with(SymbolEqualityComparer.Default)];
        readonly List<(IMethodSymbol Caller, IMethodSymbol Target, SyntaxNode Site, bool Direct)> _readCalls = [];

        static Dictionary<ISymbol, string> FindReadEntries(Compilation compilation, CancellationToken ct)
        {
            var entries = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);

            foreach (var type in compilation.GetSymbolsWithName(_ => true, SymbolFilter.Type, ct).OfType<INamedTypeSymbol>())
            {
                ct.ThrowIfCancellationRequested();

                foreach (var contract in type.AllInterfaces.Where(IsReadEntryContract))
                {
                    foreach (var member in contract.GetMembers("HandleAsync"))
                    {
                        if (type.FindImplementationForInterfaceMember(member) is IMethodSymbol handler
                            && (!entries.TryGetValue(handler.OriginalDefinition, out var alias)
                                || string.CompareOrdinal(type.Name, alias) < 0))
                        {
                            entries[handler.OriginalDefinition] = type.Name;
                        }
                    }
                }
            }

            return entries;
        }

        static bool IsReadEntryContract(INamedTypeSymbol contract) =>
            SymbolNames.Is(contract, "Cntryl.Portia.IReactorHandler`1")
            || SymbolNames.Is(contract, "Cntryl.Portia.IBatchReactorHandler`1")
            || PortiaComponentRoles.Is(contract, PortiaComponentRoles.Handler)
            && ApplicationProject.IsContractIn(contract.TypeArguments[0], "Queries");

        public void Add(IMethodSymbol caller, IMethodSymbol target, SyntaxNode syntax, bool hydrates)
        {
            if (!hydrates && !SymbolEqualityComparer.Default.Equals(target.ContainingAssembly, assembly))
                return;

            lock (_callersByTarget)
            {
                // Portia's entry methods are named HandleAsync, including explicit implementations.
                // A derived type can assign the role to an inherited method, so defer deciding which
                // candidates are actual read entries until the whole compilation can report.
                if (caller.Name == "HandleAsync" || caller.MethodKind == MethodKind.ExplicitInterfaceImplementation
                    && caller.ExplicitInterfaceImplementations.Any(method => method.Name == "HandleAsync"))
                {
                    _readCalls.Add((caller, target, syntax, hydrates));
                }

                if (hydrates)
                {
                    _reachesHydration.Add(caller);
                    return;
                }

                if (!_callersByTarget.TryGetValue(target, out var callers))
                    _callersByTarget.Add(target, callers = [with(SymbolEqualityComparer.Default)]);

                callers.Add(caller);
            }
        }

        public void Report(CompilationAnalysisContext context)
        {
            if (_readCalls.Count == 0 || _reachesHydration.Count == 0)
                return;

            var entries = FindReadEntries(context.Compilation, context.CancellationToken);

            if (entries.Count == 0)
                return;

            var pending = new Queue<ISymbol>(_reachesHydration);

            while (pending.Count > 0)
            {
                context.CancellationToken.ThrowIfCancellationRequested();

                if (!_callersByTarget.TryGetValue(pending.Dequeue(), out var callers))
                    continue;

                foreach (var caller in callers)
                {
                    if (_reachesHydration.Add(caller))
                        pending.Enqueue(caller);
                }
            }

            foreach (var (caller, target, site, direct) in _readCalls)
            {
                context.CancellationToken.ThrowIfCancellationRequested();

                if ((direct || _reachesHydration.Contains(target)) && entries.TryGetValue(caller, out var handler))
                    context.ReportDiagnostic(Diagnostic.Create(Hydration, site.GetLocation(), handler, target.Name));
            }
        }
    }

    static void ReportInternalRequestRegistrations(
        CompilationAnalysisContext context,
        ConcurrentBag<INamedTypeSymbol> registeredHandlers,
        ConcurrentBag<INamedTypeSymbol> registeredGroups
    )
    {
        var registered = new HashSet<ISymbol>(registeredHandlers, SymbolEqualityComparer.Default);
        var groups = new HashSet<ISymbol>(registeredGroups, SymbolEqualityComparer.Default);

        foreach (var handler in context.Compilation.GetSymbolsWithName(_ => true, SymbolFilter.Type)
                     .OfType<INamedTypeSymbol>()
                     .Where(type => !type.IsAbstract && type.DeclaringSyntaxReferences.Length != 0
                                    && ApplicationProject.Requests(type).Any(request =>
                                        request.TypeArguments[0] is INamedTypeSymbol requestType
                                        && requestType.AllInterfaces.Any(iface =>
                                            SymbolNames.Is(iface, "Cntryl.Portia.ISystemRequest")))))
        {
            if (!registered.Contains(handler) && !handler.GetAttributes().Any(attribute =>
                    RegistrationCallInterceptorGenerator.IsActivatedGroupHandler(handler, attribute, groups, context.CancellationToken)))
            {
                context.ReportDiagnostic(Diagnostic.Create(InternalRequestRegistration,
                    handler.Locations.FirstOrDefault(), handler.Name));
            }
        }
    }

    static bool Hydrates(IMethodSymbol method)
    {
        var contract = method.Name switch
        {
            "HydrateAsync" => "Cntryl.Portia.IAggregateReader",
            "ExecuteAsync" => "Cntryl.Portia.IAggregateExecutor",
            _ => null
        };
        return contract is not null && (SymbolNames.Is(method.ContainingType, contract)
                                        || method.ContainingType.AllInterfaces.Any(iface =>
                                            SymbolNames.Is(iface, contract)));
    }

    static void AnalyzeStub(SyntaxNodeAnalysisContext context)
    {
        var declaration = (MethodDeclarationSyntax)context.Node;
        var expression = declaration.ExpressionBody?.Expression is ThrowExpressionSyntax thrown
            ? thrown.Expression
            : declaration.Body is { Statements.Count: 1 } body && body.Statements[0] is ThrowStatementSyntax statement
                ? statement.Expression
                : null;

        if (expression is null || context.SemanticModel.GetTypeInfo(expression, context.CancellationToken).Type is not
                                   INamedTypeSymbol exception
                               || !SymbolNames.Is(exception, "System.NotImplementedException")
                               || context.SemanticModel.GetDeclaredSymbol(declaration, context.CancellationToken) is not
                               { } method)
        {
            return;
        }


        var handler = method.ContainingType;
        var commandImplementation = ApplicationProject.Requests(handler).Any(request =>
            ApplicationProject.IsContractIn(request.TypeArguments[0], "Commands")
            && request.GetMembers("HandleAsync").Any(member => SymbolEqualityComparer.Default.Equals(
                handler.FindImplementationForInterfaceMember(member), method)));

        if (commandImplementation)
        {
            context.ReportDiagnostic(Diagnostic.Create(CommandStub, declaration.Identifier.GetLocation(),
                handler.Name));
        }
    }
}
