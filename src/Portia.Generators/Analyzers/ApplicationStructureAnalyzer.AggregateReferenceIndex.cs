using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cntryl.Portia;

public sealed partial class ApplicationStructureAnalyzer
{
#pragma warning disable CA1001 // Uses only synchronous Wait and Release, which do not allocate a wait handle.
    sealed class AggregateReferenceIndex(Compilation compilation, ApplicationProject project)
#pragma warning restore CA1001
    {
        readonly SemaphoreSlim _catalogBuilder = new(1, 1);
        Dictionary<string, Feature>? _catalog;

        public bool Contains(string feature, INamedTypeSymbol target, SemanticModel model, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var catalog = Volatile.Read(ref _catalog) ?? PublishCatalog(ct);
            return catalog.TryGetValue(feature, out var files) && files.OwnedTypes(compilation, model, ct)
                .Contains(target.OriginalDefinition);
        }

        Dictionary<string, Feature> PublishCatalog(CancellationToken ct)
        {
            _catalogBuilder.Wait(ct);

            try
            {
                if (_catalog is { } completed)
                    return completed;

                var catalog = new Dictionary<string, Feature>(StringComparer.Ordinal);

                foreach (var tree in compilation.SyntaxTrees)
                {
                    ct.ThrowIfCancellationRequested();
                    var path = project.RelativePath(tree);

                    if (ApplicationProject.FeatureRole(path) != "Aggregates")
                        continue;

                    if (!catalog.TryGetValue(path[1], out var feature))
                        catalog.Add(path[1], feature = new Feature());

                    feature.Files.Add(tree, path.Length >= 5 && path[3] == "Entities");
                }

                ct.ThrowIfCancellationRequested();
                Volatile.Write(ref _catalog, catalog);
                return catalog;
            }
            finally
            {
                _catalogBuilder.Release();
            }
        }

#pragma warning disable CA1001 // Uses only synchronous Wait and Release, which do not allocate a wait handle.
        sealed class Feature
#pragma warning restore CA1001
        {
            public Dictionary<SyntaxTree, bool> Files { get; } = [];
            readonly SemaphoreSlim _builder = new(1, 1);
            ImmutableHashSet<INamedTypeSymbol>? _ownedTypes;

            public ImmutableHashSet<INamedTypeSymbol> OwnedTypes(Compilation compilation, SemanticModel current, CancellationToken ct)
            {
                if (Volatile.Read(ref _ownedTypes) is { } owned)
                    return owned;

                _builder.Wait(ct);

                try
                {
                    if (_ownedTypes is { } completed)
                        return completed;

                    owned = Build(compilation, current, ct);
                    ct.ThrowIfCancellationRequested();
                    Volatile.Write(ref _ownedTypes, owned);
                    return owned;
                }
                finally
                {
                    _builder.Release();
                }
            }

            ImmutableHashSet<INamedTypeSymbol> Build(Compilation compilation, SemanticModel current, CancellationToken ct)
            {
                var models = new Dictionary<SyntaxTree, SemanticModel> { [current.SyntaxTree] = current };
                var owned = ImmutableHashSet.CreateBuilder<INamedTypeSymbol>(SymbolEqualityComparer.Default);
                var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
                var pending = new Queue<SyntaxReference>();

                foreach (var file in Files)
                {
                    ct.ThrowIfCancellationRequested();

                    if (file.Value)
                        continue;

                    var tree = file.Key;

                    foreach (var declaration in TopLevelDeclarations(tree.GetRoot(ct)).OfType<TypeDeclarationSyntax>())
                    {
                        if (declaration.BaseList is null && !declaration.Modifiers.Any(SyntaxKind.PartialKeyword)
                            || Model(tree).GetDeclaredSymbol(declaration, ct) is not INamedTypeSymbol aggregate
                            || !ApplicationProject.DerivesFrom(aggregate, "Cntryl.Portia.Aggregate"))
                        {
                            continue;
                        }

                        var type = aggregate.OriginalDefinition;

                        if (seen.Add(type))
                            Visit(type, type.DeclaringSyntaxReferences);
                    }
                }

                while (pending.Count != 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var declaration = pending.Dequeue();
                    var model = Model(declaration.SyntaxTree);

                    foreach (var node in declaration.GetSyntax(ct).DescendantNodes(static node => node is not BinaryExpressionSyntax))
                    {
                        ct.ThrowIfCancellationRequested();

                        if (node is SimpleNameSyntax name)
                            Bind(name, model);
                        else if (node is BinaryExpressionSyntax expression)
                            VisitBinary(expression, model);
                    }
                }

                return owned.ToImmutable();

                void VisitBinary(BinaryExpressionSyntax expression, SemanticModel model)
                {
                    // A binary expression made only of literals and qualified values has one lookup
                    // scope. Cache ownership only after binding proves the access is a static
                    // field or property on its qualifying type.
                    var operands = expression.DescendantNodes(
                        static node => node is BinaryExpressionSyntax or ParenthesizedExpressionSyntax);

                    foreach (var operand in operands)
                    {
                        ct.ThrowIfCancellationRequested();

                        if (operand is BinaryExpressionSyntax or ParenthesizedExpressionSyntax or LiteralExpressionSyntax
                            || operand is MemberAccessExpressionSyntax
                            { Expression: IdentifierNameSyntax, Name: IdentifierNameSyntax } access
                            && access.IsKind(SyntaxKind.SimpleMemberAccessExpression))
                        {
                            continue;
                        }

                        foreach (var name in expression.DescendantNodes().OfType<SimpleNameSyntax>())
                            Bind(name, model);

                        return;
                    }

                    (string Qualifier, string Member)? firstStaticValue = null;
                    HashSet<(string Qualifier, string Member)>? otherStaticValues = null;

                    foreach (var access in operands.OfType<MemberAccessExpressionSyntax>())
                    {
                        ct.ThrowIfCancellationRequested();
                        var qualifier = (IdentifierNameSyntax)access.Expression;
                        var name = (qualifier.Identifier.Text, access.Name.Identifier.Text);

                        if (name == firstStaticValue || otherStaticValues?.Contains(name) == true)
                            continue;

                        if (BindStaticValue(qualifier, access.Name, model))
                        {
                            if (firstStaticValue is null)
                                firstStaticValue = name;
                            else
                                (otherStaticValues ??= []).Add(name);
                        }
                    }
                }

                bool BindStaticValue(IdentifierNameSyntax qualifier, SimpleNameSyntax memberName, SemanticModel model)
                {
                    // Lookup can prove that both names reach the same type without binding the entire expression.
                    // Aliases, shadowed names and values without a public declaration use ordinary symbol binding.
                    var qualifiers = model.LookupSymbols(qualifier.SpanStart, name: qualifier.Identifier.ValueText);

                    if (qualifiers.Length == 1 && qualifiers[0] is INamedTypeSymbol
                        { TypeKind: TypeKind.Class, IsStatic: true, IsGenericType: false } type
                        && type.Name == qualifier.Identifier.ValueText)
                    {
                        var members = type.GetMembers(memberName.Identifier.ValueText);

                        if (members.Length == 1 && members[0] is { DeclaredAccessibility: Accessibility.Public } value
                            && value is IFieldSymbol { IsStatic: true }
                                or IPropertySymbol { IsStatic: true, GetMethod.DeclaredAccessibility: Accessibility.Public })
                        {
                            Track(type);
                            return true;
                        }
                    }

                    var receiver = Bind(qualifier, model);
                    var member = Bind(memberName, model);
                    return receiver is INamedTypeSymbol { IsStatic: true }
                           && member is IFieldSymbol { IsStatic: true } or IPropertySymbol { IsStatic: true }
                           && SymbolEqualityComparer.Default.Equals(receiver, member.ContainingType);
                }

                ISymbol? Bind(SimpleNameSyntax node, SemanticModel model)
                {
                    ct.ThrowIfCancellationRequested();
                    // Symbol info resolves an alias to its target. Alias info also handles uses in incomplete code.
                    var referenced = model.GetSymbolInfo(node, ct).Symbol ?? model.GetAliasInfo(node, ct)?.Target;
                    Track(referenced);
                    return referenced;
                }

                void Track(ISymbol? referenced)
                {
                    var target = referenced as INamedTypeSymbol ?? referenced?.ContainingType;

                    while (target?.ContainingType is { } outer)
                        target = outer;

                    target = target?.OriginalDefinition;

                    if (target is not null && seen.Add(target))
                    {
                        var declarations = target.DeclaringSyntaxReferences;

                        if (declarations.Any(reference => Files.ContainsKey(reference.SyntaxTree))
                            && !ApplicationProject.IsRequest(target)
                            && !ApplicationProject.DerivesFrom(target, "Cntryl.Portia.DomainEvent")
                            && !PortiaComponentRoles.IsComponent(target) && !PortiaComponentRoles.IsBootstrap(target))
                        {
                            Visit(target, declarations);
                        }
                    }
                }

                void Visit(INamedTypeSymbol type, ImmutableArray<SyntaxReference> declarations)
                {
                    owned.Add(type);

                    foreach (var declaration in declarations)
                    {
                        if (Files.ContainsKey(declaration.SyntaxTree))
                            pending.Enqueue(declaration);
                    }
                }

                SemanticModel Model(SyntaxTree tree)
                {
                    if (!models.TryGetValue(tree, out var model))
                    {
#pragma warning disable RS1030 // A changed document can depend on aggregate ownership in other files.
                        models.Add(tree, model = compilation.GetSemanticModel(tree));
#pragma warning restore RS1030
                    }

                    return model;
                }
            }
        }
    }
}
