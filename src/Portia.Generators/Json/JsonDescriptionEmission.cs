using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cntryl.Portia;

// Read standard attributes at compile time, including metadata from referenced contracts.
// The emitted resolver contains only type comparisons and string literals.
static class JsonDescriptionEmission
{
    internal static string? Description(ISymbol symbol)
    {
        var attributes = Bound(symbol);
        var description = attributes.FirstOrDefault(attribute =>
                SymbolNames.Is(attribute, "System.ComponentModel.DescriptionAttribute"))
            ?.ConstructorArguments.FirstOrDefault().Value as string;

        if (!string.IsNullOrWhiteSpace(description))
            return description;

        var display = attributes.FirstOrDefault(attribute =>
            SymbolNames.Is(attribute, "System.ComponentModel.DataAnnotations.DisplayAttribute"));
        // Resource-backed display descriptions require application-owned localization.

        if (display?.NamedArguments.Any(argument => argument.Key == "ResourceType" && !argument.Value.IsNull) == true)
            return null;

        description =
            display?.NamedArguments.FirstOrDefault(argument => argument.Key == "Description").Value.Value as string;

        if (!string.IsNullOrWhiteSpace(description))
            return description;

        if (symbol is IPropertySymbol property)
        {
            if (property.OverriddenProperty is { } overridden && Description(overridden) is { } inherited)
                return inherited;

            foreach (var constructor in property.ContainingType.InstanceConstructors)
            {
                var parameter = constructor.Parameters.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, property.Name, StringComparison.OrdinalIgnoreCase) &&
                    SymbolEqualityComparer.Default.Equals(candidate.Type, property.Type));

                if (parameter is not null && Description(parameter) is { } parameterText)
                    return parameterText;
            }
        }

        return symbol is INamedTypeSymbol { BaseType: { } baseType } ? Description(baseType) : null;
    }

    internal static string Body(IEnumerable<ITypeSymbol> roots)
    {
        var (outerNames, outerAttributes) = (TypeNameCache, AttributeCache);
        var names = new Dictionary<ITypeSymbol, string>(SymbolEqualityComparer.Default);
        var attributes = new Dictionary<ISymbol, AttributeData[]>(SymbolEqualityComparer.Default);
        TypeNameCache ??= names;
        AttributeCache ??= attributes;

        try
        {
            return Emit(roots);
        }
        finally
        {
            (TypeNameCache, AttributeCache) = (outerNames, outerAttributes);
        }
    }

    // One facts graph per compilation: every declaration asks for its own type's facts, and their subtrees overlap
    // almost entirely, so each type's node, validation and facts are built once. Symbols live as long as their
    // compilation, which is what the table is keyed by.
    static readonly ConditionalWeakTable<Compilation, FactsGraph> Graphs = new();

    /// <summary>The contract facts for <paramref name="type"/> alone, as an expression, or null when it has none.</summary>
    internal static string? Facts(ITypeSymbol type, Compilation compilation)
    {
        var graph = Graphs.GetValue(compilation, static _ => new FactsGraph());

        lock (graph)
        {
            var key = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);

            if (graph.Facts.TryGetValue(key, out var known))
                return known;

            var (outerNames, outerAttributes, outerCompilation) = (TypeNameCache, AttributeCache, CurrentCompilation);
            TypeNameCache = graph.Names;
            AttributeCache = graph.Attributes;
            CurrentCompilation = compilation;

            try
            {
                _ = Nodes([type], graph.Nodes);
                var root = new Dictionary<ITypeSymbol, Node>(SymbolEqualityComparer.Default) { [key] = graph.Nodes[key] };
                var facts = Blocks(root, type, graph).TryGetValue(Type(type), out var block) ? block : null;
                graph.Facts[key] = facts;
                return facts;
            }
            finally
            {
                (TypeNameCache, AttributeCache, CurrentCompilation) = (outerNames, outerAttributes, outerCompilation);
            }
        }
    }

    // The compilation whose facts are being written, so attributes are bound only when their names could matter.
    [ThreadStatic] static Compilation? CurrentCompilation;

    static IEnumerable<AttributeData> RequiredWhen(ISymbol member) =>
        CurrentCompilation is { } compilation && !ContractAttributeNames.MayDescribe(member, compilation)
            ? []
            : RequiredWhenShape.Attributes(member);

    static ImmutableArray<AttributeData> Bound(ISymbol symbol) =>
        CurrentCompilation is { } compilation && !ContractAttributeNames.MayDescribe(symbol, compilation)
            ? []
            : symbol.GetAttributes();

    sealed class FactsGraph
    {
        readonly HashSet<ITypeSymbol> _open = [with(SymbolEqualityComparer.Default)];

        // A type validates when it or anything it reaches has validation rules. Answers are memoized unless they were
        // reached through a type still being decided (a cycle); those are recomputed when next asked.
        internal bool Validates(ITypeSymbol type) => Validates(type.WithNullableAnnotation(NullableAnnotation.NotAnnotated), out _);

        bool Validates(ITypeSymbol type, out bool provisional)
        {
            provisional = false;

            if (Validated.TryGetValue(type, out var known))
                return known;

            if (!Nodes.TryGetValue(type, out var node))
                return false;

            if (!_open.Add(type))
            {
                provisional = true;
                return false;
            }

            var result = OwnValidation(node, this);

            foreach (var child in node.Children)
            {
                if (result)
                    break;

                result = Validates(child.WithNullableAnnotation(NullableAnnotation.NotAnnotated), out var childProvisional);
                provisional |= childProvisional;
            }

            _ = _open.Remove(type);

            if (result || !provisional)
                Validated[type] = result;

            return result;
        }

        internal Dictionary<ITypeSymbol, bool> Validated { get; } = [with(SymbolEqualityComparer.Default)];
        internal Dictionary<ITypeSymbol, Node> Nodes { get; } = [with(SymbolEqualityComparer.Default)];
        internal Dictionary<ITypeSymbol, bool> OwnValidation { get; } = [with(SymbolEqualityComparer.Default)];
        internal Dictionary<ITypeSymbol, string?> Facts { get; } = [with(SymbolEqualityComparer.Default)];
        internal Dictionary<ITypeSymbol, string> Names { get; } = [with(SymbolEqualityComparer.Default)];
        internal Dictionary<ISymbol, AttributeData[]> Attributes { get; } = [with(SymbolEqualityComparer.Default)];
    }

    static string Emit(IEnumerable<ITypeSymbol> roots)
    {
        var blocks = Blocks(Nodes(roots), null, null);
        var body = new StringBuilder(blocks.Sum(block => block.Key.Length * 2 + block.Value.Length + 40) + 12);

        foreach (var block in blocks)
        {
            _ = body.Append("if (type == typeof(").Append(block.Key).Append(block.Value.StartsWith("throw ", StringComparison.Ordinal)
                ? ")) { " + block.Value + "; }\n"
                : ")) { return " + block.Value + "; }\n");
        }

        return body.Append("return null;").ToString();
    }

    // Each type's facts as an expression: a metadata object, or a throw for a shape that cannot be described.
    // Validation propagates from every reachable type, so the walk always covers the whole graph; text is built only
    // for 'only' when given, because building every reachable type's facts per type is quadratic in shared types.
    static SortedDictionary<string, string> Blocks(Dictionary<ITypeSymbol, Node> nodes, ITypeSymbol? only, FactsGraph? graph)
    {
        // Only getters on paths to validation are needed. Editorial metadata must not cause
        // arbitrary getters to execute during dispatch, or inflate generated code for plain DTOs.
        Func<ITypeSymbol, bool> reachesValidation;

        if (graph is not null)
        {
            reachesValidation = type => graph.Validates(type);
        }
        else
        {
            var validated = new HashSet<ITypeSymbol>(nodes.Values.Where(node => OwnValidation(node, null)).Select(node => node.Type),
                SymbolEqualityComparer.Default);
            bool changed;
            do
            {
                changed = false;

                foreach (var node in nodes.Values)
                {
                    if (node.Children.Any(child =>
                            validated.Contains(child.WithNullableAnnotation(NullableAnnotation.NotAnnotated))))
                    {
                        changed |= validated.Add(node.Type);
                    }
                }
            } while (changed);

            reachesValidation = type => validated.Contains(type.WithNullableAnnotation(NullableAnnotation.NotAnnotated));
        }

        var blocks = new SortedDictionary<string, string>(StringComparer.Ordinal);
        // One set of buffers for the whole graph. A buffer per type and per member, each grown from empty and
        // copied into the next, allocated many times the size of the metadata written.
        var facts = new StringBuilder();
        var members = new StringBuilder();
        var memberFacts = new StringBuilder();

        foreach (var node in nodes.Values)
        {
            var type = node.Type;

            if (type is not (INamedTypeSymbol or IArrayTypeSymbol) ||
                only is not null && !SymbolEqualityComparer.Default.Equals(type, only))
            {
                continue;
            }

            var unsupported = node.Members.FirstOrDefault(member => Attributes(member).Any(attribute =>
                attribute.ConstructorArguments.FirstOrDefault().Kind == TypedConstantKind.Type &&
                (SymbolNames.Is(attribute, "System.ComponentModel.DataAnnotations.RangeAttribute") ||
                 SymbolNames.Is(attribute, "System.ComponentModel.DefaultValueAttribute"))));

            if (unsupported is not null)
            {
                blocks[Type(type)] = "throw new global::System.InvalidOperationException(" +
                                     Literal("Type-converter attribute on '" + type.ToDisplayString() + "." +
                                             unsupported.Name +
                                             "' is unsupported. Use numeric Range bounds or literal DefaultValue.") +
                                     ")";
                continue;
            }


            facts.Clear();
            AppendFacts(facts, type);

            if (reachesValidation(type))
                facts.AppendLine("HasValidation = true,");


            if (node.Elements is not null && reachesValidation(type))
            {
                facts.Append("Elements = static value => ").Append(node.Elements).AppendLine(",")
                    .Append("ElementType = typeof(").Append(Type(node.Children[0])).AppendLine("),");
            }

            members.Clear();

            foreach (var member in node.Members.OrderBy(member => member.Name, StringComparer.Ordinal))
            {
                var memberType = member is IPropertySymbol property ? property.Type : ((IFieldSymbol)member).Type;

                if (memberType.IsRefLikeType || memberType.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer)
                    continue;

                memberFacts.Clear();
                AppendFacts(memberFacts, member);
                var rules = ValidationRules(member).ToArray();

                if (rules.Length > 0)
                {
                    memberFacts.Append(
                            "Rules = new global::System.ComponentModel.DataAnnotations.ValidationAttribute[] { ")
                        .Append(string.Join(", ", rules)).AppendLine(" },");
                }

                if (rules.Length > 0 && CountExpression(memberType) is { } count)
                    memberFacts.Append("Count = static value => ").Append(count).AppendLine(",");

                var conditions = RequiredWhen(member)
                    .Select(attribute => RequiredWhenShape.Resolve((INamedTypeSymbol)type, member, attribute))
                    .Where(shape => shape is not null).ToArray();

                if (conditions.Length > 0)
                {
                    memberFacts.AppendLine("RequiredWhen = new global::Cntryl.Portia.PortiaRequiredWhen[] {");

                    foreach (var condition in conditions)
                    {
                        memberFacts.Append("new(").Append(Literal(condition!.Selector)).Append(", ")
                            .Append(Literal(condition.Value)).Append(", static value => ((")
                            .Append(Type(type)).Append(")value).@").Append(condition.Selector).AppendLine("),");
                    }

                    memberFacts.AppendLine("},");
                }


                var validates = rules.Length > 0 || conditions.Length > 0 ||
                                reachesValidation(memberType);

                if (validates)
                    memberFacts.AppendLine("HasValidation = true,");


                if (validates &&
                    (member is IFieldSymbol || member is IPropertySymbol
                    {
                        GetMethod.DeclaredAccessibility: Accessibility.Public
                    }))
                {
                    memberFacts.Append("GetValue = static value => ((").Append(Type(type)).Append(")value).@")
                        .Append(member.Name).AppendLine(",");
                }

                AppendBindingFacts(memberFacts, member, memberType, (INamedTypeSymbol)type);

                if (memberFacts.Length == 0)
                    continue;

                var jsonName = Attributes(member).FirstOrDefault(attribute =>
                        SymbolNames.Is(attribute, "System.Text.Json.Serialization.JsonPropertyNameAttribute"))
                    ?.ConstructorArguments.FirstOrDefault().Value as string;

                if (jsonName is not null)
                    memberFacts.Append("JsonName = ").Append(Literal(jsonName)).AppendLine(",");

                members.Append("new(").Append(Literal(member.Name)).Append(", typeof(").Append(Type(memberType))
                    .AppendLine(")) {").Append(memberFacts).AppendLine("},");
            }


            if (members.Length > 0)
            {
                facts.AppendLine("Members = new global::Cntryl.Portia.PortiaContractMemberMetadata[] {").Append(members)
                    .AppendLine("},");
            }

            if (facts.Length == 0)
                continue;


            if (type.Locations.Any(location => location.IsInSource))
                facts.AppendLine("IsSourceDefinition = true,");

            var name = Type(type);
            blocks[name] = facts.Insert(0, ")) { ").Insert(0, name)
                .Insert(0, "new global::Cntryl.Portia.PortiaContractMetadata(typeof(").Append(" }").ToString();
        }

        return blocks;
    }

    internal static string[] ContractTypes(IEnumerable<ITypeSymbol> roots) => Nodes(roots).Keys
        .OfType<INamedTypeSymbol>().Select(type => Type(type.OriginalDefinition)).Distinct(StringComparer.Ordinal)
        .ToArray();

    static bool OwnValidation(Node node, FactsGraph? graph)
    {
        if (graph is not null && graph.OwnValidation.TryGetValue(node.Type, out var known))
            return known;

        var own = node.Members.Any(member => ValidationRules(member).Any() || RequiredWhen(member).Any());

        graph?.OwnValidation[node.Type] = own;

        return own;
    }

    static Dictionary<ITypeSymbol, Node> Nodes(IEnumerable<ITypeSymbol> roots, Dictionary<ITypeSymbol, Node>? into = null)
    {
        var nodes = into ?? [with(SymbolEqualityComparer.Default)];
        var pending = new Queue<ITypeSymbol>(roots);

        while (pending.Count > 0)
        {
            var type = pending.Dequeue().WithNullableAnnotation(NullableAnnotation.NotAnnotated);

            if (nodes.ContainsKey(type) || type.IsRefLikeType ||
                type.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer or TypeKind.TypeParameter)
            {
                continue;
            }

            var node = new Node(type);
            nodes.Add(type, node);

            if (type is IArrayTypeSymbol array)
            {
                node.Children.Add(array.ElementType);
                node.Elements =
                    "global::System.Linq.Enumerable.Cast<object?>((global::System.Collections.IEnumerable)value)";
            }
            else if (type is INamedTypeSymbol named && !named.IsUnboundGenericType)
            {
                var interfaces = named.AllInterfaces.Prepend(named).ToArray();
                var dictionary = interfaces.FirstOrDefault(candidate =>
                    SymbolNames.Is(candidate, "System.Collections.Generic.IDictionary`2") ||
                    SymbolNames.Is(candidate, "System.Collections.Generic.IReadOnlyDictionary`2"));
                var enumerable = interfaces.FirstOrDefault(candidate =>
                    candidate.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T);

                if (dictionary is not null)
                {
                    node.Children.Add(dictionary.TypeArguments[1]);
                    node.Elements =
                        "global::System.Linq.Enumerable.Select((global::System.Collections.Generic.IEnumerable<global::System.Collections.Generic.KeyValuePair<" +
                        Type(dictionary.TypeArguments[0]) + ", " + Type(dictionary.TypeArguments[1]) +
                        ">>)value, static pair => (object?)pair.Value)";
                }
                else if (enumerable is not null && named.SpecialType != SpecialType.System_String)
                {
                    node.Children.Add(enumerable.TypeArguments[0]);
                    node.Elements =
                        "global::System.Linq.Enumerable.Cast<object?>((global::System.Collections.IEnumerable)value)";
                }
                else if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
                {
                    node.Children.Add(named.TypeArguments[0]);
                }
                else if (named.SpecialType == SpecialType.None &&
                         named.TypeKind is not (TypeKind.Delegate or TypeKind.Error) &&
                         !InSystemNamespace(named))
                {
                    var names = new HashSet<string>(StringComparer.Ordinal);

                    for (var current = named; current is not null; current = current.BaseType)
                    {
                        foreach (var member in current.GetMembers())
                        {
                            if (member.IsStatic || member.DeclaredAccessibility != Accessibility.Public ||
                                !names.Add(member.Name))
                            {
                                continue;
                            }

                            if (member is IPropertySymbol { IsIndexer: false } property)
                            {
                                node.Members.Add(member);
                                node.Children.Add(property.Type);
                            }
                            else if (member is IFieldSymbol field)
                            {
                                node.Members.Add(member);
                                node.Children.Add(field.Type);
                            }
                        }
                    }


                    foreach (var attribute in Bound(named))
                    {
                        if (SymbolNames.Is(attribute, "System.Text.Json.Serialization.JsonDerivedTypeAttribute") &&
                            attribute.ConstructorArguments.FirstOrDefault().Value is ITypeSymbol derived)
                        {
                            node.Children.Add(derived);
                        }
                    }
                }
            }


            foreach (var child in node.Children)
                pending.Enqueue(child);
        }


        return nodes;
    }

    static bool InSystemNamespace(INamedTypeSymbol type)
    {
        var space = type.ContainingNamespace;

        while (space is { IsGlobalNamespace: false, ContainingNamespace.IsGlobalNamespace: false })
            space = space.ContainingNamespace;

        return space is { IsGlobalNamespace: false, Name: "System" };
    }

    sealed class Node(ITypeSymbol type)
    {
        internal ITypeSymbol Type { get; } = type;
        internal List<ISymbol> Members { get; } = [];
        internal List<ITypeSymbol> Children { get; } = [];
        internal string? Elements { get; set; }
    }

    // A contract graph names the same few types at every member, and formatting one costs about a kilobyte.
    // Names are kept for the walk in progress only: symbols must not outlive their compilation.
    [ThreadStatic] static Dictionary<ITypeSymbol, string>? TypeNameCache;

    static string Type(ITypeSymbol type)
    {
        if (TypeNameCache is not { } names)
            return Format(type);

        if (!names.TryGetValue(type, out var name))
            names.Add(type, name = Format(type));

        return name;
    }

    // The fully qualified format writes no nullable annotations, so symbols equal but for those share a name.
    static string Format(ITypeSymbol type) => type.WithNullableAnnotation(NullableAnnotation.NotAnnotated)
        .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    internal static string? CountExpression(ITypeSymbol type)
    {
        if (type.SpecialType == SpecialType.System_String || type is IArrayTypeSymbol)
            return "((" + Type(type) + ")value).Length";


        if (type is not INamedTypeSymbol named)
            return null;

        var collection = named.AllInterfaces.Prepend(named).FirstOrDefault(candidate =>
            candidate.OriginalDefinition.ToDisplayString() is
                "System.Collections.Generic.ICollection<T>" or "System.Collections.Generic.IReadOnlyCollection<T>");
        return collection is null ? null : "((" + Type(collection) + ")value).Count";
    }

    // Every fact about a member starts from its attributes, including those its constructor parameter and
    // overridden property supply. They are gathered once per symbol for the walk in progress.
    [ThreadStatic] static Dictionary<ISymbol, AttributeData[]>? AttributeCache;

    static IEnumerable<AttributeData> Attributes(ISymbol symbol)
    {
        if (AttributeCache is not { } gathered)
            return Gather(symbol);

        if (!gathered.TryGetValue(symbol, out var attributes))
            gathered.Add(symbol, attributes = [.. Gather(symbol)]);

        return attributes;
    }

    static IEnumerable<AttributeData> Gather(ISymbol symbol)
    {
        var own = Bound(symbol);

        foreach (var attribute in own)
            yield return attribute;

        if (symbol is IPropertySymbol property)
        {
            var constructors = property.ContainingType.InstanceConstructors
                .Where(ctor => ctor.DeclaredAccessibility == Accessibility.Public).ToArray();
            var binding = constructors.FirstOrDefault(ctor => Bound(ctor).Any(attribute =>
                              SymbolNames.Is(attribute, "System.Text.Json.Serialization.JsonConstructorAttribute")))
                          ?? (constructors.Length == 1 ? constructors[0] : null);
            var parameter = binding?.Parameters.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, property.Name, StringComparison.OrdinalIgnoreCase) &&
                SymbolEqualityComparer.Default.Equals(candidate.Type, property.Type));

            if (parameter is not null)
            {
                foreach (var attribute in Bound(parameter))
                {
                    if (!own.Any(candidate =>
                            SymbolEqualityComparer.Default.Equals(candidate.AttributeClass, attribute.AttributeClass)))
                    {
                        yield return attribute;
                    }
                }
            }
        }

        if (symbol is IPropertySymbol { OverriddenProperty: { } overridden })
        {
            foreach (var attribute in Attributes(overridden))
            {
                if (!own.Any(candidate =>
                        SymbolEqualityComparer.Default.Equals(candidate.AttributeClass, attribute.AttributeClass)))
                {
                    yield return attribute;
                }
            }
        }
    }

    static void AppendBindingFacts(
        StringBuilder source,
        ISymbol member,
        ITypeSymbol memberType,
        INamedTypeSymbol contract
    )
    {
        var attributes = Attributes(member).ToArray();
        var defaultValue = attributes.FirstOrDefault(attribute =>
            SymbolNames.Is(attribute, "System.ComponentModel.DefaultValueAttribute"));

        if (defaultValue is { ConstructorArguments.Length: 1 })
        {
            source.Append("HasDefault = true, DefaultValue = ");

            if (defaultValue.ConstructorArguments[0].IsNull)
            {
                source.AppendLine("null,");
            }
            else
            {
                source.Append('(').Append(Type(memberType)).Append(")(")
                    .Append(Constant(defaultValue.ConstructorArguments[0])).AppendLine("),");
            }
        }


        var constructor = contract.InstanceConstructors
            .Where(ctor => ctor.DeclaredAccessibility == Accessibility.Public).ToArray();
        var binding = constructor.FirstOrDefault(ctor => Bound(ctor).Any(attribute =>
                          SymbolNames.Is(attribute, "System.Text.Json.Serialization.JsonConstructorAttribute")))
                      ?? (constructor.Length == 1 ? constructor[0] : null);
        var parameter = binding?.Parameters.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, member.Name, StringComparison.OrdinalIgnoreCase) &&
            SymbolEqualityComparer.Default.Equals(candidate.Type, memberType));
        var validates = ValidationRules(member).Any();

        if (parameter is not null && validates)
            source.AppendLine("ConstructorBound = true,");


        if (parameter is { HasExplicitDefaultValue: true })
        {
            source.Append("HasBindingDefault = true, BindingDefaultValue = ")
                .Append(Value(parameter.ExplicitDefaultValue, parameter.Type)).AppendLine(",");
        }
        else if (parameter is not null && validates)
        {
            source.Append("BindingDefaultValue = default(").Append(Type(parameter.Type)).AppendLine("),");
        }
        else if (parameter is null && KnownInitializer(member, memberType, binding) is { } initializer)
        {
            source.Append("HasBindingDefault = true, BindingDefaultValue = ").Append(initializer).AppendLine(",");
        }

        var ignore = attributes.FirstOrDefault(attribute =>
            SymbolNames.Is(attribute, "System.Text.Json.Serialization.JsonIgnoreAttribute"));
        var condition = ignore is null
            ? -1
            : ignore.NamedArguments.FirstOrDefault(argument => argument.Key == "Condition").Value.Value as int? ?? 1;

        if (condition is 1 or 5)
            source.AppendLine("Input = false,");

        if (condition is 1 or 4)
            source.AppendLine("Output = false,");
    }

    static string? KnownInitializer(ISymbol member, ITypeSymbol type, IMethodSymbol? constructor)
    {
        // Metadata must not instantiate a DTO or evaluate arbitrary constructor/initializer code.
        if (constructor is null || !constructor.IsImplicitlyDeclared)
            return null;

        var syntax = member.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
        var initializer = syntax switch
        {
            PropertyDeclarationSyntax property => property.Initializer?.Value,
            VariableDeclaratorSyntax field => field.Initializer?.Value,
            _ => null
        };

        if (initializer is LiteralExpressionSyntax literal)
        {
            if (literal.IsKind(SyntaxKind.DefaultLiteralExpression))
                return "default(" + Type(type) + ")";


            if (literal.Token.Value is null)
                return Value(null, type);

            var scalar = type is INamedTypeSymbol
            {
                OriginalDefinition.SpecialType: SpecialType.System_Nullable_T
            } nullable
                ? nullable.TypeArguments[0]
                : type;

            if (scalar.SpecialType == SpecialType.None && scalar.TypeKind != TypeKind.Enum)
                return literal.Token.Value is null && !type.IsValueType ? "null" : null;

            return "(" + Type(type) + ")(" + Value(literal.Token.Value, scalar) + ")";
        }


        var hasRule = ValidationRules(member).Any() || Attributes(member).Any(attribute =>
            SymbolNames.Is(attribute, "System.ComponentModel.DefaultValueAttribute"));

        if (initializer is null && hasRule && syntax is PropertyDeclarationSyntax { AccessorList: { } accessors } &&
            accessors.Accessors.All(accessor => accessor.Body is null && accessor.ExpressionBody is null))
        {
            return "default(" + Type(type) + ")";
        }

        return null;
    }

    internal static bool IsValidationAttribute(string? name) => name is
        "System.ComponentModel.DataAnnotations.RequiredAttribute" or
        "System.ComponentModel.DataAnnotations.RangeAttribute" or
        "System.ComponentModel.DataAnnotations.MinLengthAttribute" or
        "System.ComponentModel.DataAnnotations.MaxLengthAttribute" or
        "System.ComponentModel.DataAnnotations.StringLengthAttribute" or
        "System.ComponentModel.DataAnnotations.RegularExpressionAttribute" or
        "System.ComponentModel.DataAnnotations.EmailAddressAttribute" or
        "System.ComponentModel.DataAnnotations.UrlAttribute" or
        "Cntryl.Portia.DecimalStringRangeAttribute";

    static readonly string[] ValidationAttributes =
    [
        "System.ComponentModel.DataAnnotations.RequiredAttribute",
        "System.ComponentModel.DataAnnotations.RangeAttribute",
        "System.ComponentModel.DataAnnotations.MinLengthAttribute",
        "System.ComponentModel.DataAnnotations.MaxLengthAttribute",
        "System.ComponentModel.DataAnnotations.StringLengthAttribute",
        "System.ComponentModel.DataAnnotations.RegularExpressionAttribute",
        "System.ComponentModel.DataAnnotations.EmailAddressAttribute",
        "System.ComponentModel.DataAnnotations.UrlAttribute",
        "Cntryl.Portia.DecimalStringRangeAttribute"
    ];

    // The validation attribute this is, compared in place: a contract graph has an attribute on nearly every
    // member, and each is asked about many times while its metadata is written.
    static string? ValidationAttributeName(AttributeData attribute)
    {
        foreach (var name in ValidationAttributes)
        {
            if (SymbolNames.Is(attribute, name))
                return name;
        }

        return null;
    }

    static IEnumerable<string> ValidationRules(ISymbol symbol)
    {
        foreach (var attribute in Attributes(symbol))
        {
            if (ValidationAttributeName(attribute) is not { } name)
                continue;

            var arguments = string.Join(", ", attribute.ConstructorArguments.Select(Constant));
            var settings = string.Join(", ",
                attribute.NamedArguments.Select(argument => argument.Key + " = " + Constant(argument.Value)));
            yield return "new global::" + name + "(" + arguments + ") { " + settings + " }";
        }
    }

    static string Constant(TypedConstant constant)
    {
        if (constant.IsNull)
            return "null";


        if (constant.Kind == TypedConstantKind.Type && constant.Value is ITypeSymbol type)
            return "typeof(" + type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + ")";

        return Value(constant.Value, constant.Type);
    }

    static string Value(object? value, ITypeSymbol? type)
    {
        if (value is null)
        {
            return type is { IsValueType: true } && type is not INamedTypeSymbol
            {
                OriginalDefinition.SpecialType: SpecialType.System_Nullable_T
            }
                ? "default(" + Type(type) + ")"
                : "null";
        }

        if (value is string text)
            return Literal(text);

        if (value is bool boolean)
            return boolean ? "true" : "false";

        if (value is char character)
            return Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(character, true);

        if (value is float single && (float.IsNaN(single) || float.IsInfinity(single)))
        {
            return "global::System.Single." +
                   (float.IsNaN(single) ? "NaN" : single > 0 ? "PositiveInfinity" : "NegativeInfinity");
        }

        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            type = nullable.TypeArguments[0];

        var literal = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!;
        var suffix = value is double ? "D" :
            value is float ? "F" :
            value is decimal ? "M" :
            value is long ? "L" :
            value is ulong ? "UL" :
            value is uint ? "U" : "";

        if (value is double number && (double.IsNaN(number) || double.IsInfinity(number)))
        {
            return "global::System.Double." +
                   (double.IsNaN(number) ? "NaN" : number > 0 ? "PositiveInfinity" : "NegativeInfinity");
        }

        return type?.TypeKind == TypeKind.Enum ? "(" + Type(type) + ")" + literal : literal + suffix;
    }

    static void AppendFacts(StringBuilder source, ISymbol symbol)
    {
        if (Description(symbol) is { } description)
            source.Append("Description = ").Append(Literal(description)).AppendLine(",");


        if (Title(symbol) is { } title)
            source.Append("Title = ").Append(Literal(title)).AppendLine(",");

        var obsolete = Attributes(symbol).FirstOrDefault(attribute =>
            SymbolNames.Is(attribute, "System.ObsoleteAttribute"));

        if (obsolete is not null)
        {
            source.AppendLine("Deprecated = true,");

            if (obsolete.ConstructorArguments.FirstOrDefault().Value is string message)
                source.Append("DeprecationMessage = ").Append(Literal(message)).AppendLine(",");
        }
    }

    static string? Title(ISymbol symbol)
    {
        var display = Attributes(symbol).FirstOrDefault(attribute =>
            SymbolNames.Is(attribute, "System.ComponentModel.DataAnnotations.DisplayAttribute"));
        var name = display?.NamedArguments.FirstOrDefault(argument => argument.Key == "Name").Value.Value as string;

        if (display?.NamedArguments.Any(argument => argument.Key == "ResourceType" && !argument.Value.IsNull) == true)
            name = null;

        return name ?? Attributes(symbol).FirstOrDefault(attribute =>
                SymbolNames.Is(attribute, "System.ComponentModel.DisplayNameAttribute"))
            ?.ConstructorArguments.FirstOrDefault().Value as string;
    }

    static string Literal(string value) => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(value, true);
}
