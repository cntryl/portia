using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cntryl.Portia;

/// <summary>
/// Reads a type the way reflection-based System.Text.Json would: members in declaration order with the most derived
/// type first, the deserialization constructor, nullability, requiredness and JSON attributes.
/// </summary>
static class JsonShapeReader
{
    const string Serialization = "System.Text.Json.Serialization.";
    static readonly ConditionalWeakTable<IAssemblySymbol, object> MarkedAssemblies = new();
    static readonly object Marked = new();
    static readonly object Unmarked = new();

    // Types the runtime resolves without generated code; mirrors JsonPrimitives in Portia.Abstractions.
    static readonly HashSet<string> Primitives =
    [
        with(StringComparer.Ordinal),
        "object", "string", "byte[]", "global::System.Uri", "global::System.Version",
        "global::System.Text.Json.JsonElement", "global::System.Text.Json.JsonElement?", "global::System.Text.Json.JsonDocument",
        "global::System.Text.Json.Nodes.JsonNode", "global::System.Text.Json.Nodes.JsonObject",
        "global::System.Text.Json.Nodes.JsonArray", "global::System.Text.Json.Nodes.JsonValue",
        "global::System.Memory<byte>", "global::System.ReadOnlyMemory<byte>",
        "bool", "bool?", "byte", "byte?", "sbyte", "sbyte?", "char", "char?", "short", "short?", "ushort", "ushort?",
        "int", "int?", "uint", "uint?", "long", "long?", "ulong", "ulong?", "global::System.Int128", "global::System.Int128?",
        "global::System.UInt128", "global::System.UInt128?", "global::System.Half", "global::System.Half?", "float", "float?",
        "double", "double?", "decimal", "decimal?", "global::System.Guid", "global::System.Guid?", "global::System.DateTime",
        "global::System.DateTime?", "global::System.DateTimeOffset", "global::System.DateTimeOffset?", "global::System.DateOnly",
        "global::System.DateOnly?", "global::System.TimeOnly", "global::System.TimeOnly?", "global::System.TimeSpan",
        "global::System.TimeSpan?", "global::Cntryl.Portia.DecimalString", "global::Cntryl.Portia.DecimalString?",
        "global::Cntryl.Portia.Uuid", "global::Cntryl.Portia.Uuid?", "string[]", "global::System.Guid[]", "int[]", "long[]"
    ];

    /// <summary>What the declaration of <paramref name="type"/> contributes, or nothing when it cannot be serialized.</summary>
    public static JsonDeclaration Declared(INamedTypeSymbol? type, Compilation compilation, CancellationToken ct)
    {
        if (type is null || !Describable(type))
            return JsonDeclaration.Empty;

        using var names = new NameScope(compilation);
        return Read(type, compilation, ct);
    }

    static JsonDeclaration Read(INamedTypeSymbol type, Compilation compilation, CancellationToken ct)
    {
        var reader = new Reader(compilation, ct);
        var name = reader.Visit(type, Seed(type, compilation), declaring: true);
        var roots = new List<string>();

        // Request outputs, stream items and handler type arguments are serialized even when no member reaches them.
        foreach (var contract in type.AllInterfaces)
        {
            if (contract.TypeArguments.Length == 0 || !IsPortiaContract(contract))
                continue;

            foreach (var argument in contract.TypeArguments)
            {
                if (reader.Visit(argument) is { } root)
                    roots.Add(root);
            }
        }

        if (roots.Count != 0)
        {
            reader.Shapes.Add(new JsonShape("roots:" + type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), "", "", [],
                [.. roots.Distinct(StringComparer.Ordinal)], true));
        }

