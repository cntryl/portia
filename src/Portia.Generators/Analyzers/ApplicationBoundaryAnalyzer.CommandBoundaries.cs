using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace Cntryl.Portia;

public sealed partial class ApplicationBoundaryAnalyzer
{
    static readonly DiagnosticDescriptor MultipleCommits = new("PORTIA218", "Command requests multiple aggregate commits",
        "Command handler '{0}' requests commits for '{1}' and '{2}' in the same execution path. Commit the first owner's fact and use a reactor to obtain the next owner's outcome.",
        "PortiaStructure", DiagnosticSeverity.Warning, true, customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    static readonly DiagnosticDescriptor ForeignCommit = new("PORTIA219", "Feature requests another feature's aggregate commit",
        "Feature '{0}' requests a commit for '{1}', owned by feature '{2}'. Send a command to the owning feature.",
        "PortiaStructure", DiagnosticSeverity.Warning, true);

    static readonly DiagnosticDescriptor RawEventStream = new("PORTIA220", "Application accesses a raw event stream",
        "{0}", "PortiaStructure", DiagnosticSeverity.Warning, true,
        customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    sealed class CommandBoundaryChecks(Compilation compilation, ApplicationProject project, HydrationCallGraph calls)
    {
        readonly INamedTypeSymbol? _executor = compilation.GetTypeByMetadataName("Cntryl.Portia.IAggregateExecutor");
        readonly INamedTypeSymbol? _writer = compilation.GetTypeByMetadataName("Cntryl.Portia.IAggregateWriter");
        readonly INamedTypeSymbol? _reader = compilation.GetTypeByMetadataName("Cntryl.Portia.IDomainEventReader");
        readonly INamedTypeSymbol? _eventWriter = compilation.GetTypeByMetadataName("Cntryl.Portia.IDomainEventWriter");
        readonly INamedTypeSymbol? _outcome = compilation.GetTypeByMetadataName("Cntryl.Portia.AggregateOutcome");
        readonly INamedTypeSymbol? _result = compilation.GetTypeByMetadataName("Cntryl.Portia.Result");
        readonly INamedTypeSymbol? _typedResult = compilation.GetTypeByMetadataName("Cntryl.Portia.Result`1");
        readonly INamedTypeSymbol? _requestError = compilation.GetTypeByMetadataName("Cntryl.Portia.RequestError");
        readonly INamedTypeSymbol? _readOnly = compilation.GetTypeByMetadataName("Cntryl.Portia.IReadOnlyRequest");
        readonly ConcurrentDictionary<SyntaxTree, string?> _featureByTree = new();
        readonly ConcurrentDictionary<INamedTypeSymbol, string?> _ownerByType = new(SymbolEqualityComparer.Default);
        readonly ConcurrentBag<CommitRequest> _commits = [];
        readonly ConcurrentBag<(IMethodSymbol Caller, SyntaxNode Site)> _replays = [];
        readonly ConcurrentBag<SyntaxNode> _appends = [];
        readonly ConcurrentDictionary<IMethodSymbol, IMethodBodyOperation> _bodies = new(SymbolEqualityComparer.Default);
        readonly string _application = ApplicationName(compilation, project);

        public void Observe(OperationAnalysisContext context, IInvocationOperation invocation)
        {
            var method = invocation.TargetMethod;

            if (Same(method.ContainingAssembly, compilation.Assembly)
                && context.ContainingSymbol is IMethodSymbol callerMethod && CouldImplementHandler(callerMethod))
            {
                RememberBody(callerMethod.OriginalDefinition, invocation);
            }

            var name = method.MethodKind == MethodKind.ExplicitInterfaceImplementation
                ? method.ExplicitInterfaceImplementations.FirstOrDefault()?.Name ?? method.Name
                : method.Name;

            if (name == "ReadAsync" && Implements(method, _reader, name) && Caller(context, invocation) is { } reader)
            {
                _replays.Add((reader, invocation.Syntax));
                RememberBody(reader, invocation);
            }

            if (name == "AppendAsync" && Implements(method, _eventWriter, name) && Feature(invocation.Syntax.SyntaxTree) is not null)
                _appends.Add(invocation.Syntax);

            if (name is not ("ExecuteAsync" or "SaveAsync") || method.TypeArguments.IsEmpty
                || method.TypeArguments[0] is not INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false } aggregate
                || !IsClosed(aggregate))
            {
                return;
            }

            var disposition = name == "SaveAsync" && Implements(method, _writer, name) ? CommitDisposition.Commit
                : name == "ExecuteAsync" && Implements(method, _executor, name) ? Disposition(invocation) : CommitDisposition.Unknown;

            if (disposition == CommitDisposition.Unknown)
                return;

            if (Feature(invocation.Syntax.SyntaxTree) is { } caller && _ownerByType.GetOrAdd(aggregate, Owner) is { } owner
                && caller != owner)
            {
                context.ReportDiagnostic(Diagnostic.Create(ForeignCommit, invocation.Syntax.GetLocation(), caller, aggregate.Name, owner));
            }

            if (disposition == CommitDisposition.Commit && Caller(context, invocation) is { } command)
            {
                _commits.Add(new CommitRequest(command, invocation.Syntax, aggregate));
                RememberBody(command, invocation);
            }
        }

        void RememberBody(IMethodSymbol method, IOperation operation)
        {
            if (method.MethodKind == MethodKind.LocalFunction || _bodies.ContainsKey(method))
                return;

            // Roslyn already bound this body for the invocation callback. Retain it only for an entry
            // method or a direct boundary and reuse it if the compilation-end proof reaches that method.
            while (operation.Parent is { } parent)
                operation = parent;

            if (operation is IMethodBodyOperation body)
                _bodies.TryAdd(method, body);
        }

        static IMethodSymbol? Caller(OperationAnalysisContext context, IInvocationOperation invocation)
        {
            for (var parent = invocation.Parent; parent is not null; parent = parent.Parent)
            {
                if (parent is IAnonymousFunctionOperation)
                    return null;

                if (parent is ILocalFunctionOperation local)
                    return local.Symbol.OriginalDefinition;
            }

            return context.ContainingSymbol is IMethodSymbol { MethodKind: not MethodKind.AnonymousFunction } method
                ? method.OriginalDefinition : null;
        }

        static bool IsClosed(ITypeSymbol type) => type switch
        {
            ITypeParameterSymbol => false,
            INamedTypeSymbol named => named.TypeArguments.All(IsClosed) && (named.ContainingType is null || IsClosed(named.ContainingType)),
            IArrayTypeSymbol array => IsClosed(array.ElementType),
            _ => true
        };

        static bool Implements(IMethodSymbol method, INamedTypeSymbol? contract, string name)
        {
            if (contract is null)
                return false;

            if (Same(method.ContainingType, contract))
                return true;

            if (!method.ContainingType.AllInterfaces.Contains(contract, SymbolEqualityComparer.Default))
                return false;

            foreach (var member in contract.GetMembers(name))
            {
                var implementation = method.ContainingType.FindImplementationForInterfaceMember(member);

                for (var candidate = method; candidate is not null; candidate = candidate.OverriddenMethod)
                {
                    if (Same(candidate.OriginalDefinition, implementation?.OriginalDefinition))
                        return true;
                }
            }

            return false;
        }

        CommitDisposition Disposition(IInvocationOperation invocation)
        {
            var callback = invocation.Arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == 1)?.Value;

            // One explicit return in a straight-line callback is enough evidence. An opaque delegate, a
            // conditional discard, or a callback that only returns a constant provides no write evidence.
            if (callback is not IDelegateCreationOperation { Target: IAnonymousFunctionOperation lambda }
                || lambda.Body.Operations.Length == 0 || lambda.Body.Operations[lambda.Body.Operations.Length - 1] is not IReturnOperation
                { ReturnedValue: IInvocationOperation outcome } || !Same(outcome.TargetMethod.ContainingType, _outcome))
            {
                return CommitDisposition.Unknown;
            }

            for (var index = 0; index < lambda.Body.Operations.Length - 1; index++)
            {
                if (lambda.Body.Operations[index] is not (IExpressionStatementOperation or IVariableDeclarationGroupOperation))
                    return CommitDisposition.Unknown;
            }

            var usesAggregate = lambda.Body.Descendants().OfType<IInvocationOperation>().Any(call =>
                call.Instance is IParameterReferenceOperation parameter && Same(parameter.Parameter, lambda.Symbol.Parameters[0])
                && InCallback(call, lambda));

            if (!usesAggregate)
                return CommitDisposition.Unknown;

            return outcome.TargetMethod.Name switch
            {
                "Commit" => CommitDisposition.Commit,
                "CommitOnSuccess" => ResultDisposition(outcome.Arguments[0].Value),
                _ => CommitDisposition.Unknown
            };
        }

        static bool InCallback(IOperation operation, IAnonymousFunctionOperation lambda)
        {
            for (var child = operation; child.Parent is { } parent; child = parent)
            {
                if (parent is IAnonymousFunctionOperation or ILocalFunctionOperation)
                    return parent == lambda;

                if (parent is IConditionalOperation conditional && conditional.Condition.ConstantValue.Value is bool selected
                    && child == (selected ? conditional.WhenFalse : conditional.WhenTrue))
                {
                    return false;
                }

                if (parent is IBinaryOperation { OperatorMethod: null } binary && child == binary.RightOperand
                    && binary.LeftOperand.ConstantValue.Value is bool left
                    && binary.OperatorKind == (left ? BinaryOperatorKind.ConditionalOr : BinaryOperatorKind.ConditionalAnd))
                {
                    return false;
                }
            }

            return false;
        }

        CommitDisposition ResultDisposition(IOperation argument)
        {
            if (argument is IConversionOperation { OperatorMethod: { ContainingType.OriginalDefinition: { } destination } conversion }
                && (Same(destination, _result) || Same(destination, _typedResult)))
            {
                return Same(conversion.Parameters[0].Type, _requestError) ? CommitDisposition.Unknown : CommitDisposition.Commit;
            }

            if (argument is IDefaultValueOperation)
                return CommitDisposition.Unknown;

            var member = argument switch
            {
                IPropertyReferenceOperation property => (ISymbol)property.Property,
                IInvocationOperation call => call.TargetMethod,
                _ => null
            };

            if (member is { IsStatic: true, ContainingType.OriginalDefinition: { } type }
                && (Same(type, _result) || Same(type, _typedResult)))
            {
                return member.Name switch
                {
                    "Success" => CommitDisposition.Commit,
                    "Failure" => CommitDisposition.Unknown,
                    _ => CommitDisposition.Conditional
                };
            }

            return CommitDisposition.Conditional;
        }

        static bool Same(ISymbol? left, ISymbol? right) => SymbolEqualityComparer.Default.Equals(left, right);

        string? Feature(SyntaxTree tree) => _featureByTree.GetOrAdd(tree, candidate =>
        {
            var path = project.RelativePath(candidate);
            return path.Length >= 3 && path[0] == "Features" ? path[1] : null;
        });

        string? Owner(INamedTypeSymbol aggregate)
        {
            if (Same(aggregate.ContainingAssembly, compilation.Assembly))
            {
                string? owner = null;

                foreach (var declaration in aggregate.DeclaringSyntaxReferences)
                {
                    if (Feature(declaration.SyntaxTree) is not { } feature || owner is not null && owner != feature)
                        return null;

                    owner = feature;
                }

                return owner;
            }

            if (!IsCoreLayer(aggregate.ContainingAssembly.Name, _application) || FeatureNamespace(aggregate) is not { } featureNamespace)
                return null;

            var root = featureNamespace.ContainingNamespace.ContainingNamespace.ToDisplayString();
            return root == project.RootNamespace || root == aggregate.ContainingAssembly.Name ? featureNamespace.Name : null;
        }

        public void Report(CompilationAnalysisContext context)
        {
            foreach (var append in _appends)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                context.ReportDiagnostic(Diagnostic.Create(RawEventStream, append.GetLocation(),
                    "Core feature code calls the raw event append API. Commit through the owning aggregate."));
            }

            if (_commits.IsEmpty && _replays.IsEmpty)
                return;

            var commitCandidates = CommitCandidates(context.CancellationToken);
            var replayCandidates = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            var pending = new Queue<ISymbol>(_replays.Select(replay => replay.Caller));

            while (pending.Count != 0)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var method = pending.Dequeue();

                if (!replayCandidates.Add(method) || calls.Callers(method) is not { } callers)
                    continue;

                foreach (var caller in callers)
                    pending.Enqueue(caller);
            }

