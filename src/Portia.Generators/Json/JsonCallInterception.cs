using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cntryl.Portia;

/// <summary>A reflection-based serializer call redirected to its <c>JsonTypeInfo&lt;T&gt;</c> overload.</summary>
sealed record JsonCall(string Method, string Signature, string Body, int Version, string Data, string[] Roots)
{
    public bool Equals(JsonCall? other) => other is not null && Method == other.Method && Signature == other.Signature &&
                                           Body == other.Body && Version == other.Version && Data == other.Data &&
                                           Roots.SequenceEqual(other.Roots);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Data);
}

/// <summary>
/// Matches reflection-based <c>System.Text.Json</c> and <c>System.Net.Http.Json</c> calls with closed type arguments
/// and maps each to the overload that takes generated metadata. The generator and the trim-warning suppressor share it.
/// </summary>
static class JsonCallInterception
{
    static readonly HashSet<string> Names =
    [
        with(StringComparer.Ordinal),
        "Serialize", "SerializeAsync", "SerializeToUtf8Bytes", "SerializeToElement", "SerializeToNode", "SerializeToDocument",
        "Deserialize", "DeserializeAsync", "DeserializeAsyncEnumerable", "GetFromJsonAsync", "GetFromJsonAsAsyncEnumerable",
        "PostAsJsonAsync", "PutAsJsonAsync", "PatchAsJsonAsync", "DeleteFromJsonAsync", "ReadFromJsonAsync",
        "ReadFromJsonAsAsyncEnumerable", "Create"
    ];

