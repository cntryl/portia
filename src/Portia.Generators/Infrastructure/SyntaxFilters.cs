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
    static readonly ConditionalWeakTable<Compilation, Func<string, bool>> ByCompilation = new();

    // Where each file names a type, by simple name. A tree outlives the compilations of an edit session and
    // is shared by every generator, so a file is walked once. Keeping a pipeline entry per type reference
    // instead held hundreds of megabytes in each generator of a feature project, nearly all of it for
    // names that are no event.
    static readonly ConditionalWeakTable<SyntaxTree, Dictionary<string, TextSpan[]>> ByTree = new();

    // The types a file names that are declared outside this compilation and whose simple name is a referenced
    // event's. One call covers a whole file: the transform of a pipeline over compilation units.
    public static IEnumerable<(INamedTypeSymbol Type, TypeSyntax Syntax)> ExternalTypes(
        GeneratorSyntaxContext context,
        CancellationToken ct
    )
    {
        var model = context.SemanticModel;
        var mayName = ByCompilation.GetValue(model.Compilation, Create);
        var tree = context.Node.SyntaxTree;
        SyntaxNode? root = null;
        var matches = new List<TextSpan>();

        foreach (var named in ByTree.GetValue(tree, Read))
        {
            if (mayName(named.Key))
                matches.AddRange(named.Value);
        }

        // Source order, so the first reference to a type is the one a diagnostic points at.
        matches.Sort();

        foreach (var span in matches)
        {
            ct.ThrowIfCancellationRequested();
            var node = (root ??= tree.GetRoot(ct)).FindNode(span, getInnermostNodeForTie: true);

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

    static Dictionary<string, TextSpan[]> Read(SyntaxTree tree)
    {
        var spans = new Dictionary<string, List<TextSpan>>(StringComparer.Ordinal);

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

            // A missing identifier in incomplete code names nothing and has no span to find again.
            if (name.Length == 0)
                continue;

            if (!spans.TryGetValue(name, out var found))
                spans.Add(name, found = []);

            found.Add(node.Span);
        }

        // The index lives as long as its tree, so it keeps exactly-sized arrays, not growable lists.
        var index = new Dictionary<string, TextSpan[]>(spans.Count, StringComparer.Ordinal);

        foreach (var named in spans)
            index.Add(named.Key, [.. named.Value]);

        return index;
    }

    static Func<string, bool> Create(Compilation compilation)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);

        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols)
            names.UnionWith(ByAssembly.GetValue(assembly, EventNames));

        // A handler/value alias must not disable event-name filtering for the entire project.
        // Resolve aliases once, add names that actually alias events, and keep the conservative
        // fallback for namespaces or unresolved targets whose members cannot be narrowed here.

        foreach (var tree in compilation.SyntaxTrees)
        {
            var aliases = tree.GetRoot()
                .DescendantNodes(node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                .OfType<UsingDirectiveSyntax>().Where(directive => directive.Alias is not null).ToArray();

            if (aliases.Length == 0)
                continue;

            var model = compilation.GetSemanticModel(tree);

            foreach (var directive in aliases)
            {
                if (model.GetDeclaredSymbol(directive)?.Target is not INamedTypeSymbol
                    {
                        TypeKind: not TypeKind.Error
                    } target)
                {
                    return static _ => true;
                }

                if (DerivesFromDomainEvent(target))
                    _ = names.Add(directive.Alias!.Name.Identifier.ValueText);
            }
        }

        return names.Contains;
    }

    static HashSet<string> EventNames(IAssemblySymbol assembly)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);

        if (!assembly.Modules.Any(module => module.ReferencedAssemblySymbols.Any(reference =>
                reference.Name == "Portia.Abstractions")))
        {
            return names;
        }


        var pending = new Stack<INamespaceOrTypeSymbol>();
        pending.Push(assembly.GlobalNamespace);

        while (pending.Count > 0)
        {
            foreach (var member in pending.Pop().GetMembers())
            {
                if (member is INamespaceOrTypeSymbol container)
                    pending.Push(container);

                if (member is INamedTypeSymbol { DeclaredAccessibility: Accessibility.Public } type
                    && DerivesFromDomainEvent(type))
                {
                    _ = names.Add(type.Name);
                }
            }
        }


        return names;
    }

    static bool DerivesFromDomainEvent(INamedTypeSymbol type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.Name == "DomainEvent" && current.ContainingNamespace?.ToDisplayString() == "Cntryl.Portia")
                return true;
        }

        return false;
    }
}