            if (!replayCandidates.Any(CouldImplementHandler)
                && !commitCandidates.Any(candidate => candidate.Value is null && CouldImplementHandler(candidate.Key)))
            {
                return;
            }

            var proof = new BoundaryProof(compilation, commitCandidates, replayCandidates, _bodies, _commits, _replays,
                context.CancellationToken);

            foreach (var (handler, method, command) in Entries(context.CancellationToken))
            {
                if (command && commitCandidates.TryGetValue(method, out var onlyTarget) && onlyTarget is null
                    && proof.CommitPair(method) is { } pair)
                {
                    context.ReportDiagnostic(Diagnostic.Create(MultipleCommits, method.Locations[0],
                        [pair.First.Site.GetLocation(), pair.Second.Site.GetLocation()], properties: null,
                        handler.Name, pair.First.Aggregate.Name, pair.Second.Aggregate.Name));
                }

                if (replayCandidates.Contains(method))
                {
                    foreach (var read in proof.Replays(method))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(RawEventStream, read.GetLocation(),
                            "A unary request handler reaches the raw event replay API. Use a read model for query data or hydrate an aggregate for a decision."));
                    }
                }
            }
        }

        static bool CouldImplementHandler(ISymbol symbol) => symbol is IMethodSymbol method
            && (method.Name == "HandleAsync" || method.MethodKind == MethodKind.ExplicitInterfaceImplementation
                && method.ExplicitInterfaceImplementations.Any(member => member.Name == "HandleAsync"));

        Dictionary<ISymbol, INamedTypeSymbol?> CommitCandidates(CancellationToken ct)
        {
            // This graph is an inexpensive candidate filter. Null means at least two distinct types. It
            // deliberately ignores branches and binding details, which the proof checks before reporting.
            var candidates = new Dictionary<ISymbol, INamedTypeSymbol?>(SymbolEqualityComparer.Default);
            var pending = new Queue<(ISymbol Method, INamedTypeSymbol? Aggregate)>(_commits.Select(commit => ((ISymbol)commit.Caller, (INamedTypeSymbol?)commit.Aggregate)));

            while (pending.Count != 0)
            {
                ct.ThrowIfCancellationRequested();
                var (method, aggregate) = pending.Dequeue();

                if (candidates.TryGetValue(method, out var previous))
                {
                    if (previous is null || Same(previous, aggregate))
                        continue;

                    aggregate = null;
                }

                candidates[method] = aggregate;

                if (calls.Callers(method) is not { } callers)
                    continue;

                foreach (var caller in callers)
                    pending.Enqueue((caller, aggregate));
            }

            return candidates;
        }

        IEnumerable<(INamedTypeSymbol Handler, IMethodSymbol Method, bool Command)> Entries(CancellationToken ct)
        {
            var entries = new Dictionary<ISymbol, (INamedTypeSymbol Handler, IMethodSymbol Method, bool Command)>(SymbolEqualityComparer.Default);

            foreach (var type in compilation.GetSymbolsWithName(_ => true, SymbolFilter.Type, ct).OfType<INamedTypeSymbol>())
            {
                ct.ThrowIfCancellationRequested();

                if (type.IsAbstract || !type.DeclaringSyntaxReferences.Any(declaration => Feature(declaration.SyntaxTree) is not null))
                    continue;

                foreach (var contract in type.AllInterfaces)
                {
                    if (contract.OriginalDefinition.MetadataName is not ("IRequestHandler`1" or "IRequestHandler`2")
                        || !PortiaComponentRoles.Is(contract, PortiaComponentRoles.Handler))
                    {
                        continue;
                    }

                    var request = contract.TypeArguments[0];
                    var command = ApplicationProject.IsContractIn(request, "Commands")
                        && (_readOnly is null || !request.AllInterfaces.Contains(_readOnly, SymbolEqualityComparer.Default));

                    foreach (var member in contract.GetMembers("HandleAsync"))
                    {
                        if (type.FindImplementationForInterfaceMember(member) is not IMethodSymbol { Locations.Length: > 0 } handler
                            || !handler.Locations[0].IsInSource)
                        {
                            continue;
                        }

                        var method = handler.OriginalDefinition;

                        if (!entries.TryGetValue(method, out var previous) || command && !previous.Command
                            || command == previous.Command && string.CompareOrdinal(type.Name, previous.Handler.Name) < 0)
                        {
                            entries[method] = (type, method, command);
                        }
                    }
                }
            }

            return entries.Values.OrderBy(entry => entry.Method.Locations[0].SourceTree!.FilePath, StringComparer.Ordinal)
                .ThenBy(entry => entry.Method.Locations[0].SourceSpan.Start);
        }

        enum CommitDisposition { Unknown, Conditional, Commit }

        sealed record CommitRequest(IMethodSymbol Caller, SyntaxNode Site, INamedTypeSymbol Aggregate);

        sealed class BoundaryProof(
            Compilation compilation,
            Dictionary<ISymbol, INamedTypeSymbol?> commitCandidates,
            HashSet<ISymbol> replayCandidates,
            IReadOnlyDictionary<IMethodSymbol, IMethodBodyOperation> boundBodies,
            IEnumerable<CommitRequest> commits,
            IEnumerable<(IMethodSymbol Caller, SyntaxNode Site)> replays,
            CancellationToken ct
        )
        {
            readonly Dictionary<(SyntaxTree Tree, TextSpan Span), CommitRequest> _commits = commits.ToDictionary(commit => Key(commit.Site));
            readonly HashSet<(SyntaxTree Tree, TextSpan Span)> _replays = [.. replays.Select(replay => Key(replay.Site))];
            readonly Dictionary<IMethodSymbol, ControlFlowGraph?> _graphs = [with(SymbolEqualityComparer.Default)];
            readonly Dictionary<IMethodSymbol, (CommitRequest? First, CommitRequest? Second)> _forwarded = [with(SymbolEqualityComparer.Default)];
            readonly HashSet<IMethodSymbol> _replayVisited = [with(SymbolEqualityComparer.Default)];

            public (CommitRequest First, CommitRequest Second)? CommitPair(IMethodSymbol method)
            {
                if (boundBodies.TryGetValue(method, out var body) && body.BlockBody is { } blockBody
                    && HasSingleTargetReturns(blockBody))
                {
                    return null;
                }

                foreach (var block in Blocks(method))
                {
                    var proof = Commits(block, 0);

                    if (proof is ({ } first, { } second))
                        return (first, second);
                }

                return null;
            }

            bool HasSingleTargetReturns(IBlockOperation body)
            {
                // A sequence of guarded returns cannot combine writes from different return branches.
                // Check the bound calls before allocating a flow graph for a handler with this shape.
                if (body.Operations.Length < 2 || body.Operations[body.Operations.Length - 1] is not IReturnOperation last)
                    return false;

                for (var index = 0; index < body.Operations.Length - 1; index++)
                {
                    ct.ThrowIfCancellationRequested();

                    if (body.Operations[index] is not IConditionalOperation { WhenFalse: null } guard
                        || (guard.WhenTrue is IBlockOperation { Operations.Length: 1 } earlyBlock ? earlyBlock.Operations[0] : guard.WhenTrue)
                            is not IReturnOperation early
                        || !HasAtMostOneTarget(guard.Condition, allowCommit: false) || !HasAtMostOneTarget(early, allowCommit: true))
                    {
                        return false;
                    }
                }

                return HasAtMostOneTarget(last, allowCommit: true);
            }

            bool HasAtMostOneTarget(IOperation operation, bool allowCommit)
            {
                INamedTypeSymbol? first = null;

                foreach (var call in operation.DescendantsAndSelf().OfType<IInvocationOperation>())
                {
                    INamedTypeSymbol? aggregate;

                    if (_commits.TryGetValue(Key(call.Syntax), out var direct))
                        aggregate = direct.Aggregate;
                    else if (Target(call) is not { } target || !commitCandidates.TryGetValue(target, out aggregate))
                        continue;

                    if (!allowCommit || aggregate is null || first is not null && !Same(first, aggregate))
                        return false;

                    first ??= aggregate;
                }

                return true;
            }

            public IEnumerable<SyntaxNode> Replays(IMethodSymbol method)
            {
                var pending = new Stack<IMethodSymbol>();
                pending.Push(method);

                while (pending.Count != 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var current = pending.Pop();

                    if (!_replayVisited.Add(current))
                        continue;

                    foreach (var invocation in Blocks(current).SelectMany(Invocations))
                    {
                        if (_replays.Remove(Key(invocation.Syntax)))
                            yield return invocation.Syntax;

                        if (Target(invocation) is { } target && replayCandidates.Contains(target))
                            pending.Push(target);
                    }
                }
            }

            (CommitRequest? First, CommitRequest? Second) Commits(BasicBlock block, int depth)
            {
                CommitRequest? first = null;

                foreach (var invocation in Invocations(block))
                {
                    ct.ThrowIfCancellationRequested();

                    if (!CompletesInSequence(invocation.Syntax) || InRetryOrExceptionRegion(invocation.Syntax))
                        continue;

                    var proof = _commits.TryGetValue(Key(invocation.Syntax), out var direct) ? (direct, null)
                        : Target(invocation) is { } target && commitCandidates.ContainsKey(target) ? Forwarded(target, depth) : default;

                    if (proof.Item1 is not { } reached)
                        continue;

                    if (first is not null && !Same(first.Aggregate, reached.Aggregate))
                        return (first, reached);

                    first ??= reached;

                    if (proof.Item2 is { } second)
                        return (first, second);
                }

                return (first, null);
            }

            (CommitRequest? First, CommitRequest? Second) Forwarded(IMethodSymbol method, int depth)
            {
                // Limit search on pathological forwarding chains. Cache fully examined helpers and break cycles
                // before descending. The root still checks the actual call path and every commit site it reports.
                if (depth >= 16)
                    return default;

                if (_forwarded.TryGetValue(method, out var cached))
                    return cached;

                _forwarded.Add(method, default);
                var blocks = Blocks(method).Take(2).ToArray();
                var proof = blocks.Length == 1 ? Commits(blocks[0], depth + 1) : default;
                _forwarded[method] = proof;
                return proof;
            }

            IEnumerable<BasicBlock> Blocks(IMethodSymbol method) => Graph(method)?.Blocks
                .Where(block => block.Kind == BasicBlockKind.Block && block.IsReachable) ?? [];

            ControlFlowGraph? Graph(IMethodSymbol method)
            {
                if (_graphs.TryGetValue(method, out var cached))
                    return cached;

                ct.ThrowIfCancellationRequested();
                var graph = boundBodies.TryGetValue(method, out var body) ? ControlFlowGraph.Create(body, ct) : BuildGraph(method);
                _graphs.Add(method, graph);
                return graph;
            }

            ControlFlowGraph? BuildGraph(IMethodSymbol method)
            {
                var syntax = method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(ct);
                return syntax switch
                {
                    { ContainsDiagnostics: true } => null,
                    MethodDeclarationSyntax { Body: not null } or MethodDeclarationSyntax { ExpressionBody: not null } =>
                        ControlFlowGraph.Create(syntax, compilation.GetSemanticModel(syntax.SyntaxTree), ct),
                    LocalFunctionStatementSyntax when method.ContainingSymbol is IMethodSymbol parent
                        && Graph(parent.OriginalDefinition) is { } outer && outer.LocalFunctions.Contains(method, SymbolEqualityComparer.Default) =>
                        outer.GetLocalFunctionControlFlowGraph(method, ct),
                    _ => null
                };
            }

            static IEnumerable<IInvocationOperation> Invocations(BasicBlock block)
            {
                foreach (var operation in block.Operations)
                {
                    foreach (var invocation in operation.DescendantsAndSelf().OfType<IInvocationOperation>())
                        yield return invocation;
                }

                if (block.BranchValue is { } value)
                {
                    foreach (var invocation in value.DescendantsAndSelf().OfType<IInvocationOperation>())
                        yield return invocation;
                }
            }

            IMethodSymbol? Target(IInvocationOperation invocation)
            {
                var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
                return Same(method.ContainingAssembly, compilation.Assembly) && !method.IsAbstract && !method.IsVirtual
                    && (!method.IsOverride || method.IsSealed) && method.MethodKind is MethodKind.Ordinary or MethodKind.LocalFunction
                    ? method.OriginalDefinition : null;
            }

            static bool CompletesInSequence(SyntaxNode syntax)
            {
                var current = syntax;

                while (true)
                {
                    switch (current.Parent)
                    {
                        case ParenthesizedExpressionSyntax parentheses:
                            current = parentheses;
                            break;
                        case MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ConfigureAwait", Parent: InvocationExpressionSyntax configured } access
                            when access.Expression == current:
                            current = configured;
                            break;
                        case AwaitExpressionSyntax or ReturnStatementSyntax or ArrowExpressionClauseSyntax:
                            return true;
                        default:
                            return false;
                    }
                }
            }

            static bool InRetryOrExceptionRegion(SyntaxNode syntax) => syntax.Ancestors()
                .TakeWhile(ancestor => ancestor is not (BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax))
                .Any(ancestor => ancestor is ForStatementSyntax or CommonForEachStatementSyntax or WhileStatementSyntax
                    or DoStatementSyntax or TryStatementSyntax);

            static (SyntaxTree Tree, TextSpan Span) Key(SyntaxNode syntax) => (syntax.SyntaxTree, syntax.Span);
        }
    }
}