    /// <summary>A cheap syntactic filter: an invocation of one of the serializer method names.</summary>
    public static bool Candidate(SyntaxNode node) => node switch
    {
        InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Create" } access } =>
            access.Expression is IdentifierNameSyntax { Identifier.ValueText: "JsonContent" } or
                MemberAccessExpressionSyntax { Name.Identifier.ValueText: "JsonContent" },
        InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: var name } } => Names.Contains(name),
        InvocationExpressionSyntax { Expression: GenericNameSyntax { Identifier.ValueText: var name } } => name != "Create" && Names.Contains(name),
        _ => false
    };

    /// <summary>The reflection-based method and its metadata overload, when <paramref name="invocation"/> can be redirected.</summary>
    public static (IMethodSymbol Original, IMethodSymbol Target)? Match(SemanticModel model, InvocationExpressionSyntax invocation, CancellationToken ct)
    {
        if (model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol { IsGenericMethod: true } method)
            return null;

        var original = method.ReducedFrom ?? method;
        var container = original.ContainingType;

        if (!(SymbolNames.Is(container, "System.Text.Json.JsonSerializer") ||
              SymbolNames.Is(container, "System.Net.Http.Json.HttpClientJsonExtensions") ||
              SymbolNames.Is(container, "System.Net.Http.Json.HttpContentJsonExtensions") ||
              SymbolNames.Is(container, "System.Net.Http.Json.JsonContent")) ||
            !original.OriginalDefinition.GetAttributes().Any(attribute => attribute.AttributeClass?.Name == "RequiresUnreferencedCodeAttribute"))
        {
            return null;
        }

        foreach (var argument in method.TypeArguments)
        {
            if (!Closed(argument))
                return null;
        }

        var definition = original.OriginalDefinition;
        var expected = Without(definition.Parameters, "JsonSerializerOptions");

        foreach (var candidate in container.GetMembers(definition.Name).OfType<IMethodSymbol>())
        {
            if (candidate.Arity != definition.Arity || candidate.Parameters.Count(IsTypeInfo) != 1 ||
                !Same(Without(candidate.Parameters, "JsonTypeInfo`1"), expected))
            {
                continue;
            }

            return (definition, candidate);
        }

        return null;
    }

    /// <summary>The interceptor for a matched call, or null when the call site cannot be intercepted.</summary>
    public static JsonCall? Interceptor(SemanticModel model, InvocationExpressionSyntax invocation, Func<ITypeSymbol, string?> root, CancellationToken ct)
    {
        if (Match(model, invocation, ct) is not var (original, target) ||
            model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol constructed ||
            model.GetInterceptableLocation(invocation, ct) is not { } location)
        {
            return null;
        }

        var roots = new List<string>();

        foreach (var argument in constructed.TypeArguments)
        {
            if (root(argument) is not { } name)
                return null;

            roots.Add(name);
        }

        var typeParameters = string.Join(", ", original.TypeParameters.Select(parameter => parameter.Name));
        var valueType = original.TypeParameters[0].Name;
        var parameters = new StringBuilder();
        var arguments = new StringBuilder();
        var options = original.Parameters.FirstOrDefault(parameter => parameter.Type.Name == "JsonSerializerOptions");
        // HTTP extensions and JsonContent treat missing or null options as the Web defaults; JsonSerializer as its own.
        var web = SymbolNames.IsInNamespace(original.ContainingType, "System.Net.Http.Json");
        var sourceIndex = 0;

        foreach (var parameter in original.Parameters)
        {
            if (parameters.Length != 0)
                _ = parameters.Append(", ");

            if (original.IsExtensionMethod && parameter.Ordinal == 0)
                _ = parameters.Append("this ");

            _ = parameters.Append(RefKind(parameter.RefKind)).Append(Type(parameter.Type)).Append(' ').Append(Identifier(parameter.Name));
        }

        foreach (var parameter in target.Parameters)
        {
            if (arguments.Length != 0)
                _ = arguments.Append(", ");

            if (IsTypeInfo(parameter))
            {
                var source = options is null
                    ? web ? "global::System.Text.Json.JsonSerializerOptions.Web" : "null"
                    : web ? Identifier(options.Name) + " ?? global::System.Text.Json.JsonSerializerOptions.Web" : Identifier(options.Name);
                _ = arguments.Append("global::Cntryl.Portia.Generated.PortiaJson.Info<").Append(valueType).Append(">(").Append(source).Append(')');
                continue;
            }

            while (sourceIndex < original.Parameters.Length && original.Parameters[sourceIndex].Type.Name == "JsonSerializerOptions")
                sourceIndex++;

            var mapped = original.Parameters[sourceIndex++];
            _ = arguments.Append(RefKind(mapped.RefKind)).Append(Identifier(mapped.Name));
        }

        var signature = "public static " + Type(original.ReturnType) + " {0}<" + typeParameters + ">(" + parameters + ")";
        var body = Type(target.ContainingType) + "." + target.Name + "<" + typeParameters + ">(" + arguments + ")";
        return new JsonCall(original.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), signature, body, location.Version,
            location.Data, [.. roots]);
    }

    /// <summary>One file of interceptors; calls to the same method share one interceptor with many locations.</summary>
    public static string Emit(IEnumerable<JsonCall> calls)
    {
        var source = InterceptsLocationPolyfill.AppendTo(new StringBuilder("// <auto-generated />\n#nullable enable annotations\n"), false)
            .Append("namespace Cntryl.Portia.Generated\n{\n    file static class PortiaJsonCalls\n    {\n");
        var index = 0;

        foreach (var group in calls.GroupBy(call => (call.Signature, call.Body)).OrderBy(group => group.Key.Signature, StringComparer.Ordinal)
                     .ThenBy(group => group.Key.Body, StringComparer.Ordinal))
        {
            foreach (var call in group.OrderBy(call => call.Data, StringComparer.Ordinal))
            {
                _ = source.Append("        [global::System.Runtime.CompilerServices.InterceptsLocation(")
                    .Append(call.Version.ToString(CultureInfo.InvariantCulture)).Append(", ")
                    .Append(SymbolDisplay.FormatLiteral(call.Data, true)).Append(")]\n");
            }

            _ = source.Append("        ").AppendFormat(CultureInfo.InvariantCulture, group.Key.Signature, "Call" + index.ToString(CultureInfo.InvariantCulture))
                .Append(" => ").Append(group.Key.Body).Append(";\n");
            index++;
        }

        return source.Append("    }\n}\n").ToString();
    }

    static bool Closed(ITypeSymbol type) => type switch
    {
        ITypeParameterSymbol or IErrorTypeSymbol or IPointerTypeSymbol or IFunctionPointerTypeSymbol => false,
        IArrayTypeSymbol array => Closed(array.ElementType),
        INamedTypeSymbol named => !named.IsAnonymousType && named.TypeArguments.All(Closed),
        _ => type.TypeKind != TypeKind.Dynamic
    };

    static bool IsTypeInfo(IParameterSymbol parameter) =>
        parameter.Type is INamedTypeSymbol { MetadataName: "JsonTypeInfo`1" } type &&
        SymbolNames.IsInNamespace(type, "System.Text.Json.Serialization.Metadata");

    static IParameterSymbol[] Without(IEnumerable<IParameterSymbol> parameters, string metadataName) =>
        [.. parameters.Where(parameter => parameter.Type.MetadataName != metadataName)];

    static bool Same(IParameterSymbol[] left, IParameterSymbol[] right)
    {
        if (left.Length != right.Length)
            return false;

        for (var index = 0; index < left.Length; index++)
        {
            // Annotations differ between overloads (T and T?), but never which overload a call means.
            if (left[index].RefKind != right[index].RefKind ||
                left[index].Type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString() !=
                right[index].Type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString())
            {
                return false;
            }
        }

        return true;
    }

    static string Type(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(
        SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier));

    static string RefKind(RefKind kind) => kind switch
    {
        Microsoft.CodeAnalysis.RefKind.Ref => "ref ",
        Microsoft.CodeAnalysis.RefKind.In => "in ",
        Microsoft.CodeAnalysis.RefKind.Out => "out ",
        _ => ""
    };

    static string Identifier(string name) => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
}