        return name is null && roots.Count == 0 ? JsonDeclaration.Empty : new JsonDeclaration([.. reader.Shapes]);
    }

    internal static bool IsMetadataLookup(SyntaxNode node) =>
        node is InvocationExpressionSyntax
        {
            Expression: GenericNameSyntax { Identifier.ValueText: "For", Arity: 1 } or
                MemberAccessExpressionSyntax { Name: GenericNameSyntax { Identifier.ValueText: "For", Arity: 1 } }
        };

    /// <summary>Metadata roots from serializer calls and explicit metadata lookups, with an interceptor when needed.</summary>
    public static (JsonCall? Call, JsonShape[] Shapes) Called(
        SemanticModel model,
        InvocationExpressionSyntax invocation,
        CancellationToken ct
    )
    {
        using var names = new NameScope(model.Compilation);
        return Call(model, invocation, ct);
    }

    static (JsonCall? Call, JsonShape[] Shapes) Call(
        SemanticModel model,
        InvocationExpressionSyntax invocation,
        CancellationToken ct
    )
    {
        var reader = new Reader(model.Compilation, ct);

        if (IsMetadataLookup(invocation))
        {
            if (model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol { Name: "For", Arity: 1 } lookup ||
                !SymbolEqualityComparer.Default.Equals(lookup.ContainingType, model.Compilation.GetTypeByMetadataName("Cntryl.Portia.PortiaJsonMetadata")) ||
                reader.Visit(lookup.TypeArguments[0]) is not { } name)
            {
                return (null, []);
            }

            reader.Shapes.Add(new JsonShape("roots:lookup:" + name, "", "", [], [name], true));
            return (null, [.. reader.Shapes]);
        }

        var call = JsonCallInterception.Interceptor(model, invocation, type =>
            type is INamedTypeSymbol { TypeArguments.Length: 0 } named &&
            SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, model.Compilation.Assembly) && !Describable(named)
                ? null
                : reader.Visit(type), ct);

        if (call is null)
            return (null, []);

        reader.Shapes.Add(new JsonShape("roots:" + call.Data, "", "", [], call.Roots, true));
        return (call, [.. reader.Shapes]);
    }

    /// <summary>
    /// Portia contracts declared in other assemblies that this file references: an assembly without Portia's generator
    /// cannot describe them itself, so the referencing assembly does. Types from assemblies that carry metadata resolve there.
    /// </summary>
    public static JsonDeclaration Referenced(GeneratorSyntaxContext context, CancellationToken ct)
    {
        using var references = ReferencedEventNames.ExternalTypes(context, ct).GetEnumerator();

        if (!references.MoveNext())
            return JsonDeclaration.Empty;

        var compilation = context.SemanticModel.Compilation;
        using var names = new NameScope(compilation);
        var reader = new Reader(compilation, ct);
        var roots = new List<string>();

        do
        {
            var (type, _) = references.Current;

            if (IsContract(type, compilation) && reader.Visit(type) is { } name)
                roots.Add(name);
        }
        while (references.MoveNext());

        if (roots.Count == 0)
            return JsonDeclaration.Empty;

        reader.Shapes.Add(new JsonShape("roots:" + context.Node.SyntaxTree.FilePath, "", "", [], [.. roots.Distinct(StringComparer.Ordinal)], true));
        return new JsonDeclaration([.. reader.Shapes]);
    }

    /// <summary>
    /// A request this file dispatches through Portia, with its result: Portia registers its transport and serializes
    /// both, so a request declared in an assembly without Portia's generator is described here.
    /// </summary>
    public static JsonDeclaration Dispatched(GeneratorSyntaxContext context, CancellationToken ct)
    {
        if (RegistrationCallInterceptorGenerator.DispatchedRequestType(context) is not { } request ||
            SymbolEqualityComparer.Default.Equals(request.ContainingAssembly, context.SemanticModel.Compilation.Assembly))
        {
            return JsonDeclaration.Empty;
        }

        using var names = new NameScope(context.SemanticModel.Compilation);
        var reader = new Reader(context.SemanticModel.Compilation, ct);
        var roots = new List<string>();

        if (reader.Visit(request) is { } name)
            roots.Add(name);

        foreach (var contract in request.AllInterfaces)
        {
            if (contract.TypeArguments.Length == 0 || !IsPortiaContract(contract))
                continue;

            foreach (var argument in contract.TypeArguments)
            {
                if (reader.Visit(argument) is { } output)
                    roots.Add(output);
            }
        }

        if (roots.Count == 0)
            return JsonDeclaration.Empty;

        reader.Shapes.Add(new JsonShape("roots:dispatch:" + request.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), "", "", [],
            [.. roots.Distinct(StringComparer.Ordinal)], true));
        return new JsonDeclaration([.. reader.Shapes]);
    }

    static bool Describable(INamedTypeSymbol type)
    {
        if (type.IsStatic || type.TypeKind is not (TypeKind.Class or TypeKind.Struct or TypeKind.Enum or TypeKind.Interface) ||
            type.IsRefLikeType || type.IsFileLocal || type.IsUnboundGenericType || IsAttribute(type))
        {
            return false;
        }

        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.TypeParameters.Length > 0 && current.Equals(current.OriginalDefinition, SymbolEqualityComparer.Default) ||
                current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal))
            {
                return false;
            }
        }

        return true;
    }

    // Generated code names every type it describes, so a type still open over a type parameter cannot be described.
    static bool Closed(ITypeSymbol type) => type switch
    {
        ITypeParameterSymbol or IErrorTypeSymbol => false,
        IArrayTypeSymbol array => Closed(array.ElementType),
        INamedTypeSymbol named => named.TypeArguments.All(Closed) && (named.ContainingType is null || Closed(named.ContainingType)),
        _ => true
    };

    static bool IsAttribute(INamedTypeSymbol type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.SpecialType == SpecialType.None && current.Name == "Attribute" && SymbolNames.Is(current, "System.Attribute"))
                return true;
        }

        return false;
    }

    // Records, enums and Portia contracts are always described by the assembly that declares them; other types only
    // when a described member reaches them.
    /// <summary>Whether <paramref name="type"/> is a Portia contract: a discriminated type or a request.</summary>
    internal static bool Contract(INamedTypeSymbol type, Compilation compilation) => Describable(type) && IsContract(type, compilation);

    static bool Seed(INamedTypeSymbol type, Compilation compilation) =>
        type.IsRecord || type.TypeKind == TypeKind.Enum || IsContract(type, compilation) || DataShaped(type, compilation);

    // A plain class or struct is described when it says it is JSON (a System.Text.Json attribute on it or a member) or
    // looks like data: creatable without arguments and with a public settable property. Services take dependencies.
    static bool DataShaped(INamedTypeSymbol type, Compilation compilation)
    {
        if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct) || type.IsAbstract)
            return false;

        if (ContractAttributeNames.MayDescribe(type, compilation) && HasJsonAttribute(type.GetAttributes()))
            return true;

        var settable = false;

        foreach (var member in type.GetMembers())
        {
            if (member.IsStatic)
                continue;

            if (ContractAttributeNames.MayDescribe(member, compilation) && HasJsonAttribute(member.GetAttributes()))
                return true;

            if (member is IPropertySymbol { DeclaredAccessibility: Accessibility.Public, SetMethod.DeclaredAccessibility: Accessibility.Public, IsIndexer: false })
                settable = true;
        }

        return settable && (type.IsValueType ||
                            type.InstanceConstructors.Any(constructor => constructor.Parameters.Length == 0 &&
                                                                         constructor.DeclaredAccessibility == Accessibility.Public));
    }

    static bool HasJsonAttribute(ImmutableArray<AttributeData> attributes)
    {
        foreach (var attribute in attributes)
        {
            if (attribute.AttributeClass is { ContainingNamespace: { Name: "Serialization", ContainingNamespace.Name: "Json" } } type &&
                SymbolNames.IsInNamespace(type, "System.Text.Json.Serialization"))
            {
                return true;
            }
        }

        return false;
    }

    static bool IsContract(INamedTypeSymbol type, Compilation compilation)
    {
        foreach (var attribute in ContractAttributeNames.MayDescribe(type, compilation) ? type.GetAttributes() : [])
        {
            if (SymbolNames.Is(attribute, "Cntryl.Portia.DiscriminatorAttribute"))
                return true;
        }

        foreach (var contract in type.AllInterfaces)
        {
            if (contract.Name == "IRequestBase" && SymbolNames.Is(contract, "Cntryl.Portia.IRequestBase"))
                return true;
        }

        return false;
    }

    static bool IsPortiaContract(INamedTypeSymbol contract) =>
        contract.OriginalDefinition.MetadataName is "IRequest`1" or "IStreamRequest`1" or "IRequestHandler`2" or "IStreamRequestHandler`2" &&
        SymbolNames.IsInNamespace(contract.OriginalDefinition, "Cntryl.Portia");

    static bool MarkedAssembly(IAssemblySymbol assembly) =>
        MarkedAssemblies.GetValue(assembly, static assembly =>
            assembly.GetAttributes().Any(attribute => SymbolNames.Is(attribute, "Cntryl.Portia.Generated.PortiaJsonMetadataAttribute"))
                ? Marked
                : Unmarked) == Marked;

    sealed class Reader(Compilation compilation, CancellationToken ct)
    {
        readonly IAssemblySymbol _assembly = compilation.Assembly;

        // Attributes are bound only when their written names could matter; see ContractAttributeNames.MayDescribe.
        public ImmutableArray<AttributeData> Attributes(ISymbol symbol) =>
            ContractAttributeNames.MayDescribe(symbol, compilation) ? symbol.GetAttributes() : [];
        readonly HashSet<string> _visited = [with(StringComparer.Ordinal)];
        public readonly List<JsonShape> Shapes = [];

        /// <summary>Returns the name the runtime resolves for <paramref name="type"/>, describing it when needed.</summary>
        public string? Visit(ITypeSymbol type, bool seed = false, bool declaring = false)
        {
            ct.ThrowIfCancellationRequested();

            if (type is IPointerTypeSymbol or IFunctionPointerTypeSymbol or ITypeParameterSymbol or IErrorTypeSymbol ||
                type.IsRefLikeType || type.TypeKind == TypeKind.Dynamic)
            {
                return null;
            }

            var name = Name(type);

            if (Primitives.Contains(name) || !_visited.Add(name))
                return name;

            if (type is IArrayTypeSymbol array)
            {
                if (array.Rank != 1 || Visit(array.ElementType) is not { } element)
                    return null;

                Add(name, Group(array.ElementType), "Json.Array<" + element + ">(o)", [element], facts: JsonDescriptionEmission.Facts(array, compilation));
                return name;
            }

            if (type is not INamedTypeSymbol named || !Closed(named))
                return null;

            if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            {
                var underlying = named.TypeArguments[0];

                if (Visit(underlying) is not { } inner)
                    return null;

                Add(name, Group(underlying), "Json.Nullable<" + inner + ">(o)", [inner]);
                return name;
            }

            if (Collection(named, name) is { } collection)
                return collection;

            var local = SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, _assembly);

            // A source type that is not generic is described by its own declaration.
            if (local && !declaring && named.TypeArguments.Length == 0)
                return name;

            // Framework types are System.Text.Json's to describe, except enums, which carry no behavior of their own.
            if (!local && (Framework(named) && named.TypeKind != TypeKind.Enum ||
                           MarkedAssembly(named.ContainingAssembly) && named.TypeArguments.Length == 0 && Seed(named, compilation)))
            {
                return name;
            }

            // An external type is described when this assembly can name it: public, closed over types it can access,
            // or internal with InternalsVisibleTo.
            if (!Describable(named) || !local && !compilation.IsSymbolAccessibleWithin(named, _assembly))
                return null;

            Describe(named, name, seed);
            return name;
        }

        string? Collection(INamedTypeSymbol type, string name)
        {
            if (type.TypeArguments.Length == 0)
                return null;

            var definition = type.OriginalDefinition.ToDisplayString();
            var helper = definition switch
            {
                "System.Collections.Generic.List<T>" => "List",
                "System.Collections.Generic.HashSet<T>" => "Set",
                "System.Collections.Immutable.ImmutableArray<T>" => "ImmutableArray",
                "System.Collections.Generic.IEnumerable<T>" or "System.Collections.Generic.IReadOnlyList<T>" or
                    "System.Collections.Generic.IReadOnlyCollection<T>" => "Sequence",
                "System.Collections.Generic.IAsyncEnumerable<T>" => "AsyncSequence",
                "System.Collections.Generic.ICollection<T>" => "Collection",
                "System.Collections.Generic.IList<T>" => "IndexedList",
                "System.Collections.Generic.ISet<T>" => "SetInterface",
                "System.Collections.Generic.IDictionary<TKey, TValue>" => "DictionaryInterface",
                "System.Collections.Generic.Dictionary<TKey, TValue>" => "Dictionary",
                "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>" => "ReadOnlyDictionary",
                _ => null
            };

            if (helper is null)
                return null;

            var arguments = new List<string>();

            foreach (var argument in type.TypeArguments)
            {
                if (Visit(argument) is not { } visited)
                    return null;

                arguments.Add(visited);
            }

            var call = helper == "Sequence"
                ? "Json.Sequence<" + name + ", " + arguments[0] + ">(o)"
                : "Json." + helper + "<" + string.Join(", ", arguments) + ">(o)";
            Add(name, Group(type.TypeArguments[type.TypeArguments.Length - 1]), call, [.. arguments], facts: JsonDescriptionEmission.Facts(type, compilation));
            return name;
        }

        void Describe(INamedTypeSymbol type, string name, bool seed)
        {
            // Every described type brings its array: schema mappings, converter factories and callers resolve T[] at run time.
            var companion = Visit(compilation.CreateArrayTypeSymbol(type));

            if (Attribute(Attributes(type), "JsonConverterAttribute") is { } converterAttribute &&
                Converter(converterAttribute, type) is { } converter)
            {
                var refs = new List<string>();

                if (companion is not null)
                    refs.Add(companion);

                // A converter factory on a generic type resolves its type arguments and their arrays at run time.
                foreach (var argument in type.TypeArguments)
                {
                    if (Visit(argument) is { } element)
                        refs.Add(element);

                    if (Visit(compilation.CreateArrayTypeSymbol(argument)) is { } elements)
                        refs.Add(elements);
                }

                Add(name, Group(type), "Json.Converted<" + name + ">(o, () => new " + converter + "())", [.. refs], seed,
                    facts: JsonDescriptionEmission.Facts(type, compilation));
                return;
            }

            if (type.TypeKind == TypeKind.Enum)
            {
                Add(name, Group(type), "Json.Enum<" + name + ">(o)", companion is null ? [] : [companion], seed,
                    facts: JsonDescriptionEmission.Facts(type, compilation));
                return;
            }

            ObjectShape(type, name, seed, companion);
        }

        void ObjectShape(INamedTypeSymbol type, string name, bool seed, string? companion)
        {
            var members = Members(type);
            var constructor = Constructor(type);
            var parameters = constructor?.Parameters ?? [];
            var bound = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            for (var index = 0; index < parameters.Length; index++)
                bound[parameters[index].Name] = index;

            var refs = new List<string>();

            if (companion is not null)
                refs.Add(companion);

            var adds = new StringBuilder();
            var accessors = new List<string>();
            var next = 0;
            var creatable = constructor is not null && parameters.All(parameter => members.Any(member =>
                string.Equals(member.Symbol.Name, parameter.Name, StringComparison.OrdinalIgnoreCase)));

            foreach (var member in members)
            {
                // An always-ignored member stays in the contract only to bind its constructor parameter.
                if (member.Ignore == "1" && !(creatable && bound.ContainsKey(member.Symbol.Name)))
                    continue;

                if (Visit(member.Type) is { } memberType)
                    refs.Add(memberType);

                var flags = 0;
                var arguments = new StringBuilder();
                var position = -1;

                if (creatable && bound.TryGetValue(member.Symbol.Name, out position))
                {
                    flags |= 1;
                    var parameter = parameters[position];

                    if (parameter.HasExplicitDefaultValue)
                    {
                        flags |= 8;

                        if (parameter.ExplicitDefaultValue is not null)
                            _ = arguments.Append(", defaultValue: ").Append(Literal(parameter.Type, parameter.ExplicitDefaultValue));
                    }

                    if (position != next)
                        _ = arguments.Append(", position: ").Append(position.ToString(CultureInfo.InvariantCulture));

                    next++;
                }
                else
                {
                    position = -1;
                }

                if (member.Required)
                    flags |= 2;

                if (member.Type.IsReferenceType && member.Type.NullableAnnotation == NullableAnnotation.NotAnnotated)
                    flags |= 4;

                flags |= Nullability(Attributes(member.Symbol));

                if (position >= 0)
                    flags |= Nullability(Attributes(parameters[position])) & (128 | 256);

                if (member.Include)
                    flags |= 16;

                if (member.Symbol.DeclaredAccessibility != Accessibility.Public)
                    flags |= 64;

                if (member.Symbol is IFieldSymbol)
                    flags |= 32;

                if (member.JsonName is { } jsonName)
                    _ = arguments.Append(", jsonName: ").Append(SymbolDisplay.FormatLiteral(jsonName, true));

                if (member.Ignore is { } ignore)
                    _ = arguments.Append(", ignore: (global::System.Text.Json.Serialization.JsonIgnoreCondition)").Append(ignore);

                if (member.Converter is { } memberConverter)
                    _ = arguments.Append(", converter: ").Append(memberConverter);

                if (position < 0 && Setter(type, name, member, accessors) is { } setter)
                    _ = arguments.Append(setter);

                if (member.Configure is { } configure)
                    _ = arguments.Append(", configure: p => { ").Append(configure).Append('}');

                _ = adds.Append(".Add(").Append(SymbolDisplay.FormatLiteral(member.Symbol.Name, true)).Append(", ")
                    .Append(member.Readable ? Getter(type, member, accessors) : "null");

                if (flags != 0 || arguments.Length != 0)
                    _ = adds.Append(", (JsonMember)").Append(flags.ToString(CultureInfo.InvariantCulture));

                _ = adds.Append(arguments).Append(')');
            }

            var body = adds.Length == 0 ? "m => { }" : "m => m" + adds;
            var configured = TypeConfiguration(type, refs) is { } statements ? ", configure: t => { " + statements + "}" : "";

            if (Writer(type, name, members, accessors) is { } writer)
                configured += ", write: " + writer;

            // System.Text.Json checks required members and assigns them from the JSON after construction.
            var hasRequiredMembers = members.Any(member => member.Symbol is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true });
            string registration;

            if (creatable && constructor is { Parameters.Length: > 0 })
            {
                var casts = string.Join(", ", parameters.Select((parameter, index) =>
                    "(" + Name(parameter.Type) + ")a[" + index.ToString(CultureInfo.InvariantCulture) + "]"));
                var create = hasRequiredMembers ? Construct(type, constructor, accessors) : "new " + name;
                registration = "Json.Shape(o, a => " + create + "(" + casts + "), " + body + configured + ")";
            }
            else if (constructor is { Parameters.Length: 0 } && !type.IsAbstract && type.TypeKind != TypeKind.Interface)
            {
                var create = hasRequiredMembers ? Construct(type, constructor, accessors) : "new " + name;
                registration = "Json.Shape<" + name + ">(o, null, " + body + ", () => " + create + "()" + configured + ")";
            }
            else
            {
                registration = "Json.Shape<" + name + ">(o, null, " + body + configured + ")";
            }

            Add(name, Group(type), registration, [.. refs], seed, [.. accessors], JsonDescriptionEmission.Facts(type, compilation));
        }

        // System.Text.Json walks the most derived type first and, within each type, properties before fields.
        List<Member> Members(INamedTypeSymbol type)
        {
            var members = new List<Member>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object &&
                                     current.SpecialType != SpecialType.System_ValueType; current = current.BaseType)
            {
                foreach (var fields in new[] { false, true })
                {
                    foreach (var symbol in current.GetMembers())
                    {
                        if (symbol.IsStatic || symbol is IFieldSymbol != fields || symbol.IsImplicitlyDeclared && symbol is not IPropertySymbol ||
                            seen.Contains(symbol.Name))
                        {
                            continue;
                        }

                        if (Member(symbol) is { } member)
                        {
                            _ = seen.Add(symbol.Name);
                            members.Add(member);
                        }
                    }
                }
            }

            return members;
        }

        Member? Member(ISymbol symbol)
        {
            var attributes = Attributes(symbol);
            var include = Attribute(attributes, "JsonIncludeAttribute") is not null;
            var ignoreAttribute = Attribute(attributes, "JsonIgnoreAttribute");
            int? ignore = ignoreAttribute is null
                ? null
                : ignoreAttribute.NamedArguments.FirstOrDefault(argument => argument.Key == "Condition").Value.Value as int? ?? 1;
            ITypeSymbol memberType;
            bool readable;
            bool writable;
            bool required;

            switch (symbol)
            {
                case IPropertySymbol { IsIndexer: false, ExplicitInterfaceImplementations.Length: 0, ReturnsByRef: false, ReturnsByRefReadonly: false } property:
                    if (property.DeclaredAccessibility != Accessibility.Public && !include)
                        return null;

                    readable = property.GetMethod is { } getter && (getter.DeclaredAccessibility == Accessibility.Public || include);
                    writable = property.SetMethod is { } setter && (setter.DeclaredAccessibility == Accessibility.Public || include);

                    if (!readable && !writable)
                        return null;

                    memberType = property.Type;
                    required = property.IsRequired;
                    break;
                case IFieldSymbol { IsConst: false, AssociatedSymbol: null } field when field.DeclaredAccessibility == Accessibility.Public || include:
                    memberType = field.Type;
                    readable = true;
                    writable = !field.IsReadOnly;
                    required = field.IsRequired;
                    break;
                default:
                    return null;
            }

            if (memberType.IsRefLikeType || memberType is IPointerTypeSymbol or IFunctionPointerTypeSymbol)
                return null;

            return new Member(symbol, memberType, readable, writable,
                required || Attribute(attributes, "JsonRequiredAttribute") is not null,
                include,
                Attribute(attributes, "JsonPropertyNameAttribute")?.ConstructorArguments.FirstOrDefault().Value as string,
                ignore is { } condition ? condition.ToString(CultureInfo.InvariantCulture) : null,
                Attribute(attributes, "JsonConverterAttribute") is { } converter ? MemberConverter(converter, memberType) : null,
                MemberConfiguration(attributes));
        }

        IMethodSymbol? Constructor(INamedTypeSymbol type)
        {
            if (type.TypeKind == TypeKind.Interface || type.IsAbstract)
                return null;

            IMethodSymbol? annotated = null;
            IMethodSymbol? parameterless = null;
            IMethodSymbol? lone = null;
            var publicCount = 0;

            foreach (var constructor in type.InstanceConstructors)
            {
                if (Attribute(Attributes(constructor), "JsonConstructorAttribute") is not null &&
                    constructor.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal)
                {
                    annotated = constructor;
                }

                if (constructor.DeclaredAccessibility != Accessibility.Public)
                    continue;

                if (constructor.Parameters.Length == 0)
                {
                    parameterless = constructor;
                    continue;
                }

                publicCount++;
                lone = constructor;
            }

            if (annotated is not null)
                return annotated;

            if (type.IsValueType)
                return parameterless ?? type.InstanceConstructors.FirstOrDefault(constructor => constructor.Parameters.Length == 0);

            return parameterless ?? (publicCount == 1 ? lone : null);
        }

        // A fast-path writer for System.Text.Json to use when the options match the serving context. It writes the
        // members System.Text.Json would write, in its order, directly where Utf8JsonWriter has the same formatting
        // as the converter, and through metadata otherwise. Types whose writing depends on more than that keep the
        // metadata path.
        string? Writer(INamedTypeSymbol type, string name, List<Member> members, List<string> accessors)
        {
            var typeAttributes = Attributes(type);

            if (type.IsAbstract || type.TypeKind == TypeKind.Interface ||
                Attribute(typeAttributes, "JsonPolymorphicAttribute") is not null ||
                Attribute(typeAttributes, "JsonDerivedTypeAttribute") is not null ||
                Attribute(typeAttributes, "JsonNumberHandlingAttribute") is not null)
            {
                return null;
            }

            // The serving profiles leave IncludeFields off (System.Text.Json requires the options to match before calling the
            // writer), so a public field is written only when [JsonInclude] opts it in.
            var written = members.Where(member => member.Readable && member.Ignore != "1" &&
                                                  (member.Symbol is not IFieldSymbol || member.Include)).ToArray();

            foreach (var member in written)
            {
                if (member.Converter is not null || member.Configure is not null ||
                    member.Symbol is IPropertySymbol { GetMethod: { } getter } && !Reachable(getter.DeclaredAccessibility) ||
                    member.Symbol is IFieldSymbol field && !Reachable(field.DeclaredAccessibility))
                {
                    return null;
                }
            }

            var body = new StringBuilder();
            var names = new StringBuilder();

            if (!type.IsValueType)
                _ = body.Append("if (v is null) { w.WriteNullValue(); return; } ");

            _ = body.Append("w.WriteStartObject(); ");

            for (var index = 0; index < written.Length; index++)
            {
                var member = written[index];
                var value = "v." + Identifier(member.Symbol.Name);
                var slot = "n[" + index.ToString(CultureInfo.InvariantCulture) + "]";
                _ = body.Append(Write(member, value, slot, index)).Append(' ');
                _ = names.Append(", ").Append(SymbolDisplay.FormatLiteral(member.Symbol.Name, true)).Append(", ")
                    .Append(member.JsonName is { } jsonName ? SymbolDisplay.FormatLiteral(jsonName, true) : "null");
            }

            _ = body.Append("w.WriteEndObject();");
            return "Json.Writer<" + name + ">(o, static (w, v, n, s) => { " + body + " }" + names + ")";
        }

        static string Write(Member member, string value, string slot, int index)
        {
            var type = member.Type;
            var nullable = type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } wrapper
                ? wrapper.TypeArguments[0]
                : null;
            var direct = Direct(nullable ?? type);
            var skipNull = member.Ignore is "2" or "3";
            var skipDefault = member.Ignore == "2";

            if (direct is not null && nullable is not null)
            {
                var local = "t" + index.ToString(CultureInfo.InvariantCulture);
                var write = "if (" + value + " is { } " + local + ") w." + direct + "(" + slot + ", " + local + ");";
                return skipNull ? write : write + " else w.WriteNull(" + slot + ");";
            }

            if (direct is not null)
            {
                var write = "w." + direct + "(" + slot + ", " + value + ");";
                return type.IsReferenceType && skipNull ? "if (" + value + " is not null) " + write
                    : skipDefault && type.IsValueType ? "if (" + value + " != default) " + write
                    : write;
            }

            if (Sequence(type) is { } sequence)
            {
                var item = "e" + index.ToString(CultureInfo.InvariantCulture);
                var loop = sequence.Indexed
                    ? "for (var i" + index + " = 0; i" + index + " < " + value + "." + sequence.Count + "; i" + index + "++) { var " + item + " = " + value + "[i" + index + "]; " +
                      Element(sequence.Element, item) + " }"
                    : "foreach (var " + item + " in " + value + ") { " + Element(sequence.Element, item) + " }";
                var array = "{ w.WritePropertyName(" + slot + "); if (" + value + " is null) w.WriteNullValue(); else { w.WriteStartArray(); " + loop +
                            " w.WriteEndArray(); } }";
                return skipNull ? "if (" + value + " is not null) " + array : array;
            }

            var fallback = "Json.Member(w, " + slot + ", " + value + ", s);";

            if (skipDefault)
                return "if (!global::System.Collections.Generic.EqualityComparer<" + Name(type) + ">.Default.Equals(" + value + ", default!)) " + fallback;

            return skipNull && (type.IsReferenceType || nullable is not null) ? "if (" + value + " is not null) " + fallback : fallback;
        }

        // Collections System.Text.Json writes as JSON arrays of their elements; indexable ones loop without an enumerator.
        static (ITypeSymbol Element, bool Indexed, string Count)? Sequence(ITypeSymbol type)
        {
            if (type is IArrayTypeSymbol { Rank: 1 } array)
                return (array.ElementType, true, "Length");

            if (type is not INamedTypeSymbol { TypeArguments.Length: 1 } named)
                return null;

            return named.OriginalDefinition.ToDisplayString() switch
            {
                "System.Collections.Generic.List<T>" or "System.Collections.Generic.IReadOnlyList<T>" or "System.Collections.Generic.IList<T>" =>
                    (named.TypeArguments[0], true, "Count"),
                "System.Collections.Generic.IEnumerable<T>" or "System.Collections.Generic.IReadOnlyCollection<T>" or
                    "System.Collections.Generic.ICollection<T>" or "System.Collections.Generic.HashSet<T>" or "System.Collections.Generic.ISet<T>" =>
                    (named.TypeArguments[0], false, ""),
                _ => null
            };
        }

        static string Element(ITypeSymbol element, string item)
        {
            var nullable = element is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } wrapper
                ? wrapper.TypeArguments[0]
                : null;

            if (Direct(nullable ?? element) is { } direct)
            {
                var method = direct + "Value";
                return nullable is null
                    ? "w." + method + "(" + item + ");"
                    : "if (" + item + " is { } x) w." + method + "(x); else w.WriteNullValue();";
            }

            return "Json.Value(w, " + item + ", s);";
        }

        // Members Utf8JsonWriter formats exactly as System.Text.Json's converters do.
        static string? Direct(ITypeSymbol type) => type.SpecialType switch
        {
            SpecialType.System_String => "WriteString",
            SpecialType.System_Boolean => "WriteBoolean",
            SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_UInt16 or
                SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64 or
                SpecialType.System_Decimal => "WriteNumber",
            SpecialType.System_DateTime => "WriteString",
            _ => type is INamedTypeSymbol { Name: "Guid" or "DateTimeOffset", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
                ? "WriteString"
                : null
        };

        // [DisallowNull] and [AllowNull] refine what input accepts, [MaybeNull] and [NotNull] what output may hold.
        static int Nullability(ImmutableArray<AttributeData> attributes)
        {
            var flags = 0;

            foreach (var attribute in attributes)
            {
                if (attribute.AttributeClass is not { } type || !SymbolNames.IsInNamespace(type, "System.Diagnostics.CodeAnalysis"))
                    continue;

                flags |= type.Name switch
                {
                    "DisallowNullAttribute" => 128,
                    "AllowNullAttribute" => 256,
                    "MaybeNullAttribute" => 512,
                    "NotNullAttribute" => 1024,
                    _ => 0
                };
            }

            return flags;
        }

        // Generated code lives in the declaring assembly, so anything but private and protected members is reachable.
        static bool Reachable(Accessibility accessibility) =>
            accessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal;

        static string Getter(INamedTypeSymbol type, Member member, List<string> accessors)
        {
            var target = type.IsValueType ? "ref x" : "x";

            switch (member.Symbol)
            {
                case IPropertySymbol { GetMethod: { } getter } when !Reachable(getter.DeclaredAccessibility):
                    return "x => " + Accessor(accessors, member, "Method", getter.Name) + "(" + target + ")";
                case IFieldSymbol field when !Reachable(field.DeclaredAccessibility):
                    return "x => " + Accessor(accessors, member, "Field", field.Name) + "(" + target + ")";
                default:
                    return "x => x." + Identifier(member.Symbol.Name);
            }
        }

        // A class takes a typed setter; a value type writes through the boxed instance System.Text.Json populates.
        static string? Setter(INamedTypeSymbol type, string typeName, Member member, List<string> accessors)
        {
            if (!member.Writable)
                return null;

            var boxed = type.IsValueType;
            var self = boxed ? "global::System.Runtime.CompilerServices.Unsafe.Unbox<" + typeName + ">(x)" : "x";
            var reference = boxed ? "ref " + self : "x";
            string assignment;

            switch (member.Symbol)
            {
                case IPropertySymbol { SetMethod: { } setter } when !setter.IsInitOnly && Reachable(setter.DeclaredAccessibility):
                    assignment = self + "." + Identifier(member.Symbol.Name) + " = v";
                    break;
                case IPropertySymbol { SetMethod: { } setter }:
                    assignment = Accessor(accessors, member, "Method", setter.Name, setter: true) + "(" + reference + ", v)";
                    break;
                case IFieldSymbol field when Reachable(field.DeclaredAccessibility):
                    assignment = self + "." + Identifier(field.Name) + " = v";
                    break;
                case IFieldSymbol field:
                    assignment = Accessor(accessors, member, "Field", field.Name) + "(" + reference + ") = v";
                    break;
                default:
                    return null;
            }

            return (boxed ? ", setBoxed: " : ", set: ") + "(x, v) => " + assignment;
        }

        static string Construct(INamedTypeSymbol type, IMethodSymbol constructor, List<string> accessors)
        {
            var accessor = "C" + Hash(Name(type));
            var signature = string.Join(", ", constructor.OriginalDefinition.Parameters.Select((parameter, index) =>
                Name(parameter.Type) + " p" + index.ToString(CultureInfo.InvariantCulture)));
            var declaration = "[global::System.Runtime.CompilerServices.UnsafeAccessor(global::System.Runtime.CompilerServices.UnsafeAccessorKind.Constructor)] " +
                              "public static extern " + Name(type.OriginalDefinition) + " Create(" + signature + ");";
            return AddAccessor(accessors, type, accessor, declaration, "Create");
        }

        // The runtime matches generic accessor signatures against the open declaring type, including its constraints.
        static string AddAccessor(List<string> accessors, INamedTypeSymbol type, string accessor, string declaration, string method)
        {
            var owners = new Stack<INamedTypeSymbol>();

            for (var owner = type; owner is not null; owner = owner.ContainingType)
                owners.Push(owner);

            var parameters = owners.SelectMany(owner => owner.OriginalDefinition.TypeParameters).ToArray();
            var arguments = owners.SelectMany(owner => owner.TypeArguments).ToArray();
            var generic = parameters.Length == 0 ? "" : "<" + string.Join(", ", parameters.Select(Name)) + ">";
            var closed = arguments.Length == 0 ? "" : "<" + string.Join(", ", arguments.Select(Name)) + ">";
            accessors.Add("static class " + accessor + generic + string.Concat(parameters.Select(Constraints)) +
                          " { " + declaration + " }");
            return accessor + closed + "." + method;
        }

        static string Constraints(ITypeParameterSymbol parameter)
        {
            var constraints = new List<string>();

            if (parameter.HasUnmanagedTypeConstraint)
                constraints.Add("unmanaged");
            else if (parameter.HasValueTypeConstraint)
                constraints.Add("struct");
            else if (parameter.HasReferenceTypeConstraint)
                constraints.Add(parameter.ReferenceTypeConstraintNullableAnnotation == NullableAnnotation.Annotated ? "class?" : "class");
            else if (parameter.HasNotNullConstraint)
                constraints.Add("notnull");

            constraints.AddRange(parameter.ConstraintTypes.Select(Name));

            if (parameter.HasConstructorConstraint)
                constraints.Add("new()");

            if (parameter.AllowsRefLikeType)
                constraints.Add("allows ref struct");

            return constraints.Count == 0 ? "" : " where " + Name(parameter) + " : " + string.Join(", ", constraints);
        }

        static string Accessor(List<string> accessors, Member member, string kind, string name, bool setter = false)
        {
            var declaring = member.Symbol.ContainingType;
            var original = declaring.OriginalDefinition;
            var memberType = member.Symbol.OriginalDefinition switch
            {
                IPropertySymbol property => property.Type,
                IFieldSymbol field => field.Type,
                _ => member.Type
            };
            var isField = kind == "Field";
            var accessor = (isField ? "F" : setter ? "S" : "G") + Hash(Name(declaring) + "." + member.Symbol.Name);
            var returns = isField ? "ref " + Name(memberType) : setter ? "void" : Name(memberType);
            var parameters = (declaring.IsValueType ? "ref " : "") + Name(original) + " x" +
                             (setter ? ", " + Name(memberType) + " v" : "");
            var declaration = "[global::System.Runtime.CompilerServices.UnsafeAccessor(global::System.Runtime.CompilerServices.UnsafeAccessorKind." +
                              kind + ", Name = " + SymbolDisplay.FormatLiteral(name, true) + ")] public static extern " +
                              returns + " Access(" + parameters + ");";
            return AddAccessor(accessors, declaring, accessor, declaration, "Access");
        }

        // Type-level attributes System.Text.Json reads from the declared type, applied to its metadata.
        string? TypeConfiguration(INamedTypeSymbol type, List<string> refs)
        {
            var statements = new StringBuilder();
            var attributes = Attributes(type);

            if (Attribute(attributes, "JsonUnmappedMemberHandlingAttribute")?.ConstructorArguments.FirstOrDefault().Value is int unmapped && unmapped != 0)
                _ = statements.Append("t.UnmappedMemberHandling = (global::System.Text.Json.Serialization.JsonUnmappedMemberHandling)").Append(unmapped).Append("; ");

            if (Attribute(attributes, "JsonNumberHandlingAttribute")?.ConstructorArguments.FirstOrDefault().Value is int numbers)
                _ = statements.Append("t.NumberHandling = (global::System.Text.Json.Serialization.JsonNumberHandling)").Append(numbers).Append("; ");

            if (Attribute(attributes, "JsonObjectCreationHandlingAttribute")?.ConstructorArguments.FirstOrDefault().Value is int creation)
                _ = statements.Append("t.PreferredPropertyObjectCreationHandling = (global::System.Text.Json.Serialization.JsonObjectCreationHandling)").Append(creation).Append("; ");

            var polymorphic = Attribute(attributes, "JsonPolymorphicAttribute");
            var derived = attributes.Where(attribute => attribute.AttributeClass is { Name: "JsonDerivedTypeAttribute" } derivedType &&
                                                        SymbolNames.Is(derivedType, Serialization + "JsonDerivedTypeAttribute")).ToArray();

            if (polymorphic is not null || derived.Length != 0)
            {
                _ = statements.Append("t.PolymorphismOptions = new global::System.Text.Json.Serialization.Metadata.JsonPolymorphismOptions { ");

                foreach (var argument in polymorphic?.NamedArguments ?? [])
                {
                    var value = argument.Value.Value;
                    var text = argument.Key switch
                    {
                        "TypeDiscriminatorPropertyName" when value is string discriminator => SymbolDisplay.FormatLiteral(discriminator, true),
                        "IgnoreUnrecognizedTypeDiscriminators" when value is bool ignore => ignore ? "true" : "false",
                        "UnknownDerivedTypeHandling" when value is int handling => "(global::System.Text.Json.Serialization.JsonUnknownDerivedTypeHandling)" + handling.ToString(CultureInfo.InvariantCulture),
                        _ => null
                    };

                    if (text is not null)
                        _ = statements.Append(argument.Key).Append(" = ").Append(text).Append(", ");
                }

                _ = statements.Append("DerivedTypes = { ");

                foreach (var attribute in derived)
                {
                    if (attribute.ConstructorArguments.FirstOrDefault().Value is not ITypeSymbol derivedType)
                        continue;

                    if (Visit(derivedType) is { } reference)
                        refs.Add(reference);

                    _ = statements.Append("new global::System.Text.Json.Serialization.Metadata.JsonDerivedType(typeof(").Append(Name(derivedType)).Append(')');

                    if (attribute.ConstructorArguments.Length > 1)
                    {
                        _ = statements.Append(", ").Append(attribute.ConstructorArguments[1].Value switch
                        {
                            string discriminator => SymbolDisplay.FormatLiteral(discriminator, true),
                            int discriminator => discriminator.ToString(CultureInfo.InvariantCulture),
                            _ => "null"
                        });
                    }

                    _ = statements.Append("), ");
                }

                _ = statements.Append("} }; ");
            }

            return statements.Length == 0 ? null : statements.ToString();
        }

        void Add(string name, string group, string call, string[] refs, bool seed = false, string[]? accessors = null, string? facts = null) =>
            Shapes.Add(new JsonShape(name, group,
                "Json.Register(o => " + call + ");" + (facts is null ? "" : " Json.Facts(typeof(" + name + "), () => " + facts + ");"),
                accessors ?? [], refs, seed));

        static bool Framework(INamedTypeSymbol type)
        {
            var space = type.ContainingNamespace;

            while (space is { IsGlobalNamespace: false, ContainingNamespace.IsGlobalNamespace: false })
                space = space.ContainingNamespace;

            return space?.Name is "System" or "Microsoft";
        }
    }

    sealed record Member(
        ISymbol Symbol,
        ITypeSymbol Type,
        bool Readable,
        bool Writable,
        bool Required,
        bool Include,
        string? JsonName,
        string? Ignore,
        string? Converter,
        string? Configure);

    // Member-level attributes System.Text.Json reads from the member, applied to its property metadata.
    static string? MemberConfiguration(ImmutableArray<AttributeData> attributes)
    {
        var statements = new StringBuilder();

        if (Attribute(attributes, "JsonPropertyOrderAttribute")?.ConstructorArguments.FirstOrDefault().Value is int order)
            _ = statements.Append("p.Order = ").Append(order.ToString(CultureInfo.InvariantCulture)).Append("; ");

        if (Attribute(attributes, "JsonNumberHandlingAttribute")?.ConstructorArguments.FirstOrDefault().Value is int numbers)
            _ = statements.Append("p.NumberHandling = (global::System.Text.Json.Serialization.JsonNumberHandling)").Append(numbers.ToString(CultureInfo.InvariantCulture)).Append("; ");

        if (Attribute(attributes, "JsonObjectCreationHandlingAttribute")?.ConstructorArguments.FirstOrDefault().Value is int creation)
            _ = statements.Append("p.ObjectCreationHandling = (global::System.Text.Json.Serialization.JsonObjectCreationHandling)").Append(creation.ToString(CultureInfo.InvariantCulture)).Append("; ");

        if (Attribute(attributes, "JsonExtensionDataAttribute") is not null)
            _ = statements.Append("p.IsExtensionData = true; ");

        return statements.Length == 0 ? null : statements.ToString();
    }

    static AttributeData? Attribute(ImmutableArray<AttributeData> attributes, string name)
    {
        foreach (var attribute in attributes)
        {
            if (attribute.AttributeClass is { } type && type.Name == name && SymbolNames.Is(type, Serialization + name))
                return attribute;
        }

        return null;
    }

    static string? Converter(AttributeData attribute, ITypeSymbol target)
    {
        if (attribute.ConstructorArguments.FirstOrDefault().Value is not INamedTypeSymbol converter)
            return null;

        if (converter.IsUnboundGenericType && target is INamedTypeSymbol { TypeArguments.Length: > 0 } generic &&
            converter.TypeParameters.Length == generic.TypeArguments.Length)
        {
            converter = converter.OriginalDefinition.Construct([.. generic.TypeArguments]);
        }

        return converter.InstanceConstructors.Any(constructor => constructor.Parameters.Length == 0 &&
                                                                 constructor.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal)
            ? Name(converter)
            : null;
    }

    // A converter for T on a T? member is wrapped the way System.Text.Json wraps it; anything else is used as is.
    static string? MemberConverter(AttributeData attribute, ITypeSymbol memberType)
    {
        if (Converter(attribute, memberType) is not { } converter)
            return null;

        if (memberType is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable &&
            attribute.ConstructorArguments.FirstOrDefault().Value is INamedTypeSymbol converterType)
        {
            for (var current = converterType; current is not null; current = current.BaseType)
            {
                if (current is { Name: "JsonConverter", TypeArguments.Length: 1 } typed &&
                    SymbolNames.IsInNamespace(typed, "System.Text.Json.Serialization") &&
                    SymbolEqualityComparer.Default.Equals(typed.TypeArguments[0], nullable.TypeArguments[0]))
                {
                    return "o => Json.NullableOf<" + Name(nullable.TypeArguments[0]) + ">(new " + converter + "(), o)";
                }
            }
        }

        return "_ => new " + converter + "()";
    }

    static string Literal(ITypeSymbol type, object value)
    {
        var target = type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            ? nullable.TypeArguments[0]
            : type;

        if (target.TypeKind == TypeKind.Enum)
            return "(" + Name(target) + ")" + Convert.ToString(value, CultureInfo.InvariantCulture);

        return value switch
        {
            bool boolean => boolean ? "true" : "false",
            string text => SymbolDisplay.FormatLiteral(text, true),
            char character => SymbolDisplay.FormatLiteral(character, true),
            long number => number.ToString(CultureInfo.InvariantCulture) + "L",
            ulong number => number.ToString(CultureInfo.InvariantCulture) + "UL",
            uint number => number.ToString(CultureInfo.InvariantCulture) + "U",
            float number => float.IsNaN(number) ? "float.NaN"
                : float.IsPositiveInfinity(number) ? "float.PositiveInfinity"
                : float.IsNegativeInfinity(number) ? "float.NegativeInfinity"
                : number.ToString("R", CultureInfo.InvariantCulture) + "F",
            double number => double.IsNaN(number) ? "double.NaN"
                : double.IsPositiveInfinity(number) ? "double.PositiveInfinity"
                : double.IsNegativeInfinity(number) ? "double.NegativeInfinity"
                : number.ToString("R", CultureInfo.InvariantCulture) + "D",
            decimal number => number.ToString(CultureInfo.InvariantCulture) + "M",
            short or ushort or byte or sbyte => "(" + Name(target) + ")" + Convert.ToString(value, CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null"
        };
    }

    // Every declaration formats the same few hundred member types; formatting one costs about a kilobyte. Names are
    // cached per compilation, which the symbols cannot outlive, and installed for the read in progress.
    static readonly ConditionalWeakTable<Compilation, System.Collections.Concurrent.ConcurrentDictionary<ITypeSymbol, string>> NameCaches = new();

    [ThreadStatic] static System.Collections.Concurrent.ConcurrentDictionary<ITypeSymbol, string>? Names;

    static string Name(ITypeSymbol type) =>
        Names is { } names
            ? names.GetOrAdd(type, static symbol => symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
            : type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    readonly struct NameScope : IDisposable
    {
        readonly System.Collections.Concurrent.ConcurrentDictionary<ITypeSymbol, string>? _outer;

        public NameScope(Compilation compilation)
        {
            _outer = Names;
            Names = NameCaches.GetValue(compilation, static _ => new(SymbolEqualityComparer.Default));
        }

        public void Dispose() => Names = _outer;
    }

    static readonly ConditionalWeakTable<INamespaceSymbol, string> NamespaceNames = new();

    static string Group(ITypeSymbol type)
    {
        while (type is IArrayTypeSymbol array)
            type = array.ElementType;

        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            type = nullable.TypeArguments[0];

        return type.ContainingNamespace is { IsGlobalNamespace: false } space
            ? NamespaceNames.GetValue(space, static value => NamespaceName(value))
            : "Global";
    }

    static string NamespaceName(INamespaceSymbol space) =>
        space.ContainingNamespace is { IsGlobalNamespace: false } parent
            ? NamespaceNames.GetValue(parent, static value => NamespaceName(value)) + "." + space.Name
            : space.Name;

    static string Identifier(string name) => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    // Names generated members (writers, accessors) uniquely within a file; 64 bits keeps collisions out of reach.
    static string Hash(string value)
    {
        var hash = 14695981039346656037ul;

        foreach (var character in value)
            hash = (hash ^ character) * 1099511628211ul;

        return hash.ToString("x16", CultureInfo.InvariantCulture);
    }
}
