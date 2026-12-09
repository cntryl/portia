using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Cntryl.Portia;

// Syntax predicates run on every node of every edited file, and whatever they accept is bound again on every
// compilation, so each one admits only syntax that could possibly matter.
static class SyntaxFilters
{
    // A reference to a named type written in a type position: a declaration, signature, generic argument,
    // construction, cast, pattern, or typeof. Identifiers in ordinary expressions are TypeSyntax too, but they
    // name values, and binding every one of them was the dominant cost of event discovery. Wrappers such as
    // arrays, nullables, and tuples are skipped because the named types inside them are visited themselves,
    // and so are the parts of a qualified name, which is visited whole.
    public static bool IsTypeReference(SyntaxNode node) => node switch
    {
        PredefinedTypeSyntax or ArrayTypeSyntax or NullableTypeSyntax or PointerTypeSyntax or TupleTypeSyntax
            or RefTypeSyntax or ScopedTypeSyntax or FunctionPointerTypeSyntax or OmittedTypeArgumentSyntax => false,
        NameSyntax { Parent: QualifiedNameSyntax or AliasQualifiedNameSyntax } => false,
        // An implicitly typed local names no type; whatever it holds is written at its construction or signature.
        IdentifierNameSyntax { IsVar: true } => false,
        TypeSyntax type => SyntaxFacts.IsInTypeOnlyContext(type) || NamesTypeInExpression(type),
        _ => false
    };

    // Places the parser reads a type as an expression: a type pattern in a switch (`case E:`, `E => ...`) and the
    // receiver of a static member (`E.Create()`). Each still references the type itself.
    static bool NamesTypeInExpression(TypeSyntax type) => type is NameSyntax && type.Parent switch
    {
        ConstantPatternSyntax or CaseSwitchLabelSyntax => true,
        MemberAccessExpressionSyntax access => access.Expression == type,
        _ => false
    };

    // The type a reference from IsTypeReference names. Asking the semantic model about syntax inside a method
    // binds and flow-analyzes the entire method, and a feature project names events in most handler bodies.
    // A name is instead bound on its own, in the scope at its position; anything that does not resolve to a
    // type that way is asked about in place, so the answer is the one the compiler gives.
    public static ITypeSymbol? ReferencedType(SemanticModel model, TypeSyntax type)
    {
        if (!InMethodBody(type))
            return model.GetTypeInfo(type).Type;

        var named = SyntaxFacts.IsInTypeOnlyContext(type)
            ? model.GetSpeculativeTypeInfo(type.SpanStart, type, SpeculativeBindingOption.BindAsTypeOrNamespace).Type
            : model.GetSpeculativeSymbolInfo(type.SpanStart, type, SpeculativeBindingOption.BindAsExpression)
                .Symbol as ITypeSymbol;
        return named is null or { TypeKind: TypeKind.Error } ? model.GetTypeInfo(type).Type : named;
    }

    static bool InMethodBody(SyntaxNode node)
    {
        for (var current = node.Parent; current is not null and not BaseTypeDeclarationSyntax; current = current.Parent)
        {
            if (current is BlockSyntax or ArrowExpressionClauseSyntax)
                return true;
        }

        return false;
    }

    // A class or record that could derive from a Portia base type or implement one of its interfaces.
    public static bool HasBaseList(SyntaxNode node) =>
        node is ClassDeclarationSyntax { BaseList: not null } or RecordDeclarationSyntax { BaseList: not null };

    // A declaration without bases can acquire a role only from another part. Plain DTO/value
    // classes cannot implement Portia contracts, and binding thousands of them on each edit is waste.
    public static bool HasBaseListOrPartial(SyntaxNode node) => node is TypeDeclarationSyntax type
                                                                && (type.BaseList is not null ||
                                                                    type.Modifiers.Any(SyntaxKind.PartialKeyword));
}

// The simple names of every public domain event a referenced Portia assembly declares. A type reference whose
// name is not among them cannot be an external event, so it is never bound. Metadata assembly symbols are
// shared across the compilations of one project while its references are unchanged, so each assembly is
// walked once, not on every edit.
static class ReferencedEventNames
{
    static readonly ConditionalWeakTable<IAssemblySymbol, HashSet<string>> ByAssembly = new();
    static readonly ConditionalWeakTable<Compilation, EventNameFilter> ByCompilation = new();

