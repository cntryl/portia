using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Cntryl.Portia;

/// <summary>
///     Intercepts every <c>app.MapPortiaGet/Post/Put/Patch/Delete&lt;TRequest[,TOut]&gt;(pattern)</c>
///     call site and replaces it with generated code that builds <c>TRequest</c> straight from the
///     route, query string, and JSON body — no attributes, no <c>BindAsync</c> on the request type, and
///     no ASP.NET Core reference required by whatever project declares <c>TRequest</c>. A primary
///     constructor parameter binds from the route if its name matches a <c>{token}</c> in the pattern;
///     otherwise it binds from the JSON body on POST/PUT/PATCH, or the query string on GET/DELETE.
///     This only works because interception happens in the compilation that calls the mapping method
///     (which already references ASP.NET Core, since it's calling an ASP.NET Core extension), and
///     <c>TRequest</c> is resolved purely through its symbol — its own source doesn't need to be part
///     of this compilation at all, so it's free to live in a plain class library.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class RequestHttpBindingGenerator : IIncrementalGenerator
{
    static readonly DiagnosticDescriptor UnsupportedBinding = new("PORTIA016", "Unsupported HTTP binding",
        "Cannot generate Portia HTTP binding: {0}", "Portia", DiagnosticSeverity.Error, true);

    static readonly DiagnosticDescriptor OptionalRoute = new("PORTIA026", "Optional route tokens are unsupported",
        "Portia route '{0}' contains optional token '{1}'; use a query parameter or separate endpoint", "Portia",
        DiagnosticSeverity.Error, true);

    static readonly DiagnosticDescriptor DuplicateOperationId = new("PORTIA027", "Duplicate OpenAPI operation ID",
        "Portia mappings produce duplicate operationId '{0}'", "Portia", DiagnosticSeverity.Error, true);

    static readonly HashSet<string> MappingMethodNames =
    [
        "MapPortiaGet", "MapPortiaPost", "MapPortiaPut", "MapPortiaPatch", "MapPortiaDelete",
        "MapPortiaGetStream", "MapPortiaGetSse", "Case"
    ];

    static readonly SymbolDisplayFormat NullableTypeDisplayFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
            SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions
            | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var calls = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node, _) =>
                    node is GenericNameSyntax name && MappingMethodNames.Contains(name.Identifier.ValueText),
                static (syntaxContext, ct) => AnalyzeCall(syntaxContext, ct))
            .Where(static call => call is not null)
            .Select(static (call, _) => call!)
            .WithTrackingName("PortiaHttpBindings")
            .Collect();

        context.RegisterSourceOutput(calls, static (sourceContext, calls) =>
        {
            foreach (var call in calls)
            {
                if (call.Diagnostic is { } diagnostic)
                    sourceContext.ReportDiagnostic(diagnostic.ToDiagnostic());
            }

            foreach (var duplicate in calls.Where(call => call.Model is not null).Select(call => call.Model!)
                         .Where(call => !call.ExcludedFromDescription && call.BodyCasesType is null)
                         .GroupBy(call => call.OperationId, StringComparer.Ordinal)
                         .Where(group =>
                             group.Select(call => call.RequestTypeFullName).Distinct(StringComparer.Ordinal).Count() > 1
                             || group.GroupBy(call => (call.RequestTypeFullName, call.ContainingSymbol),
                                     StringTupleComparer.Instance)
                                 .Any(sameRequestInScope => sameRequestInScope.Count() > 1)))
            {
                foreach (var call in duplicate)
                {
                    sourceContext.ReportDiagnostic(Diagnostic.Create(DuplicateOperationId,
                        call.DiagnosticLocation.ToLocation(), duplicate.Key));
                }
            }
        });
        var assemblyIdentity = context.CompilationProvider.Select(static (compilation, _) =>
            compilation.Assembly.Identity.ToString());
        var files = calls.Combine(assemblyIdentity).SelectMany(static (input, ct) => GeneratedSource.Capture(
                output => Generate(output,
                    [.. input.Left.Where(call => call.Model is not null).Select(call => call.Model!)], false,
                    input.Right), ct))
            .WithTrackingName("PortiaHttpGeneratedFiles");
        context.RegisterSourceOutput(files,
            static (output, file) => GeneratedSource.Add(output, file.HintName, file.Source));
        var shapes = calls.Select(static (models, _) => models.Where(call => call.Model is not null)
                .Select(call => call.Model!).Distinct(BindingComparer.Instance).ToImmutableArray())
            .WithComparer(BindingArrayComparer.Instance)
            .WithTrackingName("PortiaHttpBindingShapes");
        var implementations = shapes.Combine(assemblyIdentity).SelectMany(static (input, ct) => GeneratedSource.Capture(
            output => Generate(output, input.Left, true, input.Right), ct));
        context.RegisterSourceOutput(implementations,
            static (output, file) => GeneratedSource.Add(output, file.HintName, file.Source));
    }

    static CallAnalysis? AnalyzeCall(GeneratorSyntaxContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var name = (GenericNameSyntax)context.Node;

        if (name.Ancestors().OfType<CrefSyntax>().Any())
            return null;

        ExpressionSyntax expression = name.Parent is MemberAccessExpressionSyntax access && access.Name == name
            ? access
            : name;

        if (context.SemanticModel.GetSymbolInfo(expression, ct).Symbol is not IMethodSymbol method ||
            method.TypeArguments.Length is not (1 or 2))
        {
            return null;
        }

        var bodyCase = name.Identifier.ValueText == "Case" &&
                       (SymbolNames.Is(method.ContainingType, "Cntryl.Portia.PortiaPutBodyCases") ||
                        SymbolNames.Is(method.ContainingType, "Cntryl.Portia.PortiaPutBodyCases`1"));

        if (!bodyCase && !SymbolNames.Is(method.ContainingType, "Cntryl.Portia.PortiaEndpointRouteBuilderExtensions"))
            return null;

        if (expression.Parent is not InvocationExpressionSyntax invocation || invocation.Expression != expression)
            return Invalid(expression, "mapping method groups are unsupported; use a concrete direct mapping call");

        foreach (var lambda in invocation.Ancestors().OfType<LambdaExpressionSyntax>())
        {
            if (context.SemanticModel.GetTypeInfo(lambda, ct).ConvertedType is INamedTypeSymbol
                {
                    Name: "Expression", Arity: 1
                } converted
                && converted.ContainingNamespace.ToDisplayString() == "System.Linq.Expressions")
            {
                return Invalid(invocation,
                    "expression-tree mappings are unsupported; use a concrete direct mapping call");
            }
        }

        if (method.TypeArguments[0] is not INamedTypeSymbol requestType || !GeneratedTypeShape.IsSupported(requestType))
            return Invalid(invocation, "use an accessible, concrete, non-generic request type");

        var operation = context.SemanticModel.GetOperation(invocation, ct) as IInvocationOperation;
        var configured = operation?.Arguments.Any(argument => argument.Parameter?.Name == "configure") == true;
        var mapping = operation;

        if (bodyCase)
        {
            var receiver = expression is MemberAccessExpressionSyntax member ? member.Expression : null;

            while (receiver is InvocationExpressionSyntax earlier &&
                   earlier.Expression is MemberAccessExpressionSyntax previous &&
                   previous.Name.Identifier.ValueText == "Case")
            {
                receiver = previous.Expression;
            }

            mapping = receiver is null ? null : context.SemanticModel.GetOperation(receiver, ct) as IInvocationOperation;

            if (mapping?.TargetMethod.Name != "MapPortiaPutByBody" ||
                !SymbolNames.Is(mapping.TargetMethod.ContainingType, "Cntryl.Portia.PortiaPutBodyExtensions") ||
                mapping.Arguments.FirstOrDefault(argument => argument.Parameter?.Name == "operationId")
                    ?.Value.ConstantValue is not { HasValue: true, Value: string } ||
                mapping.Arguments.FirstOrDefault(argument => argument.Parameter?.Name == "selector")
                    ?.Value.ConstantValue is not { HasValue: true, Value: string })
            {
                return Invalid(invocation, "chain typed cases directly from MapPortiaPutByBody with a literal route, operation ID and selector");
            }
        }


        var constant = mapping?.Arguments.FirstOrDefault(a => a.Parameter?.Name == "pattern")?.Value.ConstantValue;

        if (constant is not { HasValue: true, Value: string pattern })
            return Invalid(invocation, "the route must be a compile-time string constant");


        var optionalToken = HttpBindingShape.RouteTokenPattern.Matches(pattern).Cast<Match>()
            .FirstOrDefault(HttpBindingShape.IsOptionalRouteToken);

        if (optionalToken is not null)
        {
            return new CallAnalysis(null,
                new HttpBindingDiagnostic(HttpBindingDiagnosticKind.OptionalRoute,
                    DiagnosticLocation.From(invocation.GetLocation()), pattern, optionalToken.Groups[1].Value));
        }


        var verb = method.Name switch
        {
            "MapPortiaGet" or "MapPortiaGetStream" or "MapPortiaGetSse" => "Get",
            "MapPortiaPost" => "Post",
            "MapPortiaPut" or "Case" => "Put",
            "MapPortiaPatch" => "Patch",
            "MapPortiaDelete" => "Delete",
            _ => null
        };

        if (verb == null)
            return null;

        // A mutating verb whose request also opted into IQueuable automatically gets the
        // Prefer-header enqueue pivot — there's no separate "Async"-suffixed method to remember;
        // the same MapPortiaPost/Put/Patch/Delete call just behaves differently based on what the
        // request itself declared, exactly like every other transport marker in this framework.
        var isQueuable = requestType.AllInterfaces.Any(iface => SymbolNames.Is(iface, "Cntryl.Portia.IQueuable"));

        var kind = method.Name switch
        {
            "MapPortiaGetStream" => CallKind.Stream,
            "MapPortiaGetSse" => CallKind.Sse,
            _ when !bodyCase && verb != "Get" && isQueuable => CallKind.Queue,
            _ => CallKind.Send
        };

        if (kind == CallKind.Queue && method.TypeArguments.Length == 2)
        {
            return Invalid(invocation,
                "asynchronous queue dispatch requires a no-result IRequest; remove IQueuable from a result-bearing request");
        }

        var resultTypeSymbol = bodyCase ? method.ContainingType.TypeArguments.FirstOrDefault() :
            kind is CallKind.Queue || method.TypeArguments.Length != 2 ? null : method.TypeArguments[1];
        var bodyCasesType = bodyCase ? method.ContainingType.ToDisplayString(NullableTypeDisplayFormat) : null;
        var resultType = resultTypeSymbol?.ToDisplayString(NullableTypeDisplayFormat);
        var resultRuntimeType = resultTypeSymbol?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var resultIsNullable = resultTypeSymbol is not null && IsNullableType(resultTypeSymbol);
        var createOutcome = configured && kind is CallKind.Send && resultTypeSymbol is INamedTypeSymbol outcome &&
                            (SymbolNames.Is(outcome, "Cntryl.Portia.PortiaCreateOutcome`1") ||
                             SymbolNames.Is(outcome, "Cntryl.Portia.PortiaCreateOutcome"));
        var createPayload = createOutcome && resultTypeSymbol is INamedTypeSymbol genericOutcome &&
                            SymbolNames.Is(genericOutcome, "Cntryl.Portia.PortiaCreateOutcome`1")
            ? genericOutcome.TypeArguments[0]
            : null;
        var createRequestMembers = createOutcome ? CreateRequestMembers(requestType) : null;
        var createPayloadMembers = createPayload is INamedTypeSymbol payloadType
            ? CreateRequestMembers(payloadType)
            : null;
        var createPayloadType = createPayload?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var createPayloadIsNullable = createPayload is not null && IsNullableType(createPayload);

        CallAnalysis? Mapping(ParameterModel[] parameters, bool hasDefaultBinder)
        {
            var location = context.SemanticModel.GetInterceptableLocation(invocation, ct);
            return location is null
                ? Invalid(invocation, "this call cannot be intercepted; use a concrete direct mapping call")
                : new CallAnalysis(new CallModel(
                    requestType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), requestType.Name,
                    resultType, resultRuntimeType, resultIsNullable, kind, verb, parameters,
                    InterceptableLocationModel.From(location),
                    DiagnosticLocation.From(invocation.GetLocation()), ContainingScope(invocation),
                    context.SemanticModel.GetEnclosingSymbol(invocation.SpanStart, ct)?.ContainingType
                        ?.ToDisplayString() ?? "TopLevel",
                    IsExcludedFromDescription(invocation), configured, hasDefaultBinder,
                    createOutcome, createRequestMembers, createPayloadType, createPayloadMembers,
                    createPayloadIsNullable, bodyCasesType), null);
        }

        var conditionalMembers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var member in requestType.GetMembers().OfType<IPropertySymbol>())
        {
            foreach (var attribute in RequiredWhenShape.Attributes(member))
            {
                var condition = RequiredWhenShape.Resolve(requestType, member, attribute);

                if (condition is null)
                    return Invalid(invocation, "RequiredWhen needs readable constructor-bound members, a nullable target and an ordinal string selector without a default");

                _ = conditionalMembers.Add(member.Name);
                _ = conditionalMembers.Add(condition.Selector);
            }
        }


        var primaryConstructor = HttpBindingShape.SinglePublicConstructor(requestType);

        if (primaryConstructor is null)
        {
            return configured && conditionalMembers.Count == 0
                ? Mapping([], false)
                : Invalid(invocation, "the request must expose exactly one public constructor");
        }

        if (!configured && HttpBindingShape.HasUnsetRequiredMembers(requestType, primaryConstructor))
        {
            return Invalid(invocation,
                "required members are not bound; bind them through constructor parameters or mark the constructor [SetsRequiredMembers]");
        }

        var routeTokens = HttpBindingShape.RouteTokenPattern.Matches(pattern)
            .Cast<Match>()
            .Select(m => m.Groups[1].Value)
            .ToArray();

        var bodyCapable = verb is "Post" or "Put" or "Patch";

        var parameters = primaryConstructor.Parameters
            .Select(parameter =>
            {
                var routeToken = routeTokens.FirstOrDefault(token =>
                    HttpBindingShape.Normalize(token) == HttpBindingShape.Normalize(parameter.Name));
                var source = routeToken is not null
                    ? ParameterSource.Route
                    : bodyCapable
                        ? ParameterSource.Body
                        : verb == "Get" && parameter.Type is INamedTypeSymbol type && SymbolNames.Is(type, "Cntryl.Portia.PageRequest")
                            ? ParameterSource.Page
                        : ParameterSource.Query;

                var underlying = parameter.Type is INamedTypeSymbol
                {
                    OriginalDefinition.SpecialType: SpecialType.System_Nullable_T
                } named
                    ? named.TypeArguments[0]
                    : parameter.Type;
                var property = requestType.GetMembers().OfType<IPropertySymbol>()
                    .FirstOrDefault(p => string.Equals(p.Name, parameter.Name, StringComparison.OrdinalIgnoreCase));
                var jsonName = property?.GetAttributes().FirstOrDefault(a =>
                        a.AttributeClass is { } attributeType && SymbolNames.Is(attributeType,
                            "System.Text.Json.Serialization.JsonPropertyNameAttribute"))
                    ?.ConstructorArguments.FirstOrDefault().Value as string;
                var typeName = parameter.Type.ToDisplayString(NullableTypeDisplayFormat);
                var runtimeTypeName = parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                return new ParameterModel(
                    parameter.Name, typeName, runtimeTypeName,
                    underlying.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), source, routeToken,
                    parameter.NullableAnnotation == NullableAnnotation.Annotated ||
                    !SymbolEqualityComparer.Default.Equals(underlying, parameter.Type),
                    parameter.HasExplicitDefaultValue ? DefaultValue(parameter, typeName) : null,
                    jsonName,
                    underlying.TypeKind == TypeKind.Enum,
                    HttpBindingShape.GetTextParseKind(underlying),
                    HttpBindingShape.IsSupportedParameter(parameter, true),
                    conditionalMembers.Contains(parameter.Name));
            })
            .ToArray();

        var pages = parameters.Count(parameter => parameter.Source == ParameterSource.Page);

        if (pages > 1 || pages == 1 && parameters.Any(parameter => parameter.Source == ParameterSource.Query
            && (parameter.JsonName ?? parameter.Name).ToLowerInvariant() is "cursor" or "limit" or "includetotal"))
        {
            return Invalid(invocation, "a GET can bind one PageRequest and its cursor, limit, and includeTotal query names must be unique");
        }

        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = primaryConstructor.Parameters[i];

            if (parameters[i].JsonOnly && parameters[i].Source != ParameterSource.Body)
                return Invalid(invocation, $"RequiredWhen member '{parameter.Name}' must bind from the JSON body");

            if (parameters[i].Source == ParameterSource.Page && parameters[i] is { Nullable: true } or { Default: not null })
                return Invalid(invocation, "a GET PageRequest must be a non-nullable constructor parameter with no explicit default");

            if (parameters[i].Source != ParameterSource.Page &&
                !HttpBindingShape.IsSupportedParameter(parameter, parameters[i].Source != ParameterSource.Body))
            {
                return configured
                    ? Mapping([], false)
                    : Invalid(invocation,
                        $"parameter '{parameter.Name}' requires a supported scalar TryParse for route/query binding; move complex values into a JSON body");
            }
        }

        return Mapping(parameters, true);
    }

    static CallAnalysis Invalid(ExpressionSyntax invocation, string reason) =>
        new(null, new HttpBindingDiagnostic(HttpBindingDiagnosticKind.UnsupportedBinding,
            DiagnosticLocation.From(invocation.GetLocation()), reason));

    static bool IsNullableType(ITypeSymbol type) =>
        type.NullableAnnotation == NullableAnnotation.Annotated
        || type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };

    static string[] CreateRequestMembers(INamedTypeSymbol request)
    {
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var type = request; type is not null; type = type.BaseType)
        {
            foreach (var member in type.GetMembers())
            {
                if (!member.CanBeReferencedByName || !seen.Add(member.Name) ||
                    member is { IsStatic: true } or { DeclaredAccessibility: not Accessibility.Public })
                {
                    continue;
                }

                var memberType = member switch
                {
                    IPropertySymbol { IsIndexer: false, GetMethod.DeclaredAccessibility: Accessibility.Public } property
                        => property.Type,
                    IFieldSymbol { IsFixedSizeBuffer: false } field => field.Type,
                    _ => null
                };

                if (memberType is null or { IsRefLikeType: true } or { TypeKind: TypeKind.Pointer or TypeKind.FunctionPointer }
                    || member.GetAttributes().Any(attribute => attribute.AttributeClass is { } attributeType &&
                        SymbolNames.Is(attributeType, "System.ObsoleteAttribute")))
                {
                    continue;
                }

                names.Add(member.Name);
            }
        }


        return [.. names.OrderBy(name => name, StringComparer.Ordinal)];
    }

    static string DefaultValue(IParameterSymbol parameter, string typeName) => parameter.ExplicitDefaultValue is null
        ? "default!"
        : $"({typeName})({NonFiniteLiteral(parameter.ExplicitDefaultValue) ?? SymbolDisplay.FormatPrimitive(parameter.ExplicitDefaultValue, true, false)})";

    // FormatPrimitive renders a non-finite value as a bare NaN or Infinity, and a decimal without its 'm'
    // suffix, where a large value is not a valid integer literal; none of those is C#.
    static string? NonFiniteLiteral(object value) => value switch
    {
        decimal number => number.ToString(CultureInfo.InvariantCulture) + "m",
        double number when double.IsNaN(number) => "double.NaN",
        double number when double.IsPositiveInfinity(number) => "double.PositiveInfinity",
        double number when double.IsNegativeInfinity(number) => "double.NegativeInfinity",
        float number when float.IsNaN(number) => "float.NaN",
        float number when float.IsPositiveInfinity(number) => "float.PositiveInfinity",
        float number when float.IsNegativeInfinity(number) => "float.NegativeInfinity",
        _ => null
    };

    static string Literal(string value) => SymbolDisplay.FormatLiteral(value, true);

    // Whether an endpoint is described is a property of the endpoint, not of the order its
    // conventions were written in, so the whole builder chain is walked rather than only the call
    // directly attached to the mapping. An exclusion applied through a local — the mapping's own
    // result, or the group it was mapped on — counts too; anything further away is left to the
    // runtime document check.
    static bool IsExcludedFromDescription(InvocationExpressionSyntax invocation)
    {
        SyntaxNode current = invocation;

        for (;
             current.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax next } access;
             current = next)
        {
            if (access.Name.Identifier.ValueText == "ExcludeFromDescription")
                return true;
        }


        if (current.Parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax result }
            && ExcludesLocal(invocation, result.Identifier.ValueText))
        {
            return true;
        }

        return invocation.Expression is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax receiver }
               && ExcludesLocal(invocation, receiver.Identifier.ValueText);
    }

    // Only calls in the same executable scope count: a local function or lambda has its own locals, and a
    // same-named local there is a different variable.
    static bool ExcludesLocal(InvocationExpressionSyntax invocation, string local)
    {
        var scope = ExecutableScope(invocation);
        return scope is not null && scope.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(candidate =>
            ExecutableScope(candidate) == scope &&
            candidate.Expression is MemberAccessExpressionSyntax
            {
                Name.Identifier.ValueText: "ExcludeFromDescription",
                Expression: IdentifierNameSyntax target
            }
            && target.Identifier.ValueText == local);
    }

    static SyntaxNode? ExecutableScope(SyntaxNode node) => node.Ancestors().FirstOrDefault(ancestor =>
        ancestor is LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax or BaseMethodDeclarationSyntax
            or AccessorDeclarationSyntax or CompilationUnitSyntax);

    static string ContainingScope(InvocationExpressionSyntax invocation)
    {
        var declaration = invocation.Ancestors()
            .FirstOrDefault(node => node is LocalFunctionStatementSyntax or BaseMethodDeclarationSyntax);
        return declaration is null
            ? invocation.SyntaxTree.FilePath + ":top-level"
            : invocation.SyntaxTree.FilePath + ":" + declaration.SpanStart.ToString(CultureInfo.InvariantCulture);
    }

    static string CamelCase(string value)
    {
        if (value.Length == 0 || !char.IsUpper(value[0]))
            return value;

        var chars = value.ToCharArray();

        for (var i = 0; i < chars.Length; i++)
        {
            if (i == 1 && !char.IsUpper(chars[i]))
                break;

            var hasNext = i + 1 < chars.Length;

            if (i > 0 && hasNext && !char.IsUpper(chars[i + 1]))
                break;

            chars[i] = char.ToLowerInvariant(chars[i]);
        }


        return new string(chars);
    }

    static void Generate(
        GeneratedOutput context,
        ImmutableArray<CallModel> calls,
        bool implementationsOnly,
        string assemblyIdentity
    )
    {
        if (calls.IsDefaultOrEmpty)
            return;

        var implementations = new Dictionary<CallModel, string>(BindingComparer.Instance);

        foreach (var call in calls)
        {
            context.CancellationToken.ThrowIfCancellationRequested();

            if (implementations.ContainsKey(call))
                continue;

            implementations.Add(call,
                GeneratedSource.Label(call.RequestTypeName) + "_" +
                GeneratedSource.Identity(assemblyIdentity + "\n" + BindingIdentity(call)));
        }


        if (implementationsOnly)
        {
            foreach (var bucket in GeneratedSource.Buckets(implementations, entry => entry.Value,
                         context.CancellationToken))
            {
                var source = Header().AppendLine("namespace Cntryl.Portia.Generated;").AppendLine();

                foreach (var implementation in bucket.Items)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    source.Append("internal static class PortiaHttpBinding_").Append(implementation.Value).AppendLine()
                        .AppendLine("{");
                    AppendImplementation(source, implementation.Key);
                    source.AppendLine("}").AppendLine();
                }


                GeneratedSource.Add(context,
                    "PortiaHttpBinding." + (bucket.Key.Length == 0 ? "Root" : bucket.Key) + ".g.cs", source.ToString());
            }

            return;
        }

        foreach (var group in calls.GroupBy(call => call.CallingType, StringComparer.Ordinal))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var identity = GeneratedSource.Identity(group.Key);
            var source = InterceptsLocationPolyfill.AppendTo(Header(), true)
                .AppendLine("namespace Cntryl.Portia.Generated").AppendLine("{")
                .AppendLine("    file static class PortiaHttpInterceptors").AppendLine("    {");

            foreach (var binding in group.GroupBy(call => call, BindingComparer.Instance))
            {
                foreach (var call in binding)
                {
                    source.Append("        [global::System.Runtime.CompilerServices.InterceptsLocation(")
                        .Append(call.Location.Version).Append(", ").Append(Literal(call.Location.Data))
                        .AppendLine(")]");
                }

                var callModel = binding.Key;
                var implementation = implementations[callModel];

                if (callModel.BodyCasesType is { } bodyCases)
                {
                    source.Append("        public static ").Append(bodyCases).Append(" Call_").Append(implementation)
                        .Append("(this ").Append(bodyCases).Append(" cases, string value) => PortiaHttpBinding_")
                        .Append(implementation).AppendLine(".Map(cases, value);");
                }
                else
                {
                    source.Append(
                            "        public static global::Microsoft.AspNetCore.Builder.IEndpointConventionBuilder Call_")
                        .Append(implementation)
                        .Append("(this global::Microsoft.AspNetCore.Routing.IEndpointRouteBuilder app, string pattern")
                        .Append(callModel.Configured
                            ? ", global::System.Action<" + ConfigurationType(callModel) + "> configure"
                            : string.Empty)
                        .Append(") => PortiaHttpBinding_").Append(implementation).Append(".Map(app, pattern")
                        .Append(callModel.Configured ? ", configure" : string.Empty).AppendLine(");");
                }
            }


            source.AppendLine("    }").AppendLine("}");
            GeneratedSource.Add(context,
                "PortiaHttpInterceptors." + GeneratedSource.Label(group.Key) + "." + identity + ".g.cs",
                source.ToString());
        }
    }

    static StringBuilder Header() => new StringBuilder()
        .AppendLine("// <auto-generated />")
        .AppendLine("#nullable enable")
        .AppendLine("using Microsoft.AspNetCore.Builder;")
        .AppendLine("using Microsoft.AspNetCore.Http;")
        .AppendLine("using Microsoft.AspNetCore.Routing;");

    static string BindingIdentity(CallModel call)
    {
        var key = new StringBuilder();

        void Add(string? value) => key.Append((value?.Length ?? -1).ToString(CultureInfo.InvariantCulture)).Append(':')
            .Append(value);

        Add(call.RequestTypeFullName);
        Add(call.RequestTypeName);
        Add(call.ResultType);
        Add(call.ResultRuntimeType);
        Add(call.ResultIsNullable.ToString());
        Add(call.Kind.ToString());
        Add(call.Verb);
        Add(call.Configured.ToString());
        Add(call.HasDefaultBinder.ToString());
        Add(call.BodyCasesType);
        Add(call.IsCreateOutcome.ToString());

        if (call.CreateRequestMembers is { } createMembers)
        {
            Add(call.CreatePayloadIsNullable.ToString());
            Add(call.CreatePayloadTypeFullName);
            Add(createMembers.Length.ToString(CultureInfo.InvariantCulture));

            foreach (var name in createMembers)
                Add(name);

            var payloadMembers = call.CreatePayloadMembers ?? [];
            Add(payloadMembers.Length.ToString(CultureInfo.InvariantCulture));

            foreach (var name in payloadMembers)
                Add(name);
        }

        foreach (var parameter in call.Parameters)
        {
            Add(parameter.Name);
            Add(parameter.Type);
            Add(parameter.RuntimeType);
            Add(parameter.UnderlyingType);
            Add(parameter.Source.ToString());
            Add(parameter.RouteToken);
            Add(parameter.Nullable.ToString());
            Add(parameter.Default);
            Add(parameter.JsonName);
            Add(parameter.IsEnum.ToString());
            Add(parameter.ParseKind.ToString());
            Add(parameter.FormBindable.ToString());
            Add(parameter.JsonOnly.ToString());
        }

        return GeneratedSource.Identity(key.ToString());
    }

    static bool Redirectable(ParameterModel parameter) => parameter.Source is not (ParameterSource.Route or ParameterSource.Page) &&
                                                                     (parameter.Source != ParameterSource.Body ||
                                                                      parameter.FormBindable);

    static string ConfigurationType(CallModel call) => call.Kind is CallKind.Stream or CallKind.Sse
        ? $"global::Cntryl.Portia.PortiaStreamingEndpointConfiguration<{call.RequestTypeFullName}>"
        : $"global::Cntryl.Portia.PortiaEndpointConfiguration<{call.RequestTypeFullName}{(call.ResultType is not null ? ", " + call.ResultType : string.Empty)}>";

    static void AppendImplementation(StringBuilder source, CallModel call)
    {
        var isBodyCase = call.BodyCasesType is not null;
        var bodyElement = isBodyCase ? "bodyRoot" : "body.RootElement";
        var bodyParameters = call.Parameters.Where(p => p.Source == ParameterSource.Body).ToArray();
        var hasBody = bodyParameters.Length > 0;
        var checksRoutedBody = call.Verb is "Post" or "Put" or "Patch" or "Delete" &&
                               call.Parameters.Any(parameter => parameter.Source == ParameterSource.Route);
        var hasConditional = call.Parameters.Any(parameter => parameter.JsonOnly);
        var formBindable = !isBodyCase && hasBody && !hasConditional && bodyParameters.All(p => p.FormBindable);
        var readsForm = !isBodyCase && !hasConditional && (formBindable || checksRoutedBody && !hasBody);
        var configurationType = ConfigurationType(call);


        if (isBodyCase)
        {
            _ = source.Append("    public static ").Append(call.BodyCasesType).Append(" Map(")
                .Append(call.BodyCasesType).AppendLine(" cases, string value)").AppendLine("    {");
        }
        else
        {
            _ = source
                .Append("    public static global::Microsoft.AspNetCore.Builder.IEndpointConventionBuilder Map")
                .Append("(this global::Microsoft.AspNetCore.Routing.IEndpointRouteBuilder app, string pattern")
                .Append(call.Configured
                    ? $", global::System.Action<{configurationType}> configure"
                    : string.Empty)
                .AppendLine(")")
                .AppendLine("    {")
                .AppendLine("        global::Cntryl.Portia.PortiaHttpBinding.RequireHttpServices(app);");
        }

        if (call.Configured || call.HasDefaultBinder)
        {
            _ = source.AppendLine("        var httpMembers = new global::Cntryl.Portia.PortiaHttpMember[]")
                .AppendLine("        {");

            foreach (var parameter in call.Parameters)
            {
                _ = source.Append("            new(").Append(Literal(parameter.Name)).Append(", ")
                    .Append(Literal(parameter.Source.ToString().ToLowerInvariant())).Append(", ")
                    .Append(Redirectable(parameter) || parameter.Source == ParameterSource.Route ? "true" : "false")
                    .AppendLine("),");
            }


            _ = source.AppendLine("        };");
        }

        if (call.Configured)
        {
            _ = source.Append("        var configuration = new ").Append(configurationType).AppendLine("();")
                .AppendLine("        configure(configuration);")
                .Append("        configuration.Validate(")
                .Append(call.HasDefaultBinder ? "false" : "true")
                .AppendLine(", httpMembers);");
        }

        // Application-wide header bindings reach endpoints mapped without configuration, so every
        // default-binder endpoint resolves its member sources once, when it is mapped.
        if (call.HasDefaultBinder)
        {
            _ = source.Append("        var memberSources = ")
                .Append(isBodyCase ? $"cases.ResolveSources<{call.RequestTypeFullName}>(httpMembers, {(hasConditional ? "true" : "false")})"
                    : call.Configured
                        ? "configuration.ResolveMemberSources(app, httpMembers)"
                        : $"global::Cntryl.Portia.PortiaHttpBinding.ResolveMemberSources<{call.RequestTypeFullName}>(app, httpMembers)")
                .AppendLine(";");
        }

        if (hasConditional && !isBodyCase)
        {
            _ = source.Append("        global::Cntryl.Portia.PortiaHttpBinding.ValidateRequiredWhen<")
                .Append(call.RequestTypeFullName).Append(">(app, httpMembers, memberSources, ")
                .Append(call.Configured ? "configuration.Binder is not null" : "false").AppendLine(");");
        }

        if (isBodyCase)
        {
            _ = source.Append("        cases.AddGeneratedCase<").Append(call.RequestTypeFullName)
                .AppendLine(">(value, new global::Cntryl.Portia.PortiaOpenApiParameter[]").AppendLine("        {");
            AppendOpenApiParameters();
            _ = source.Append("        }, memberSources, ").Append(call.ResultIsNullable ? "true" : "false")
                .AppendLine(", Handle);").AppendLine("        return cases;").AppendLine();
        }
        else
        {
            _ = source
                // Mapping the handler as a RequestDelegate keeps RequestDelegateFactory — and the
                // reflection it needs to bind parameters — out of the consumer's AOT build. That
                // overload adds no MethodInfo, and ApiExplorer describes only endpoints that carry
                // one, so the handler's own metadata is supplied explicitly beside Portia's.
                .AppendLine("        global::Microsoft.AspNetCore.Http.RequestDelegate handler = Dispatch;")
                .Append("        var builder = app.MapMethods(pattern, new[] { \"").Append(call.Verb.ToUpperInvariant())
                .Append("\" }, handler)")
                .AppendLine()
                .Append("            .WithMetadata(handler.Method, ")
                .Append(formBindable ? "new global::Cntryl.Portia.PortiaFormBindableBody(), " : string.Empty)
                .Append("new global::Cntryl.Portia.PortiaOpenApiOperation(")
                .Append(Literal(call.OperationId)).Append(", ")
                .Append(call.ResultRuntimeType is null ? "null" : $"typeof({call.ResultRuntimeType})").Append(", ")
                .Append(call.ResultType is null && call.Kind is CallKind.Send or CallKind.Queue ? "true" : "false")
                .Append(", ")
                .Append(call.Kind == CallKind.Stream ? "true" : "false").Append(", ")
                .Append(call.Kind == CallKind.Sse ? "true" : "false").Append(", ")
                .Append(call.Kind == CallKind.Queue ? "true" : "false")
                .AppendLine(", new global::Cntryl.Portia.PortiaOpenApiParameter[]")
                .AppendLine("            {");
            AppendOpenApiParameters();

            _ = source.Append("            }) { RequestType = typeof(").Append(call.RequestTypeFullName)
                .Append("), ResultIsNullable = ")
                .Append(call.ResultIsNullable ? "true" : "false")
                .AppendLine(" });");

            if (call.HasDefaultBinder)
                _ = source.AppendLine("        memberSources.ApplyMetadata(builder);");


            if (call.IsCreateOutcome && call.CreateRequestMembers is { } createMembers)
            {
                _ = source.AppendLine("        configuration.ApplyMetadata(app, builder,")
                    .Append("            new global::System.Collections.Generic.Dictionary<string, global::System.Func<")
                    .Append(call.RequestTypeFullName).AppendLine(", object?>>")
                    .AppendLine("            {");

                foreach (var name in createMembers)
                {
                    _ = source.Append("                [").Append(Literal(name)).Append("] = static request => request.@")
                        .Append(name).AppendLine(",");
                }

                _ = source.AppendLine("            },");

                if (call.CreatePayloadTypeFullName is { } payloadTypeName)
                {
                    _ = source.AppendLine(
                        "            new global::System.Collections.Generic.Dictionary<string, global::System.Func<object?, object?>>")
                        .AppendLine("            {");

                    foreach (var name in call.CreatePayloadMembers ?? [])
                    {
                        _ = source.Append("                [").Append(Literal(name))
                            .Append("] = static payload => ((").Append(payloadTypeName).Append(")payload!).@")
                            .Append(name).AppendLine(",");
                    }

                    _ = source.AppendLine("            },");
                }
                else
                {
                    _ = source.AppendLine("            null,");
                }


                _ = source.AppendLine(call.CreatePayloadIsNullable ? "            true);" : "            false);");
            }
            else if (call.Configured)
            {
                _ = source.AppendLine("        configuration.ApplyMetadata(app, builder);");
            }

            _ = source
                .AppendLine("        global::Cntryl.Portia.PortiaHttpBinding.ApplyStartupAdmission(builder);")
                .AppendLine("        return builder;").AppendLine();

        }

        void AppendOpenApiParameters()
        {
            foreach (var parameter in call.Parameters)
            {
                var wireNameExpression = parameter.Source == ParameterSource.Route ? Literal(parameter.RouteToken!)
                    : parameter.JsonName is not null ? Literal(parameter.JsonName) : "default(string)";
                _ = source.Append("                new(").Append(Literal(parameter.Name)).Append(", typeof(")
                    .Append(parameter.RuntimeType).Append("), ")
                    .Append(Literal(parameter.Source.ToString().ToLowerInvariant())).Append(", ")
                    .Append(!parameter.Nullable && parameter.Default is null ? "true" : "false").Append(", ")
                    .Append(parameter.Default is not null ? "true" : "false").Append(", ")
                    .Append(parameter.Default ?? "null").Append(", ").Append(wireNameExpression)
                    .Append(") { IsNullable = ").Append(parameter.Nullable ? "true" : "false").AppendLine(" },");
            }

        }

        var extraParameters = call.Kind is CallKind.Queue
            ? ", global::Cntryl.Portia.IRequestQueuePublisher queue"
            : string.Empty;

        // Streaming results defer enumeration to a writer that maps authorization before
        // starting the response and owns the iterator through completion or cancellation.
        var returnType = call.Kind switch
        {
            CallKind.Stream or CallKind.Sse when call.Configured =>
                "global::System.Threading.Tasks.Task<global::Microsoft.AspNetCore.Http.IResult>",
            CallKind.Stream => "global::Microsoft.AspNetCore.Http.IResult",
            CallKind.Sse => "global::Microsoft.AspNetCore.Http.IResult",
            CallKind.Send or CallKind.Queue =>
                "global::System.Threading.Tasks.Task<global::Microsoft.AspNetCore.Http.IResult>",
            _ => throw new ArgumentOutOfRangeException(nameof(call))
        };
        var handlePrefix = call.Kind is CallKind.Stream or CallKind.Sse && !call.Configured ? string.Empty : "async ";
        var bindingFailure = call.Kind is CallKind.Stream or CallKind.Sse
            ? "throw new global::Microsoft.AspNetCore.Http.BadHttpRequestException(\"Malformed request.\");"
            : "return global::Cntryl.Portia.PortiaHttpBinding.Problem(400, \"Malformed request.\");";

        if (!isBodyCase)
        {
            _ = source
                .AppendLine(
                    "        async global::System.Threading.Tasks.Task Dispatch(global::Microsoft.AspNetCore.Http.HttpContext httpContext)")
                .AppendLine("        {")
                .AppendLine("            try")
                .AppendLine("            {");

            if (!string.Equals(call.Verb, "Get", StringComparison.Ordinal))
            {
                // A state-changing request is refused before binding reads anything from it.
                _ = source
                    .AppendLine(
                        "                if (global::Cntryl.Portia.PortiaHttpBinding.RejectCrossOrigin(httpContext) is { } crossOrigin)")
                    .AppendLine("                {")
                    .AppendLine("                    await crossOrigin.ExecuteAsync(httpContext).ConfigureAwait(false);")
                    .AppendLine("                    return;")
                    .AppendLine("                }");
            }


            _ = source
                .AppendLine(
                    "                var bus = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<global::Cntryl.Portia.IRequestBus>(httpContext.RequestServices);");

            if (call.Kind == CallKind.Queue)
            {
                _ = source.AppendLine(
                    "                var queue = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<global::Cntryl.Portia.IRequestQueuePublisher>(httpContext.RequestServices);");
            }


            _ = source.Append("                var result = ");

            if (call.Kind is CallKind.Send or CallKind.Queue || call.Configured)
                _ = source.Append("await ");


            _ = source.Append("Handle(httpContext, bus")
                .Append(call.Kind is CallKind.Queue ? ", queue" : string.Empty)
                .AppendLine(", httpContext.RequestAborted);")
                .AppendLine("                await result.ExecuteAsync(httpContext).ConfigureAwait(false);")
                .AppendLine("            }")
                .AppendLine(
                    "            catch (global::Cntryl.Portia.HttpPayloadTooLargeException ex) when (!httpContext.Response.HasStarted)")
                .AppendLine("            {")
                .AppendLine(
                    "                await global::Cntryl.Portia.PortiaHttpBinding.Problem(413, ex.Message).ExecuteAsync(httpContext).ConfigureAwait(false);")
                .AppendLine("            }")
                .AppendLine(
                    "            catch (global::Cntryl.Portia.HttpUnsupportedMediaTypeException ex) when (!httpContext.Response.HasStarted)")
                .AppendLine("            {")
                .AppendLine(
                    "                await global::Cntryl.Portia.PortiaHttpBinding.Problem(415, ex.Message).ExecuteAsync(httpContext).ConfigureAwait(false);")
                .AppendLine("            }")
                .AppendLine(
                    "            catch (global::Microsoft.AspNetCore.Antiforgery.AntiforgeryValidationException) when (!httpContext.Response.HasStarted)")
                .AppendLine("            {")
                .AppendLine(
                    "                await global::Cntryl.Portia.PortiaHttpBinding.Problem(400, \"Invalid antiforgery token.\").ExecuteAsync(httpContext).ConfigureAwait(false);")
                .AppendLine("            }")
                .AppendLine(
                    "            catch (global::Microsoft.AspNetCore.Http.BadHttpRequestException ex) when (!httpContext.Response.HasStarted)")
                .AppendLine("            {")
                .AppendLine(
                    "                await global::Cntryl.Portia.PortiaHttpBinding.Problem(400, ex.Message).ExecuteAsync(httpContext).ConfigureAwait(false);")
                .AppendLine("            }")
                .AppendLine(
                    "            catch (global::Cntryl.Portia.EventStreamConcurrencyException) when (!httpContext.Response.HasStarted)")
                .AppendLine("            {")
                .AppendLine(
                    "                await global::Cntryl.Portia.ResultHttpExtensions.ToHttpResult(global::Cntryl.Portia.Result.Failure(new global::Cntryl.Portia.RequestError(global::Cntryl.Portia.RequestErrorKind.Conflict, \"The request conflicted with a concurrent update.\", true))).ExecuteAsync(httpContext).ConfigureAwait(false);")
                .AppendLine("            }")
                // A client abort is requested cancellation, not a fault, and nobody can receive a response.
                .AppendLine(
                    "            catch (global::System.OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)")
                .AppendLine("            {")
                .AppendLine("                httpContext.Abort();")
                .AppendLine("            }")
                .AppendLine("            catch (global::System.Exception ex) when (!httpContext.Response.HasStarted)")
                .AppendLine("            {")
                .AppendLine(
                    "                await global::Cntryl.Portia.PortiaHttpBinding.Unexpected(httpContext, ex).ExecuteAsync(httpContext).ConfigureAwait(false);")
                .AppendLine("            }")
                .AppendLine("            catch (global::System.Exception)")
                .AppendLine("            {")
                .AppendLine("                httpContext.Abort();")
                .AppendLine("            }")
                .AppendLine("        }")
                .AppendLine();

        }

        _ = source
            .Append("        ").Append(handlePrefix).Append(returnType).Append(" Handle(")
            .Append("global::Microsoft.AspNetCore.Http.HttpContext httpContext, global::Cntryl.Portia.IRequestBus bus")
            .Append(extraParameters)
            .Append(isBodyCase ? ", global::System.Text.Json.JsonElement bodyRoot" : string.Empty)
            .AppendLine(", global::System.Threading.CancellationToken ct)")
            .AppendLine("        {");

        _ = source.AppendLine(
            "            var jsonOptions = global::Cntryl.Portia.PortiaHttpBinding.GetJsonOptions(httpContext);");

        if (call.Configured)
        {
            _ = source.Append("            ").Append(call.RequestTypeFullName).AppendLine(" request;")
                .AppendLine("            if (configuration.Binder is not null)")
                .AppendLine("            {")
                .AppendLine("                try")
                .AppendLine("                {")
                .AppendLine("                    if (configuration.HasBody)")
                .AppendLine("                    {")
                .AppendLine(
                    "                        global::Cntryl.Portia.PortiaHttpBinding.EnsureBodyWithinLimit(httpContext);")
                .AppendLine(
                    "                        global::Microsoft.AspNetCore.Http.HttpRequestRewindExtensions.EnableBuffering(httpContext.Request);")
                .AppendLine("                        try")
                .AppendLine("                        {")
                .AppendLine(
                    "                            await httpContext.Request.Body.CopyToAsync(global::System.IO.Stream.Null, ct).ConfigureAwait(false);")
                .AppendLine("                        }")
                .AppendLine(
                    "                        catch (global::Microsoft.AspNetCore.Http.BadHttpRequestException ex) when (ex.StatusCode == 413)")
                .AppendLine("                        {")
                .AppendLine(
                    "                            throw new global::Cntryl.Portia.HttpPayloadTooLargeException();")
                .AppendLine("                        }")
                .AppendLine("                        httpContext.Request.Body.Position = 0;")
                .AppendLine("                    }")
                .AppendLine(
                    "                    request = await configuration.Binder(httpContext, ct).ConfigureAwait(false);")
                .AppendLine(
                    "                    if ((object?)request is null) throw new global::System.InvalidOperationException(\"OnBind returned null.\");")
                .AppendLine("                }")
                .AppendLine("                catch (global::System.Text.Json.JsonException)")
                .AppendLine("                {")
                .AppendLine(
                    "                    throw new global::Microsoft.AspNetCore.Http.BadHttpRequestException(\"Malformed request.\");")
                .AppendLine("                }")
                .AppendLine("                catch (global::System.FormatException)")
                .AppendLine("                {")
                .AppendLine(
                    "                    throw new global::Microsoft.AspNetCore.Http.BadHttpRequestException(\"Malformed request.\");")
                .AppendLine("                }")
                .AppendLine("                catch (global::System.OverflowException)")
                .AppendLine("                {")
                .AppendLine(
                    "                    throw new global::Microsoft.AspNetCore.Http.BadHttpRequestException(\"Malformed request.\");")
                .AppendLine("                }")
                .AppendLine("            }")
                .AppendLine("            else")
                .AppendLine("            {");
        }


        if (call.HasDefaultBinder)
        {
            foreach (var (parameter, i) in call.Parameters.Select((p, i) => (p, i)))
                _ = source.Append("            ").Append(parameter.Type).Append(" value").Append(i).AppendLine(";");

            _ = source.AppendLine("            try").AppendLine("            {");
            var jsonBody =
                "using var body = await global::Cntryl.Portia.PortiaHttpBinding.ReadJsonBodyAsync(httpContext, " +
                (bodyParameters.Any(parameter =>
                    !parameter.FormBindable && !parameter.Nullable && parameter.Default is null)
                    ? "true"
                    : "false") + ", ct).ConfigureAwait(false);";

            if (readsForm)
            {
                // Scalar-only bodies also accept HTML forms; the JSON wire names name the fields.
                _ = source.AppendLine(
                        "                if (global::Cntryl.Portia.PortiaHttpBinding.HasFormBody(httpContext))")
                    .AppendLine("                {")
                    .AppendLine(
                        "                    var form = await global::Cntryl.Portia.PortiaHttpBinding.ReadFormBodyAsync(httpContext, ct).ConfigureAwait(false);");
                AppendValues(true, "                    ");
                _ = source.AppendLine("                }")
                    .AppendLine("                else")
                    .AppendLine("                {")
                    .Append("                    ").AppendLine(jsonBody);
                AppendValues(false, "                    ");
                _ = source.AppendLine("                }");
            }
            else
            {
                if (hasBody && !isBodyCase)
                {
                    _ = source.Append("                ").AppendLine(jsonBody);
                }
                else if (checksRoutedBody && !isBodyCase)
                {
                    _ = source.Append(
                            "                using var body = httpContext.Request.HasJsonContentType() ? await global::Cntryl.Portia.PortiaHttpBinding.ReadJsonBodyAsync(httpContext, false, ct).ConfigureAwait(false) : global::System.Text.Json.JsonDocument.Parse(\"{}\");")
                        .AppendLine();
                }

                AppendValues(false, "                ");
            }


            void AppendValues(bool form, string indent)
            {
                foreach (var (parameter, i) in call.Parameters.Select((p, i) => (p, i)))
                {
                    if (parameter.Source == ParameterSource.Page)
                    {
                        _ = source.Append(indent).Append("value").Append(i)
                            .AppendLine(" = global::Cntryl.Portia.PortiaHttpBinding.ReadPageQuery(httpContext);");
                        continue;
                    }

                    var name = parameter.JsonName is not null
                        ? Literal(parameter.JsonName)
                        : $"(jsonOptions.PropertyNamingPolicy?.ConvertName({Literal(parameter.Name)}) ?? {Literal(parameter.Name)})";
                    var pad = indent;
                    // A scalar member outside the route can be redirected to the query string or a header.
                    var redirectable = Redirectable(parameter);

                    if (redirectable)
                    {
                        _ = source.Append(indent).Append("var header").Append(i).Append(" = memberSources.Header(")
                            .Append(i).AppendLine(");");
                    }

                    var bodyRead = parameter.Source == ParameterSource.Body && !form;
                    // Binding cascades route, body, then query: a scalar member the body omits is
                    // looked up in the query string before its default or missing rule applies.
                    var cascade = bodyRead && parameter.FormBindable && !parameter.JsonOnly;

                    if (bodyRead)
                    {
                        if (cascade)
                        {
                            _ = source.Append(pad).Append($"if (header{i} is null && !memberSources.Query({i})");

                            if (!isBodyCase)
                            {
                                _ = source.Append(" && global::Cntryl.Portia.PortiaHttpBinding.HasBodyMember<")
                                    .Append(call.RequestTypeFullName).Append(", ").Append(parameter.Type)
                                    .Append(">(").Append(bodyElement).Append(", jsonOptions, ").Append(i).Append(", ")
                                    .Append(Literal(parameter.Name)).Append(", ").Append(name).Append(')');
                            }

                            _ = source.AppendLine(")").Append(pad).AppendLine("{");
                        }

                        _ = source.Append(cascade ? pad + "    " : pad).Append("value").Append(i)
                            .Append(" = global::Cntryl.Portia.PortiaHttpBinding.ReadBody<")
                            .Append(call.RequestTypeFullName).Append(", ").Append(parameter.Type)
                            .Append(">(").Append(bodyElement).Append(", jsonOptions, ").Append(i).Append(", ")
                            .Append(Literal(parameter.Name))
                            .Append(", ").Append(name)
                            .Append(parameter.Nullable ? ", true" : ", false")
                            .Append(parameter.Default is not null ? ", true, " : ", false, ")
                            .Append(parameter.Default ?? "default!").AppendLine(");");

                        if (!cascade)
                            continue;

                        _ = source.Append(pad).AppendLine("}").Append(pad).AppendLine("else").Append(pad)
                            .AppendLine("{");
                        pad += "    ";
                    }


                    var raw = parameter.Source switch
                    {
                        ParameterSource.Route =>
                            $"(httpContext.Request.RouteValues.TryGetValue({Literal(parameter.RouteToken!)}, out var route{i}) && route{i} is not null " +
                            $"? route{i} as string ?? global::System.Convert.ToString(route{i}, global::System.Globalization.CultureInfo.InvariantCulture) : null)",
                        // An empty form field is how a browser submits a blank non-text input.
                        ParameterSource.Body when form && IsBoolean(parameter.UnderlyingType) =>
                            $"memberSources.Query({i}) ? global::Cntryl.Portia.PortiaHttpBinding.ReadQuery(httpContext, {name}) : " +
                            $"(global::Cntryl.Portia.PortiaHttpBinding.ReadFormBoolean(form, {name}) ?? global::Cntryl.Portia.PortiaHttpBinding.ReadQuery(httpContext, {name}))",
                        ParameterSource.Body when form =>
                            $"memberSources.Query({i}) ? global::Cntryl.Portia.PortiaHttpBinding.ReadQuery(httpContext, {name}) : " +
                            $"(global::Cntryl.Portia.PortiaHttpBinding.ReadForm(form, {name}, {(IsString(parameter.UnderlyingType) ? "false" : "true")}) ?? global::Cntryl.Portia.PortiaHttpBinding.ReadQuery(httpContext, {name}))",
                        _ => $"global::Cntryl.Portia.PortiaHttpBinding.ReadQuery(httpContext, {name})"
                    };

                    if (redirectable)
                    {
                        // A redirected member has one source: its value anywhere else is refused rather
                        // than silently ignored.
                        if (parameter.Source == ParameterSource.Body)
                        {
                            var inBody = form
                                ? $"global::Cntryl.Portia.PortiaHttpBinding.ReadForm(form, {name}, false) is not null"
                                : $"global::Cntryl.Portia.PortiaHttpBinding.HasBodyProperty<{call.RequestTypeFullName}, {parameter.Type}>({bodyElement}, jsonOptions, {i}, {Literal(parameter.Name)}, {name})";
                            _ = source.Append(pad).Append("if ((header").Append(i)
                                .Append(" is not null || memberSources.Query(").Append(i).Append(")) && ")
                                .Append(inBody).AppendLine(")")
                                .Append(pad).AppendLine(
                                    "    throw new global::Microsoft.AspNetCore.Http.BadHttpRequestException(\"A value bound from the query string or a header cannot also appear in the request body.\");");
                        }

                        _ = source.Append(pad).Append("if (header").Append(i)
                            .Append(" is not null && global::Cntryl.Portia.PortiaHttpBinding.ReadQuery(httpContext, ")
                            .Append(name).AppendLine(") is not null)")
                            .Append(pad).AppendLine(
                                "    throw new global::Microsoft.AspNetCore.Http.BadHttpRequestException(\"A value bound from a header cannot also appear in the query string.\");");
                        raw = $"header{i} is not null ? global::Cntryl.Portia.PortiaHttpBinding.ReadHeader(httpContext, header{i}) : " +
                              raw;
                    }

                    // Browsers omit an unchecked checkbox, so an absent required form Boolean is false.
                    var formBoolean = form && parameter.Source == ParameterSource.Body &&
                                      IsBoolean(parameter.UnderlyingType);
                    _ = source.Append(pad).Append("var raw").Append(i).Append(" = ").Append(raw).AppendLine(";")
                        .Append(pad).Append("if (raw").Append(i).AppendLine(" is null)")
                        .Append(pad).AppendLine("{");
                    const string missing =
                        "throw new global::Microsoft.AspNetCore.Http.BadHttpRequestException(\"Missing required value.\");";
                    _ = parameter.Default is not null || parameter.Nullable
                        ? source.Append(pad).Append("    value").Append(i).Append(" = ")
                            .Append(parameter.Default ?? "default").AppendLine(";")
                        : formBoolean
                            ? source.Append(pad).Append("    if (header").Append(i)
                                .Append(" is not null || memberSources.Query(").Append(i).Append(")) ")
                                .AppendLine(missing)
                                .Append(pad).Append("    value").Append(i).AppendLine(" = false;")
                            : source.Append(pad).Append("    ").AppendLine(missing);
                    _ = source.Append(pad).AppendLine("}").Append(pad).AppendLine("else")
                        .Append(pad).AppendLine("{");

                    if (IsString(parameter.UnderlyingType))
                    {
                        _ = source.Append(pad).Append("    value").Append(i).Append(" = raw").Append(i).AppendLine(";");
                    }
                    else
                    {
                        // A checkbox's "on" is a form convention: a header means the same thing whatever
                        // the body's content type, so a header-supplied Boolean parses as a plain scalar.
                        var headerBoolean = IsBoolean(parameter.UnderlyingType) && form && redirectable;

                        if (headerBoolean)
                            _ = source.Append(pad).Append("    bool parsed").Append(i).AppendLine(";");

                        var parse = parameter.IsEnum
                            ? $"global::System.Enum.TryParse<{parameter.UnderlyingType}>(raw{i}, true, out var parsed{i})"
                            : headerBoolean
                                ? $"(header{i} is not null ? bool.TryParse(raw{i}, out parsed{i}) : global::Cntryl.Portia.PortiaHttpBinding.TryParseFormBoolean(raw{i}, out parsed{i}))"
                            : IsBoolean(parameter.UnderlyingType) && form
                                ? $"global::Cntryl.Portia.PortiaHttpBinding.TryParseFormBoolean(raw{i}, out var parsed{i})"
                                : $"{parameter.UnderlyingType}.TryParse(raw{i}, " +
                                  (parameter.ParseKind == HttpBindingShape.TextParseKind.FormatProvider
                                      ? "global::System.Globalization.CultureInfo.InvariantCulture, "
                                      : "") + $"out var parsed{i})";
                        _ = source.Append(pad).Append("    if (!").Append(parse).AppendLine(")")
                            .Append(pad).AppendLine(
                                "        throw new global::Microsoft.AspNetCore.Http.BadHttpRequestException(\"Invalid scalar value.\");")
                            .Append(pad).Append("    value").Append(i).Append(" = parsed").Append(i).AppendLine(";");
                    }


                    _ = source.Append(pad).AppendLine("}");

                    if (parameter.Source == ParameterSource.Route && checksRoutedBody && !form)
                    {
                        _ = source.Append(pad).Append("global::Cntryl.Portia.PortiaHttpBinding.ValidateRoutedBody<")
                            .Append(call.RequestTypeFullName).Append(", ").Append(parameter.Type)
                            .Append(">(").Append(bodyElement).Append(", jsonOptions, ").Append(i).Append(", ")
                            .Append(Literal(parameter.Name)).Append(", ").Append(name)
                            .Append(", value").Append(i).AppendLine(");");
                    }

                    if (parameter.Source == ParameterSource.Route && checksRoutedBody && form)
                    {
                        _ = source.Append(pad).Append("var duplicate").Append(i)
                            .Append(" = global::Cntryl.Portia.PortiaHttpBinding.ReadForm(form, ").Append(name)
                            .AppendLine(", false);")
                            .Append(pad).Append("if (duplicate").Append(i).AppendLine(" is not null)")
                            .Append(pad).AppendLine("{");
                        var duplicateValue = "duplicate" + i;

                        if (!IsString(parameter.UnderlyingType))
                        {
                            var parseDuplicate = parameter.IsEnum
                                ? $"global::System.Enum.TryParse<{parameter.UnderlyingType}>(duplicate{i}, true, out var duplicateValue{i})"
                                : IsBoolean(parameter.UnderlyingType)
                                    ? $"global::Cntryl.Portia.PortiaHttpBinding.TryParseFormBoolean(duplicate{i}, out var duplicateValue{i})"
                                    : $"{parameter.UnderlyingType}.TryParse(duplicate{i}, " +
                                      (parameter.ParseKind == HttpBindingShape.TextParseKind.FormatProvider
                                          ? "global::System.Globalization.CultureInfo.InvariantCulture, "
                                          : "") +
                                      $"out var duplicateValue{i})";
                            _ = source.Append(pad).Append("    if (!").Append(parseDuplicate).AppendLine(")")
                                .Append(pad)
                                .AppendLine(
                                    "        throw new global::Microsoft.AspNetCore.Http.BadHttpRequestException(\"Invalid duplicate route value.\");");
                            duplicateValue = "duplicateValue" + i;
                        }


                        _ = source.Append(pad).Append("    if (!global::System.Collections.Generic.EqualityComparer<")
                            .Append(parameter.Type).Append(">.Default.Equals(value").Append(i).Append(", ")
                            .Append(duplicateValue).AppendLine("))")
                            .Append(pad)
                            .AppendLine(
                                "        throw new global::Microsoft.AspNetCore.Http.BadHttpRequestException(\"A body value conflicts with its route value.\");")
                            .Append(pad).AppendLine("}");
                    }

                    if (cascade)
                        _ = source.Append(indent).AppendLine("}");
                }
            }

            _ = source.AppendLine("            }")
                .AppendLine("            catch (global::Cntryl.Portia.HttpPayloadTooLargeException)")
                .AppendLine("            {")
                .AppendLine("                throw;")
                .AppendLine("            }")
                .AppendLine("            catch (global::Cntryl.Portia.HttpUnsupportedMediaTypeException)")
                .AppendLine("            {")
                .AppendLine("                throw;")
                .AppendLine("            }")
                .AppendLine("            catch (global::System.Text.Json.JsonException)")
                .AppendLine("            {").Append("                ").AppendLine(bindingFailure)
                .AppendLine("            }")
                .AppendLine("            catch (global::Microsoft.AspNetCore.Http.BadHttpRequestException)")
                .AppendLine("            {").Append("                ").AppendLine(bindingFailure)
                .AppendLine("            }")
                .Append(call.Configured ? "                request = new " : "            var request = new ")
                .Append(call.RequestTypeFullName).Append('(')
                .Append(string.Join(", ", call.Parameters.Select((_, i) => "value" + i)))
                .AppendLine(");");
        }
        else if (call.Configured)
        {
            _ = source.AppendLine(
                "                throw new global::System.InvalidOperationException(\"This request shape requires OnBind.\");");
        }

        if (call.Configured)
            _ = source.AppendLine("            }");

        if (call.IsCreateOutcome)
        {
            _ = source.AppendLine(
                "            var createdLocation = global::Cntryl.Portia.PortiaHttpBinding.ResolveCreatedLocation(httpContext, request);");
        }

        // The actor is never inferred beyond this point — httpContext.User is where "ambient"
        // stops and an explicit value starts, exactly like every other transport's call site.
        _ = source.AppendLine(
                "            var identityBinding = global::Cntryl.Portia.PortiaHttpBinding.CreateDispatchContext(httpContext).BindRequest(request);")
            .AppendLine("            if (!identityBinding.IsSuccess)")
            .AppendLine(
                "                return global::Cntryl.Portia.Result.Failure(identityBinding.Error).ToHttpResult();")
            .AppendLine("            var context = identityBinding.Value;");

        if (call.Kind == CallKind.Queue)
        {
            // Accepting queued work is as consequential as running the request, so the
            // caller's authorization is settled here rather than at the worker: a 202 is final,
            // and deferring the refusal would turn an unauthorized call into a dead letter that
            // the caller never learns about. For the same reason an anonymous caller is answered
            // synchronously: the worker validates the carried credential again, and such a caller
            // has none to carry. A credential that cannot be carried is refused only after
            // authorization, so the status matches the synchronous path for a caller who lacks
            // permission.
            _ = source
                // A result hook shapes the response to the completed operation, so an endpoint that
                // declares one stays synchronous; honoring a preference is optional (RFC 7240).
                .Append("            if (")
                .Append(call.Configured ? "configuration.ResultHandler is null && " : string.Empty)
                .AppendLine("global::Cntryl.Portia.PortiaHttpBinding.PrefersRespondAsync(httpContext)")
                .AppendLine("                && global::Cntryl.Portia.PortiaHttpBinding.HasCredentials(httpContext))")
                .AppendLine("            {")
                .AppendLine(
                    "                var authorization = await bus.AuthorizeAsync(request, context, ct).ConfigureAwait(false);")
                .AppendLine("                if (!authorization.IsSuccess)")
                .AppendLine("                {")
                .AppendLine("                    return authorization.ToHttpResult();")
                .AppendLine("                }")
                .AppendLine()
                .AppendLine(
                    "                var actorToken = global::Cntryl.Portia.PortiaHttpBinding.ReadPortableBearerCredential(httpContext);")
                .AppendLine(
                    "                await queue.EnqueueAsync(request, new global::Cntryl.Portia.RequestQueueOptions")
                .AppendLine("                {")
                .AppendLine("                    RouteValues = global::Cntryl.Portia.PortiaHttpBinding.ResolveRouteValues(httpContext),")
                .AppendLine("                    ActorToken = actorToken,")
                .AppendLine("                    Metadata = context.Metadata")
                .AppendLine("                }, ct).ConfigureAwait(false);")
                .AppendLine(
                    "                return global::Cntryl.Portia.PortiaHttpBinding.Accepted(httpContext, context.Metadata.RequestId);")
                .AppendLine("            }")
                .AppendLine();
        }

        _ = call.Kind switch
        {
            CallKind.Stream => source
                .Append("            return global::Cntryl.Portia.PortiaStreamResults.Json(bus.DispatchStreamAsync<")
                .Append(call.ResultType).AppendLine(">(request, context, ct));"),
            CallKind.Sse => source
                .Append("            return global::Cntryl.Portia.PortiaStreamResults.Sse(bus.DispatchStreamAsync<")
                .Append(call.ResultType).AppendLine(">(request, context, ct));"),
            CallKind.Send or CallKind.Queue => source
                .Append("            var portiaResult = await bus.DispatchAsync")
                .Append(call.ResultType is null ? string.Empty : $"<{call.ResultType}>")
                .AppendLine("(request, context, ct).ConfigureAwait(false);")
                .Append(call.Configured
                    ? "            if (configuration.ResultHandler is not null)\n            {\n                var replacement = await configuration.ResultHandler(httpContext, portiaResult, ct).ConfigureAwait(false);\n                if (replacement is not null) return replacement;\n            }\n"
                    : string.Empty)
                .Append(call.IsCreateOutcome
                    ? "            if (createdLocation is not null) return portiaResult.ToCreatedHttpResult(jsonOptions, createdLocation, httpContext);\n"
                    : string.Empty)
                .Append("            return portiaResult.ToHttpResult(")
                .Append(call.ResultType is null
                    ? string.Empty
                    : $"(global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<{call.ResultType}>)jsonOptions.GetTypeInfo(typeof({call.ResultRuntimeType}))")
                .AppendLine(");"),
            _ => throw new ArgumentOutOfRangeException(nameof(call))
        };

        _ = source
            .AppendLine("        }")
            .AppendLine("    }")
            .AppendLine();
    }

    static bool IsBoolean(string type) => type is "bool" or "global::System.Boolean";

    static bool IsString(string type) =>
        type is "string" or "string?" or "global::System.String" or "global::System.String?";

    sealed record CallAnalysis(CallModel? Model, HttpBindingDiagnostic? Diagnostic);

    enum HttpBindingDiagnosticKind
    {
        OptionalRoute,
        UnsupportedBinding
    }

    sealed record HttpBindingDiagnostic(
        HttpBindingDiagnosticKind Kind,
        DiagnosticLocation Location,
        string FirstArgument,
        string? SecondArgument = null)
    {
        public Diagnostic ToDiagnostic() => Kind switch
        {
            HttpBindingDiagnosticKind.OptionalRoute =>
                Diagnostic.Create(OptionalRoute, Location.ToLocation(), FirstArgument, SecondArgument),
            HttpBindingDiagnosticKind.UnsupportedBinding =>
                Diagnostic.Create(UnsupportedBinding, Location.ToLocation(), FirstArgument),
            _ => throw new ArgumentOutOfRangeException(nameof(Kind))
        };
    }

    enum ParameterSource
    {
        Route,
        Body,
        Query,
        Page
    }

    enum CallKind
    {
        Send,
        Queue,
        Stream,
        Sse
    }

    sealed record ParameterModel(
        string Name,
        string Type,
        string RuntimeType,
        string UnderlyingType,
        ParameterSource Source,
        string? RouteToken,
        bool Nullable,
        string? Default,
        string? JsonName,
        bool IsEnum,
        HttpBindingShape.TextParseKind ParseKind,
        bool FormBindable,
        bool JsonOnly);

    sealed class CallModel(
        string requestTypeFullName,
        string requestTypeName,
        string? resultType,
        string? resultRuntimeType,
        bool resultIsNullable,
        CallKind kind,
        string verb,
        ParameterModel[] parameters,
        InterceptableLocationModel location,
        DiagnosticLocation diagnosticLocation,
        string containingSymbol,
        string callingType,
        bool excludedFromDescription,
        bool configured,
        bool hasDefaultBinder,
        bool isCreateOutcome,
        string[]? createRequestMembers,
        string? createPayloadTypeFullName,
        string[]? createPayloadMembers,
        bool createPayloadIsNullable,
        string? bodyCasesType)
    {
        public string RequestTypeFullName { get; } = requestTypeFullName;

        public string RequestTypeName { get; } = requestTypeName;

        public string? ResultType { get; } = resultType;

        public string? ResultRuntimeType { get; } = resultRuntimeType;

        public bool ResultIsNullable { get; } = resultIsNullable;

        public string OperationId { get; } = CamelCase(requestTypeName);

        public CallKind Kind { get; } = kind;

        public string Verb { get; } = verb;

        public ParameterModel[] Parameters { get; } = parameters;

        public InterceptableLocationModel Location { get; } = location;

        public DiagnosticLocation DiagnosticLocation { get; } = diagnosticLocation;

        public string ContainingSymbol { get; } = containingSymbol;
        public string CallingType { get; } = callingType;

        public bool ExcludedFromDescription { get; } = excludedFromDescription;
        public bool Configured { get; } = configured;
        public bool HasDefaultBinder { get; } = hasDefaultBinder;
        public bool IsCreateOutcome { get; } = isCreateOutcome;
        public string[]? CreateRequestMembers { get; } = createRequestMembers;
        public string? CreatePayloadTypeFullName { get; } = createPayloadTypeFullName;
        public string[]? CreatePayloadMembers { get; } = createPayloadMembers;
        public bool CreatePayloadIsNullable { get; } = createPayloadIsNullable;
        public string? BodyCasesType { get; } = bodyCasesType;

        public bool HasSameCreateShape(CallModel other) =>
            IsCreateOutcome == other.IsCreateOutcome &&
            CreatePayloadIsNullable == other.CreatePayloadIsNullable &&
            string.Equals(CreatePayloadTypeFullName, other.CreatePayloadTypeFullName, StringComparison.Ordinal) &&
            (CreateRequestMembers is { } members
                ? other.CreateRequestMembers is { } otherMembers && members.SequenceEqual(otherMembers, StringComparer.Ordinal)
                : other.CreateRequestMembers is null) &&
            (CreatePayloadMembers is { } payloadMembers
                ? other.CreatePayloadMembers is { } otherPayloadMembers &&
                  payloadMembers.SequenceEqual(otherPayloadMembers, StringComparer.Ordinal)
                : other.CreatePayloadMembers is null);

        public override bool Equals(object? obj) => obj is CallModel other && Equals(other);

        bool Equals(CallModel other) =>
            string.Equals(RequestTypeFullName, other.RequestTypeFullName, StringComparison.Ordinal)
            && string.Equals(RequestTypeName, other.RequestTypeName, StringComparison.Ordinal)
            && string.Equals(ResultType, other.ResultType, StringComparison.Ordinal)
            && string.Equals(ResultRuntimeType, other.ResultRuntimeType, StringComparison.Ordinal)
            && ResultIsNullable == other.ResultIsNullable
            && Kind == other.Kind
            && string.Equals(Verb, other.Verb, StringComparison.Ordinal)
            && Parameters.SequenceEqual(other.Parameters)
            && Location == other.Location
            && DiagnosticLocation == other.DiagnosticLocation
            && string.Equals(ContainingSymbol, other.ContainingSymbol, StringComparison.Ordinal)
            && CallingType == other.CallingType
            && ExcludedFromDescription == other.ExcludedFromDescription
            && Configured == other.Configured
            && HasDefaultBinder == other.HasDefaultBinder
            && BodyCasesType == other.BodyCasesType
            && HasSameCreateShape(other);

        public override int GetHashCode()
        {
            unchecked
            {
                var hash = StringComparer.Ordinal.GetHashCode(RequestTypeFullName);
                hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(RequestTypeName);
                hash = (hash * 397) ^ (ResultType is null ? 0 : StringComparer.Ordinal.GetHashCode(ResultType));
                hash = (hash * 397) ^ (ResultRuntimeType is null
                    ? 0
                    : StringComparer.Ordinal.GetHashCode(ResultRuntimeType));
                hash = (hash * 397) ^ ResultIsNullable.GetHashCode();
                hash = (hash * 397) ^ (int)Kind;
                hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(Verb);

                foreach (var parameter in Parameters)
                    hash = (hash * 397) ^ parameter.GetHashCode();

                hash = (hash * 397) ^ IsCreateOutcome.GetHashCode();
                hash = (hash * 397) ^ CreatePayloadIsNullable.GetHashCode();
                hash = (hash * 397) ^ (CreatePayloadTypeFullName is null
                    ? 0
                    : StringComparer.Ordinal.GetHashCode(CreatePayloadTypeFullName));

                foreach (var member in CreateRequestMembers ?? [])
                    hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(member);


                foreach (var member in CreatePayloadMembers ?? [])
                    hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(member);

                hash = (hash * 397) ^ Location.GetHashCode();
                hash = (hash * 397) ^ DiagnosticLocation.GetHashCode();
                hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(ContainingSymbol);
                hash = (hash * 397) ^ ExcludedFromDescription.GetHashCode();
                hash = (hash * 397) ^ Configured.GetHashCode();
                hash = (hash * 397) ^ (BodyCasesType is null ? 0 : StringComparer.Ordinal.GetHashCode(BodyCasesType));
                return (hash * 397) ^ HasDefaultBinder.GetHashCode();
            }
        }
    }

    sealed class BindingComparer : IEqualityComparer<CallModel>
    {
        public static readonly BindingComparer Instance = new();

        public bool Equals(CallModel? left, CallModel? right) => ReferenceEquals(left, right)
                                                                 || left is not null && right is not null
                                                                 && left.BodyCasesType == right.BodyCasesType
                                                                 && left.RequestTypeFullName ==
                                                                 right.RequestTypeFullName
                                                                 && left.RequestTypeName == right.RequestTypeName
                                                                 && left.ResultType == right.ResultType &&
                                                                 left.ResultRuntimeType == right.ResultRuntimeType
                                                                 && left.ResultIsNullable == right.ResultIsNullable &&
                                                                 left.Kind == right.Kind
                                                                 && left.Verb == right.Verb &&
                                                                 left.Configured == right.Configured
                                                                 && left.HasDefaultBinder == right.HasDefaultBinder &&
                                                                 left.HasSameCreateShape(right) &&
                                                                 left.Parameters.SequenceEqual(right.Parameters);

        public int GetHashCode(CallModel model) => StringComparer.Ordinal.GetHashCode(model.RequestTypeFullName);
    }

    sealed class BindingArrayComparer : IEqualityComparer<ImmutableArray<CallModel>>
    {
        public static readonly BindingArrayComparer Instance = new();

        public bool Equals(ImmutableArray<CallModel> left, ImmutableArray<CallModel> right) =>
            left.Length == right.Length && left.SequenceEqual(right, BindingComparer.Instance);

        public int GetHashCode(ImmutableArray<CallModel> value) => value.Length;
    }

    sealed class StringTupleComparer : IEqualityComparer<(string RequestTypeFullName, string ContainingSymbol)>
    {
        public static StringTupleComparer Instance { get; } = new();

        public bool Equals(
            (string RequestTypeFullName, string ContainingSymbol) x,
            (string RequestTypeFullName, string ContainingSymbol) y
        ) =>
            StringComparer.Ordinal.Equals(x.RequestTypeFullName, y.RequestTypeFullName)
            && StringComparer.Ordinal.Equals(x.ContainingSymbol, y.ContainingSymbol);

        public int GetHashCode((string RequestTypeFullName, string ContainingSymbol) obj)
        {
            unchecked
            {
                return (StringComparer.Ordinal.GetHashCode(obj.RequestTypeFullName) * 397)
                       ^ StringComparer.Ordinal.GetHashCode(obj.ContainingSymbol);
            }
        }
    }
}
