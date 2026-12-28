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
        "Command handler '{0}' can save more than once on one path (aggregate types: {1}, {2}). Save the aggregate once and use a reactor for follow-up commands.",
        "PortiaStructure", DiagnosticSeverity.Error, true, customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    static readonly DiagnosticDescriptor ForeignCommit = new("PORTIA219", "Feature requests another feature's aggregate commit",
        "Feature '{0}' requests a commit for '{1}', owned by feature '{2}'. Dispatch the owning command at the entry point, or from a reactor after the first owner's commit.",
        "PortiaStructure", DiagnosticSeverity.Warning, true);

    static readonly DiagnosticDescriptor RawEventStream = new("PORTIA220", "Application accesses a raw event stream",
        "{0}", "PortiaStructure", DiagnosticSeverity.Warning, true,
        customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    static readonly DiagnosticDescriptor CommandDispatch = new("PORTIA221", "Command handler dispatches another command",
        "A command handler dispatches another command. Dispatch the owning command at the entry point, or from a reactor after the first owner's commit.",
        "PortiaStructure", DiagnosticSeverity.Warning, true, customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    static readonly DiagnosticDescriptor UnusedOutcome = new("PORTIA222", "Operation result is ignored",
        "The result of '{0}' is ignored. Return the outcome or handle failure explicitly.",
        "PortiaStructure", DiagnosticSeverity.Warning, true);

    static readonly DiagnosticDescriptor RepeatedCommit = new("PORTIA223", "Command can repeat an aggregate commit in a loop",
        "This loop can reach the aggregate save again in the same command execution. Save once or fan out separate commands from a reactor or queue.",
        "PortiaStructure", DiagnosticSeverity.Error, true, customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    static readonly DiagnosticDescriptor ConditionalMultipleCommits = new("PORTIA224", "Command can save more than once with CommitOnSuccess",
        "Command handler '{0}' can save more than once on one path if CommitOnSuccess succeeds (aggregate types: {1}, {2}). Save once and use a reactor for follow-up commands.",
        "PortiaStructure", DiagnosticSeverity.Warning, true, customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    static readonly DiagnosticDescriptor ConditionalRepeatedCommit = new("PORTIA225", "Loop can repeat a conditional aggregate save",
        "This loop can reach CommitOnSuccess again after a successful save. Save once or fan out separate commands from a reactor or queue.",
        "PortiaStructure", DiagnosticSeverity.Warning, true, customTags: [WellKnownDiagnosticTags.CompilationEnd]);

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
        readonly INamedTypeSymbol? _requestBus = compilation.GetTypeByMetadataName("Cntryl.Portia.IRequestBus");
        readonly INamedTypeSymbol? _busExtensions = compilation.GetTypeByMetadataName("Cntryl.Portia.RequestBusExtensions");
        readonly INamedTypeSymbol? _valueTask = compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask`1");
        readonly ConcurrentDictionary<SyntaxTree, string?> _featureByTree = new();
        readonly ConcurrentDictionary<INamedTypeSymbol, string?> _ownerByType = new(SymbolEqualityComparer.Default);
        readonly ConcurrentBag<CommitRequest> _commits = [];
        readonly ConcurrentBag<(IMethodSymbol Caller, SyntaxNode Site)> _replays = [];
        readonly ConcurrentBag<(IMethodSymbol Caller, SyntaxNode Site)> _dispatches = [];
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

            var executes = name == "ExecuteAsync" && Implements(method, _executor, name);
            var dispatches = IsCommandDispatch(invocation, name);

            if ((executes || dispatches) && Feature(invocation.Syntax.SyntaxTree) is not null
                && IgnoresOutcome(invocation, context.CancellationToken))
            {
                context.ReportDiagnostic(Diagnostic.Create(UnusedOutcome, invocation.Syntax.GetLocation(), name));
            }

            if (dispatches && Caller(context, invocation) is { } dispatcher)
            {
                _dispatches.Add((dispatcher, invocation.Syntax));
                RememberBody(dispatcher, invocation);
            }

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
                : executes ? Disposition(invocation) : CommitDisposition.Unknown;

            if (disposition == CommitDisposition.Unknown)
                return;

            if (Feature(invocation.Syntax.SyntaxTree) is { } caller && _ownerByType.GetOrAdd(aggregate, Owner) is { } owner
                && caller != owner)
            {
                context.ReportDiagnostic(Diagnostic.Create(ForeignCommit, invocation.Syntax.GetLocation(), caller, aggregate.Name, owner));
            }

            if (Caller(context, invocation) is { } command)
            {
                _commits.Add(new CommitRequest(command, invocation.Syntax, aggregate, disposition));
                RememberBody(command, invocation);
            }
        }

        bool IsCommandDispatch(IInvocationOperation invocation, string name)
        {
            var method = invocation.TargetMethod;

            if (!(name == "SendAsync" && Same((method.ReducedFrom ?? method).ContainingType, _busExtensions)
                || name == "DispatchAsync" && Implements(method, _requestBus, name)))
            {
                return false;
            }

            var request = name == "DispatchAsync"
                ? invocation.Arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == 0)?.Value
                : invocation.Arguments.FirstOrDefault(argument => argument.Parameter?.Name == "request")?.Value;

            while (request is IConversionOperation { IsImplicit: true, OperatorMethod: null } conversion)
                request = conversion.Operand;

            return request?.Type is INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct, IsAbstract: false } type
                && IsClosed(type) && !IsReadOnly(type);
        }

        bool IsReadOnly(ITypeSymbol type) => _readOnly is not null && type.AllInterfaces.Contains(_readOnly, SymbolEqualityComparer.Default);

        bool IgnoresOutcome(IInvocationOperation invocation, CancellationToken ct)
        {
            IOperation operation = invocation;

            if (operation.Parent is IInvocationOperation { TargetMethod.Name: "ConfigureAwait" } configure
                && configure.Instance == operation && Same(configure.TargetMethod.ContainingType.OriginalDefinition, _valueTask))
            {
                operation = configure;
            }

            if (operation.Parent is not IAwaitOperation { Type.OriginalDefinition: { } result } awaited
                || !(Same(result, _result) || Same(result, _typedResult)))
            {
                return false;
            }

            if (awaited.Parent is IExpressionStatementOperation
                or ISimpleAssignmentOperation { Target: IDiscardOperation, Parent: IExpressionStatementOperation })
            {
                return true;
            }

            var local = awaited.Parent switch
            {
                IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator } => declarator.Symbol,
                ISimpleAssignmentOperation { Target: ILocalReferenceOperation reference, Parent: IExpressionStatementOperation } => reference.Local,
                _ => null
            };

            if (local is null || ReadsResult(awaited, local))
                return false;

            if (local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(ct).FirstAncestorOrSelf<BlockSyntax>() is not { } scope
                || invocation.SemanticModel is not { } model)
            {
                return false;
            }

            var flow = model.AnalyzeDataFlow(scope);
            return flow is { Succeeded: true } && !flow.ReadInside.Contains(local, SymbolEqualityComparer.Default);
        }

        // A bound read is sufficient for PORTIA222. Avoid running Roslyn's whole-block
        // data-flow analysis for each result in a sequence of guarded calls.
        static bool ReadsResult(IAwaitOperation awaited, ILocalSymbol local)
        {
            var parent = awaited.Parent;

            while (parent is not (null or IBlockOperation))
                parent = parent.Parent;

            if (parent is not IBlockOperation block)
                return false;

            foreach (var operation in block.Operations)
            {
                var result = operation switch
                {
                    IConditionalOperation guard => TestedResult(guard.Condition, out _),
                    IReturnOperation returned => returned.ReturnedValue,
                    _ => null
                };

                if (result is ILocalReferenceOperation read && Same(read.Local, local))
                    return true;
            }

            return false;
        }

        static IOperation? TestedResult(IOperation? condition, out bool negated)
        {
            negated = false;

            if (condition is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not, OperatorMethod: null } not)
            {
                negated = true;
                condition = not.Operand;
            }

            return condition is IPropertyReferenceOperation { Property.Name: "IsSuccess" } check ? check.Instance : null;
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

            foreach (var operation in lambda.Body.Descendants())
            {
                if (operation is IInvocationOperation { Instance: IParameterReferenceOperation parameter } call
                    && Same(parameter.Parameter, lambda.Symbol.Parameters[0]) && InCallback(call, lambda))
                {
                    return outcome.TargetMethod.Name switch
                    {
                        "Commit" => CommitDisposition.Commit,
                        "CommitOnSuccess" => ResultDisposition(outcome.Arguments[0].Value),
                        _ => CommitDisposition.Unknown
                    };
                }
            }

            return CommitDisposition.Unknown;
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

            if (_commits.IsEmpty && _replays.IsEmpty && _dispatches.IsEmpty)
                return;

            var commits = _commits.ToDictionary(commit => Key(commit.Site));
            var certain = CallingMethods(commits.Values.Where(commit => !commit.Conditional).Select(commit => commit.Caller), context.CancellationToken);
            var conditional = CallingMethods(commits.Values.Where(commit => commit.Conditional).Select(commit => commit.Caller), context.CancellationToken);
            var replays = FindCallSites(_replays, context.CancellationToken);
            var dispatches = FindCallSites(_dispatches, context.CancellationToken);

            if (!replays.Candidates.Any(CouldImplementHandler) && !dispatches.Candidates.Any(CouldImplementHandler)
                && !certain.Any(CouldImplementHandler) && !conditional.Any(CouldImplementHandler))
            {
                return;
            }

            // Share the Roslyn graphs, but keep the helper summaries separate. Each search keeps
            // only the first two saves, so including a conditional call can hide a later error.
            var graphs = new Dictionary<IMethodSymbol, ControlFlowGraph?>(SymbolEqualityComparer.Default);
            var proof = new BoundaryProof(compilation, _bodies, graphs, commits, certain, null, context.CancellationToken);
            var withConditional = new BoundaryProof(compilation, _bodies, graphs, commits, certain, conditional, context.CancellationToken);

            foreach (var (handler, method, command) in Entries(context.CancellationToken))
            {
                if (command && (certain.Contains(method) || conditional.Contains(method)))
                {
                    var (pair, repeated) = certain.Contains(method) ? proof.CommitPaths(method) : default;

                    if (conditional.Contains(method) && (pair is null || repeated is null))
                    {
                        var possible = withConditional.CommitPaths(method);

                        if (possible.Pair is { } candidate && (candidate.First.Request.Conditional || candidate.Second.Request.Conditional))
                            pair ??= candidate;

                        if (possible.Repeated is { Request.Conditional: true })
                            repeated ??= possible.Repeated;
                    }

                    if (pair is { } saves)
                    {
                        var pairRule = saves.First.Request.Conditional || saves.Second.Request.Conditional ? ConditionalMultipleCommits : MultipleCommits;
                        var sameSite = Key(saves.First.Request.Site) == Key(saves.Second.Request.Site);
                        context.ReportDiagnostic(Diagnostic.Create(pairRule, method.Locations[0],
                            [(sameSite ? saves.First.Call : saves.First.Request.Site).GetLocation(),
                             (sameSite ? saves.Second.Call : saves.Second.Request.Site).GetLocation()], properties: null,
                            handler.Name, saves.First.Request.Aggregate.Name, saves.Second.Request.Aggregate.Name));
                    }

                    if (repeated is { } loop)
                    {
                        var loopRule = loop.Request.Conditional ? ConditionalRepeatedCommit : RepeatedCommit;
                        context.ReportDiagnostic(Diagnostic.Create(loopRule, loop.Call.GetLocation()));
                    }
                }

                foreach (var read in proof.ReachableCalls(method, replays))
                {
                    context.ReportDiagnostic(Diagnostic.Create(RawEventStream, read.GetLocation(),
                        "A unary request handler reaches the raw event replay API. Use a read model for query data or hydrate an aggregate for a decision."));
                }

                if (command)
                {
                    foreach (var dispatch in proof.ReachableCalls(method, dispatches))
                        context.ReportDiagnostic(Diagnostic.Create(CommandDispatch, dispatch.GetLocation()));
                }
            }
        }

        CallSites FindCallSites(IEnumerable<(IMethodSymbol Caller, SyntaxNode Site)> sites, CancellationToken ct)
        {
            var starts = new List<ISymbol>();
            var remaining = new HashSet<(SyntaxTree Tree, TextSpan Span)>();

            foreach (var (caller, site) in sites)
            {
                ct.ThrowIfCancellationRequested();
                remaining.Add(Key(site));
                starts.Add(caller);
            }

            return new CallSites(CallingMethods(starts, ct), remaining);
        }

        HashSet<ISymbol> CallingMethods(IEnumerable<ISymbol> starts, CancellationToken ct)
        {
            var candidates = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            var pending = new Queue<ISymbol>(starts);

            while (pending.Count != 0)
            {
                ct.ThrowIfCancellationRequested();
                var method = pending.Dequeue();

                if (!candidates.Add(method) || calls.Callers(method) is not { } callers)
                    continue;

                foreach (var caller in callers)
                    pending.Enqueue(caller);
            }

            return candidates;
        }

        static bool CouldImplementHandler(ISymbol symbol) => symbol is IMethodSymbol method
            && (method.Name == "HandleAsync" || method.MethodKind == MethodKind.ExplicitInterfaceImplementation
                && method.ExplicitInterfaceImplementations.Any(member => member.Name == "HandleAsync"));

        IEnumerable<(INamedTypeSymbol Handler, IMethodSymbol Method, bool Command)> Entries(CancellationToken ct)
        {
            var entries = new Dictionary<ISymbol, (INamedTypeSymbol Handler, IMethodSymbol Method, bool Command)>(SymbolEqualityComparer.Default);

            foreach (var type in compilation.GetSymbolsWithName(_ => true, SymbolFilter.Type, ct).OfType<INamedTypeSymbol>())
            {
                ct.ThrowIfCancellationRequested();

                if (type.IsAbstract || type.AllInterfaces.IsEmpty
                    || !type.DeclaringSyntaxReferences.Any(declaration => Feature(declaration.SyntaxTree) is not null))
                {
                    continue;
                }

                foreach (var contract in type.AllInterfaces)
                {
                    if (contract.OriginalDefinition.MetadataName is not ("IRequestHandler`1" or "IRequestHandler`2")
                        || !PortiaComponentRoles.Is(contract, PortiaComponentRoles.Handler))
                    {
                        continue;
                    }

                    var request = contract.TypeArguments[0];
                    var command = ApplicationProject.IsContractIn(request, "Commands") && !IsReadOnly(request);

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

        sealed record CommitRequest(IMethodSymbol Caller, SyntaxNode Site, INamedTypeSymbol Aggregate, CommitDisposition Disposition)
        {
            public bool Conditional => Disposition == CommitDisposition.Conditional;
        }

        readonly record struct CommitStep(CommitRequest Request, SyntaxNode Call, bool ReturnsResult = true);

        sealed record CallSites(HashSet<ISymbol> Candidates, HashSet<(SyntaxTree Tree, TextSpan Span)> Remaining)
        {
            public HashSet<IMethodSymbol> Visited { get; } = [with(SymbolEqualityComparer.Default)];
        }

        static (SyntaxTree Tree, TextSpan Span) Key(SyntaxNode node) => (node.SyntaxTree, node.Span);

        sealed class BoundaryProof(
            Compilation compilation,
            IReadOnlyDictionary<IMethodSymbol, IMethodBodyOperation> boundBodies,
            Dictionary<IMethodSymbol, ControlFlowGraph?> graphs,
            Dictionary<(SyntaxTree Tree, TextSpan Span), CommitRequest> commits,
            HashSet<ISymbol> certain,
            HashSet<ISymbol>? conditional,
            CancellationToken ct
        )
        {
            readonly Dictionary<IMethodSymbol, (CommitStep? First, CommitStep? Second)> _forwarded = [with(SymbolEqualityComparer.Default)];
            // Compilation-end visits handlers sequentially. Reuse the block index and
            // traversal buffers across handlers and across the searches within a handler.
            readonly Dictionary<BasicBlock, CommitStep> _firstByBlock = [];
            readonly HashSet<BasicBlock> _visited = [];
            readonly Stack<BasicBlock> _pending = new();

            public ((CommitStep First, CommitStep Second)? Pair, CommitStep? Repeated) CommitPaths(IMethodSymbol method)
            {
                if (boundBodies.TryGetValue(method, out var body))
                {
                    if (conditional is not null && body.BlockBody is { } block && TryGuardedSaves(block, out var guarded))
                        return (guarded, null);

                    if (body.BlockBody is { } blockBody && HasSingleTargetReturns(blockBody) || HasAtMostOneCommit(body, out _))
                        return default;
                }

                _firstByBlock.Clear();
                (CommitStep First, CommitStep Second)? pair = null;
                CommitStep? repeated = null;

                foreach (var block in Blocks(method))
                {
                    var proof = Commits(block, 0);

                    if (proof.First is not { } first)
                        continue;

                    if (pair is null && proof.Second is { } second)
                        pair = (first, second);
                    else if (pair is null)
                        _firstByBlock.Add(block, first);

                    if (repeated is null)
                    {
                        if (InRepeatableLoop(first.Call) && CanRepeat(block, first))
                            repeated = first;
                        else if (proof.Second is { } next && InRepeatableLoop(next.Call) && CanRepeat(block, next))
                            repeated = next;
                    }

                    if (pair is not null && repeated is not null)
                        return (pair, repeated);
                }

                if (pair is null && _firstByBlock.Count > 1)
                {
                    // Walk the graph once to see which blocks can be reached before any save. A merge
                    // may require an earlier save even when a different call ran on each incoming path.
                    var beforeFirstCommit = BeforeFirstCommit(method);

                    foreach (var save in _firstByBlock)
                    {
                        if (EarlierCommit(save.Key, unconditional: beforeFirstCommit.Contains(save.Key)) is not { } earlier)
                            continue;

                        pair = (earlier, save.Value);
                        break;
                    }
                }

                return (pair, repeated);
            }

            CommitStep? EarlierCommit(BasicBlock block, bool unconditional)
            {
                _visited.Clear();
                _pending.Clear();
                _pending.Push(block);

                while (_pending.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();

                    foreach (var edge in _pending.Pop().Predecessors)
                    {
                        var source = edge.Source;

                        if (!CanFollow(edge) || source == block || unconditional && source.ConditionKind != ControlFlowConditionKind.None
                            && source.BranchValue?.ConstantValue.HasValue != true)
                        {
                            continue;
                        }

                        if (_firstByBlock.TryGetValue(source, out var save) && !RequiresDiscard(edge, save))
                            return save;

                        if (_visited.Add(source))
                            _pending.Push(source);
                    }
                }

                return null;
            }

            HashSet<BasicBlock> BeforeFirstCommit(IMethodSymbol method)
            {
                var visited = new HashSet<BasicBlock>();
                // Exception handling regions may have no explicit incoming control-flow edge.
                var pending = new Stack<BasicBlock>(Graph(method)!.Blocks.Where(block => block.IsReachable && block.Predecessors.IsEmpty));

                while (pending.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var current = pending.Pop();

                    if (!visited.Add(current) || _firstByBlock.ContainsKey(current))
                        continue;

                    PushSuccessors(current, pending);
                }

                return visited;
            }

            bool CanRepeat(BasicBlock start, CommitStep save)
            {
                _visited.Clear();
                _pending.Clear();
                PushSuccessors(start, _pending, save);

                while (_pending.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var block = _pending.Pop();

                    if (block == start)
                        return true;

                    if (_visited.Add(block))
                        PushSuccessors(block, _pending);
                }

                return false;
            }

            static void PushSuccessors(BasicBlock block, Stack<BasicBlock> pending, CommitStep? save = null)
            {
                Push(block.ConditionalSuccessor);
                Push(block.FallThroughSuccessor);

                void Push(ControlFlowBranch? edge)
                {
                    if (edge is not null && CanFollow(edge) && (save is null || !RequiresDiscard(edge, save.Value)))
                        pending.Push(edge.Destination!);
                }
            }

            // Only CommitOnSuccess ties the returned success bit to the save. Commit can persist
            // a refusal, and a helper can replace the executor's result before returning it.
            static bool RequiresDiscard(ControlFlowBranch edge, CommitStep save)
            {
                var block = edge.Source;

                if (!save.Request.Conditional || !save.ReturnsResult || block.ConditionKind == ControlFlowConditionKind.None)
                    return false;

                var result = TestedResult(block.BranchValue, out var negated);
                var condition = edge.IsConditionalSuccessor == (block.ConditionKind == ControlFlowConditionKind.WhenTrue);
                return condition == negated && result is not null && IsResultOf(block, result, save.Call);
            }

            static bool IsResultOf(BasicBlock block, IOperation? result, SyntaxNode call)
            {
                if (result is ILocalReferenceOperation read)
                {
                    // Require the immediately preceding assignment. An intervening write or a
                    // call taking the local by reference can invalidate the connection.
                    var last = block.Operations.LastOrDefault();

                    if (last is IExpressionStatementOperation statement)
                        last = statement.Operation;

                    if (last is not ISimpleAssignmentOperation { Target: ILocalReferenceOperation assigned } assignment
                        || !Same(assigned.Local, read.Local))
                    {
                        return false;
                    }

                    result = assignment.Value;
                }

                return IsCallResult(result, call);
            }

            static bool IsCallResult(IOperation? result, SyntaxNode call)
            {
                if (result is IAwaitOperation awaited)
                    result = awaited.Operation is IInvocationOperation { TargetMethod.Name: "ConfigureAwait", Instance: { } task } ? task : awaited.Operation;

                return result is IInvocationOperation && Key(result.Syntax) == Key(call);
            }

            static bool CanFollow(ControlFlowBranch? edge) => edge is { Source.IsReachable: true, Destination.IsReachable: true }
                && (edge.Source.ConditionKind == ControlFlowConditionKind.None
                    || edge.Source.BranchValue?.ConstantValue.Value is not bool condition
                    || edge.IsConditionalSuccessor == (condition == (edge.Source.ConditionKind == ControlFlowConditionKind.WhenTrue)));

            // The common two-call handler needs no flow graph when its only branch returns
            // the first result. Require one save per expression, including any source helpers
            // in the arguments. Leave other branches and transformed results to the graph.
            bool TryGuardedSaves(IBlockOperation body, out (CommitStep First, CommitStep Second)? pair)
            {
                pair = null;

                if (body.Operations.Length != 3
                    || body.Operations[0] is not IVariableDeclarationGroupOperation { Declarations.Length: 1 } group
                    || group.Declarations[0] is not { Declarators.Length: 1 } declaration
                    || declaration.Declarators[0] is not { Initializer.Value: IAwaitOperation start } local
                    || body.Operations[1] is not IConditionalOperation { WhenFalse: null } guard
                    || GuardReturn(guard) is not { ReturnedValue: ILocalReferenceOperation returned }
                    || body.Operations[2] is not IReturnOperation { ReturnedValue: IAwaitOperation end }
                    || TestedResult(guard.Condition, out var negated) is not ILocalReferenceOperation tested
                    || !Same(local.Symbol, tested.Local) || !Same(local.Symbol, returned.Local)
                    || SingleSave(start) is not { } first || SingleSave(end) is not { } second)
                {
                    return false;
                }

                if (negated || !first.Request.Conditional || !first.ReturnsResult)
                    pair = (first, second);

                return true;
            }

            CommitStep? SingleSave(IAwaitOperation awaited) =>
                HasAtMostOneCommit(awaited, out var save) && save is { } step && IsCallResult(awaited, step.Call) ? step : null;

            static IReturnOperation? GuardReturn(IConditionalOperation guard) =>
                (guard.WhenTrue is IBlockOperation { Operations.Length: 1 } block ? block.Operations[0] : guard.WhenTrue) as IReturnOperation;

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
                        || GuardReturn(guard) is not { } early
                        || !HasAtMostOneCommit(guard.Condition, out var condition) || condition is not null || !HasAtMostOneCommit(early, out _))
                    {
                        return false;
                    }
                }

                return HasAtMostOneCommit(last, out _);
            }

            bool HasAtMostOneCommit(IOperation operation, out CommitStep? save)
            {
                save = null;

                foreach (var descendant in operation.DescendantsAndSelf())
                {
                    if (descendant is not IInvocationOperation call)
                        continue;

                    var (first, second) = CommitCall(call, 0);

                    if (first is null)
                        continue;

                    if (save is not null || second is not null || InRepeatableLoop(call.Syntax))
                        return false;

                    save = first;
                }

                return true;
            }

            public IEnumerable<SyntaxNode> ReachableCalls(IMethodSymbol method, CallSites sites)
            {
                if (sites.Remaining.Count == 0 || !sites.Candidates.Contains(method))
                    yield break;

                var pending = new Stack<IMethodSymbol>();
                pending.Push(method);

                while (pending.Count != 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var current = pending.Pop();

                    if (!sites.Visited.Add(current))
                        continue;

                    foreach (var invocation in Blocks(current).SelectMany(Invocations))
                    {
                        if (sites.Remaining.Remove(Key(invocation.Syntax)))
                            yield return invocation.Syntax;

                        if (Target(invocation) is { } target && sites.Candidates.Contains(target))
                            pending.Push(target);
                    }
                }
            }

            (CommitStep? First, CommitStep? Second) Commits(BasicBlock block, int depth)
            {
                CommitStep? first = null;

                foreach (var invocation in Invocations(block))
                {
                    ct.ThrowIfCancellationRequested();

                    var (reached, second) = CommitCall(invocation, depth);

                    if (reached is null)
                        continue;

                    if (first is not null)
                        return (first, reached);

                    first = reached;

                    if (second is not null)
                        return (first, second);
                }

                return (first, null);
            }

            (CommitStep? First, CommitStep? Second) CommitCall(IInvocationOperation invocation, int depth)
            {
                var site = invocation.Syntax;
                commits.TryGetValue(Key(site), out var direct);
                var target = direct is null ? Target(invocation) : null;

                if (direct is null && (target is null || !certain.Contains(target) && conditional?.Contains(target) != true))
                    return default;

                if (conditional is null && direct is { Conditional: true })
                    return default;

                if (!CompletesInSequence(site) || InExceptionRegion(site))
                    return default;

                if (direct is not null)
                    return (new CommitStep(direct, site), null);

                var (first, second) = Forwarded(target!, depth);
                return (first is { } earlier ? earlier with { Call = site } : null,
                    second is { } later ? later with { Call = site } : null);
            }

            (CommitStep? First, CommitStep? Second) Forwarded(IMethodSymbol method, int depth)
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

                if (proof is ({ Request.Conditional: true, ReturnsResult: true } save, null)
                    && !IsResultOf(blocks[0], blocks[0].BranchValue, save.Call))
                {
                    proof.First = save with { ReturnsResult = false };
                }

                _forwarded[method] = proof;
                return proof;
            }

            IEnumerable<BasicBlock> Blocks(IMethodSymbol method) => Graph(method)?.Blocks
                .Where(block => block.Kind == BasicBlockKind.Block && block.IsReachable) ?? [];

            ControlFlowGraph? Graph(IMethodSymbol method)
            {
                if (graphs.TryGetValue(method, out var cached))
                    return cached;

                ct.ThrowIfCancellationRequested();
                var graph = boundBodies.TryGetValue(method, out var body) ? ControlFlowGraph.Create(body, ct) : BuildGraph(method);
                graphs.Add(method, graph);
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

            static bool InExceptionRegion(SyntaxNode syntax)
            {
                for (var node = syntax.Parent; node is not (null or BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax); node = node.Parent)
                {
                    if (node is TryStatementSyntax)
                        return true;
                }

                return false;
            }

            static bool InRepeatableLoop(SyntaxNode syntax)
            {
                for (var node = syntax.Parent; node is not (null or BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax); node = node.Parent)
                {
                    switch (node)
                    {
                        case CommonForEachStatementSyntax { Expression: ImplicitArrayCreationExpressionSyntax { Initializer.Expressions.Count: <= 1 } }:
                        case CommonForEachStatementSyntax { Expression: ArrayCreationExpressionSyntax { Initializer.Expressions.Count: <= 1 } }:
                            break;
                        case CommonForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax { Condition: null }:
                            return true;
                    }
                }

                return false;
            }
        }
    }
}