    // A compact, source-ordered index lives as long as its syntax tree. It stores only names
    // and spans, leaving the same tree usable with a different set of referenced assemblies.
    static readonly ConditionalWeakTable<SyntaxTree, NamedReference[]> ByTree = new();

    readonly record struct NamedReference(string Name, TextSpan Span);

    sealed record EventNameFilter(HashSet<string>? Names)
    {
        public bool IsEmpty => Names is { Count: 0 };
        public bool Matches(string name) => Names is null || Names.Contains(name);
    }

    public static IEnumerable<(INamedTypeSymbol Type, TypeSyntax Syntax)> ExternalTypes(
        GeneratorSyntaxContext context,
        CancellationToken ct
    )
    {
        var model = context.SemanticModel;
        var filter = ByCompilation.GetValue(model.Compilation, Create);

        // Compilations that reference no event types never need a retained index of their files.
        if (filter.IsEmpty)
            yield break;

        var root = context.Node;

        foreach (var reference in ByTree.GetValue(root.SyntaxTree, Read))
        {
            ct.ThrowIfCancellationRequested();

            if (!filter.Matches(reference.Name))
                continue;

            var span = reference.Span;
            var node = root.FindNode(span, getInnermostNodeForTie: true);

            while (node is not null && !(node.Span == span && SyntaxFilters.IsTypeReference(node)))
                node = node.Parent is { } parent && parent.Span == span ? parent : null;

            if (node is TypeSyntax syntax
                && SyntaxFilters.ReferencedType(model, syntax) is INamedTypeSymbol type
                && !SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, model.Compilation.Assembly))
            {
                yield return (type, syntax);
            }
        }
    }

    static NamedReference[] Read(SyntaxTree tree)
    {
        var references = new List<NamedReference>();

        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            if (!SyntaxFilters.IsTypeReference(node))
                continue;

            var name = node switch
            {
                QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
                AliasQualifiedNameSyntax qualified => qualified.Name.Identifier.ValueText,
                SimpleNameSyntax simple => simple.Identifier.ValueText,
                _ => string.Empty
            };

            if (name.Length != 0)
                references.Add(new NamedReference(name, node.Span));
        }

        return references.ToArray();
    }

    static EventNameFilter Create(Compilation compilation)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);

        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols)
            names.UnionWith(ByAssembly.GetValue(assembly, EventNames));

        // Resolve written aliases once. A namespace or unresolved target requires a conservative scan.
        foreach (var tree in compilation.SyntaxTrees)
        {
            foreach (var directive in tree.GetRoot()
                         .DescendantNodes(static node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                         .OfType<UsingDirectiveSyntax>())
            {
                if (directive.Alias is not { } alias)
                    continue;

                var model = compilation.GetSemanticModel(tree);

                if (model.GetDeclaredSymbol(directive)?.Target is not INamedTypeSymbol { TypeKind: not TypeKind.Error } target)
                    return new EventNameFilter(null);

                if (DerivesFromDomainEvent(target))
                    _ = names.Add(alias.Name.Identifier.ValueText);
            }
        }

        return new EventNameFilter(names);
    }

    static HashSet<string> EventNames(IAssemblySymbol assembly) =>
        new(PublicEvents(assembly, CancellationToken.None).Select(static type => type.Name), StringComparer.Ordinal);

    public static IEnumerable<INamedTypeSymbol> PublicEvents(IAssemblySymbol assembly, CancellationToken ct)
    {
        if (!assembly.Modules.Any(module => module.ReferencedAssemblySymbols.Any(reference =>
                reference.Name == "Portia.Abstractions")))
        {
            yield break;
        }

        var pending = new Stack<INamespaceOrTypeSymbol>();
        pending.Push(assembly.GlobalNamespace);

        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var container = pending.Pop();

            if (container is INamespaceSymbol space)
            {
                foreach (var child in space.GetNamespaceMembers())
                    pending.Push(child);
            }

            // Metadata exposes nested types without loading methods, properties, or fields.
            foreach (var type in container.GetTypeMembers())
            {
                pending.Push(type);

                if (type.DeclaredAccessibility == Accessibility.Public && DerivesFromDomainEvent(type))
                    yield return type;
            }
        }
    }

    static bool DerivesFromDomainEvent(INamedTypeSymbol type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (SymbolNames.Is(current, "Cntryl.Portia.DomainEvent"))
                return true;
        }

        return false;
    }
}
