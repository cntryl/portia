using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cntryl.Portia;

/// <summary>
///     Discovers every concrete <c>DomainEvent</c> type in the compilation and emits
///     <c>DomainEventTypeCatalog.AddPortiaGeneratedDomainEvents()</c>, registering each one under its
///     logical name and schema version (see <c>DiscriminatorAttribute</c>) — no per-type
///     <c>.Register&lt;T&gt;()</c> call to remember, matching the zero-boilerplate discovery already
///     used for reactors, projectors, and request transports.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class DomainEventCatalogGenerator : IIncrementalGenerator
{
    const string DomainEventMetadataName = "Cntryl.Portia.DomainEvent";
    const string DiscriminatorAttributeMetadataName = "Cntryl.Portia.DiscriminatorAttribute";
    const string JsonDomainEventUpcasterMetadataName = "Cntryl.Portia.IJsonDomainEventUpcaster";
    const string CatalogMethodName = "AddPortiaGeneratedDomainEvents";

    static readonly DiagnosticDescriptor UnknownUpcasterEventName = new(
        "PORTIA012",
        "Upcaster references an unknown event name",
        "'{0}'.EventName returns '{1}', which does not match the logical name of any DomainEvent type in the compilation",
        "Portia",
        DiagnosticSeverity.Warning,
        true);

    static readonly DiagnosticDescriptor DuplicateDiscriminator = new("PORTIA023",
        "Duplicate domain-event discriminator",
        "Domain-event CLR types '{0}' and '{1}' both declare discriminator '{2}' version {3}", "Portia",
        DiagnosticSeverity.Error, true);

    static readonly DiagnosticDescriptor InvalidDiscriminator = new("PORTIA021",
        "Missing or invalid domain-event discriminator",
        "Domain event '{0}' must declare [Discriminator(\"name\", version)] with a non-empty name and positive version",
        "Portia", DiagnosticSeverity.Error, true);

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var catalogCalls = context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => IsCatalogCallSyntax(node),
                static (syntaxContext, ct) => GetCatalogCall(syntaxContext, ct))
            .Where(static call => call is not null)
            .Select(static (call, _) => call!)
            .Collect()
            .WithTrackingName("PortiaEventCatalogCalls");
        context.RegisterSourceOutput(catalogCalls, static (output, calls) =>
        {
            foreach (var call in calls.Where(call => call.Location is null))
            {
                output.ReportDiagnostic(Diagnostic.Create(
                    RegistrationCallInterceptorGenerator.UnsupportedRegistrationCallSite,
                    call.DiagnosticLocation.ToLocation(), CatalogMethodName));
            }
        });
        var events = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node, _) => SyntaxFilters.HasBaseList(node),
                static (syntaxContext, _) => GetEventModel(syntaxContext))
            .Where(static model => model is not null)
            .Select(static (model, _) => model!);
        var eventModels = events.Collect();
        var referencedEventModels = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node, _) => node is CompilationUnitSyntax,
                static (syntaxContext, ct) => GetReferencedEventModels(syntaxContext, ct))
            .SelectMany(static (models, _) => models)
            .Collect();
        var eventRegistrations = events
            .Select(static (model, _) => new EventRegistration(model.TypeName, model.Name, model.Version))
            .Collect()
            .WithTrackingName("DomainEventCatalogRegistrations");
        var invalidDiscriminators = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node, _) => SyntaxFilters.HasBaseList(node),
                static (syntaxContext, _) => GetInvalidEventDiscriminator(syntaxContext))
            .Where(static model => model is not null)
            .Select(static (model, _) => model!)
            .Collect();
        context.RegisterSourceOutput(invalidDiscriminators, static (sourceContext, invalid) =>
        {
            foreach (var model in invalid)
            {
                sourceContext.ReportDiagnostic(Diagnostic.Create(InvalidDiscriminator, model.Location.ToLocation(),
                    model.TypeName));
            }
        });

        var upcasters = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node, _) => node is ClassDeclarationSyntax { BaseList: not null },
                static (syntaxContext, _) => GetUpcasterEventName(syntaxContext))
            .Where(static upcaster => upcaster is not null)
            .Select(static (upcaster, _) => upcaster!)
            .Collect();

        var declaredNames = eventModels.Combine(referencedEventModels)
            .Select(static (input, _) => input.Left.AddRange(input.Right));
        context.RegisterSourceOutput(declaredNames.WithTrackingName("PortiaEventDiscriminatorDiagnostics"),
            static (output, models) => ReportDuplicateDiscriminators(output, models));

        // Only unmatched upcasters need to ask referenced assemblies about unmentioned events.
        var unmatched = upcasters.Combine(declaredNames)
            .Select(static (input, _) => UnmatchedUpcasters(input.Left, input.Right));
        context.RegisterSourceOutput(unmatched.Combine(context.CompilationProvider),
            static (output, input) => ReportUnknownUpcasters(output, input.Left, input.Right));
        var assemblyIdentity = context.CompilationProvider.Select(static (compilation, _) =>
            compilation.Assembly.Identity.ToString());
        var files = eventRegistrations.Combine(assemblyIdentity).Combine(catalogCalls).SelectMany(static (input, ct) =>
                GeneratedSource.Capture(
                    output => GenerateCatalog(output, input.Left.Left, input.Left.Right, input.Right), ct))
            .WithTrackingName("PortiaEventCatalogGeneratedFiles");
        context.RegisterSourceOutput(files,
            static (output, file) => GeneratedSource.Add(output, file.HintName, file.Source));
    }

    static bool IsCatalogCallSyntax(SyntaxNode node) => node switch
    {
        InvocationExpressionSyntax
        {
            Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: CatalogMethodName }
        }
            or InvocationExpressionSyntax
        {
            Expression: MemberBindingExpressionSyntax { Name.Identifier.ValueText: CatalogMethodName }
        }
            or MemberAccessExpressionSyntax
        {
            Name.Identifier.ValueText: CatalogMethodName, Parent: not InvocationExpressionSyntax
        } => true,
        _ => false
    };

    static CatalogCall? GetCatalogCall(GeneratorSyntaxContext context, CancellationToken ct)
    {
        if (context.SemanticModel.GetSymbolInfo(context.Node, ct).Symbol is not IMethodSymbol method
            || method.IsStatic || method.Parameters.Length != 0
            || !SymbolNames.Is(method.ContainingType, "Cntryl.Portia.DomainEventTypeCatalog"))
        {
            return null;
        }

        var location = context.Node is InvocationExpressionSyntax invocation
            ? context.SemanticModel.GetInterceptableLocation(invocation, ct)
            : null;
        return new CatalogCall(location is null ? null : InterceptableLocationModel.From(location),
            DiagnosticLocation.From(context.Node.GetLocation()));
    }

    static SortedSet<string> ReferencedAssemblyEventNames(Compilation compilation, CancellationToken ct)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols)
        {
            // Only assemblies built against Portia can declare domain events.
            if (!assembly.Modules.Any(module => module.ReferencedAssemblySymbols.Any(reference =>
                    reference.Name == "Portia.Abstractions")))
            {
                continue;
            }

            var pending = new Stack<INamespaceOrTypeSymbol>();
            pending.Push(assembly.GlobalNamespace);

            while (pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested();

                foreach (var member in pending.Pop().GetMembers())
                {
                    if (member is INamespaceSymbol space)
                    {
                        pending.Push(space);
                    }
                    else if (member is INamedTypeSymbol type)
                    {
                        pending.Push(type);

                        if (type.DeclaredAccessibility == Accessibility.Public && !type.IsAbstract
                                                                               && InheritsFrom(type,
                                                                                   DomainEventMetadataName)
                                                                               && GetSchemaIdentity(type).Name is
                                                                               { } name)
                        {
                            _ = names.Add(name);
                        }
                    }
                }
            }
        }


        return names;
    }

    static ImmutableArray<UpcasterModel> UnmatchedUpcasters(
        ImmutableArray<UpcasterModel> upcasters,
        ImmutableArray<EventModel> events
    )
    {
        if (upcasters.IsEmpty)
            return [];

        var names = new HashSet<string>(events.Select(model => model.Name), StringComparer.Ordinal);
        return [.. upcasters.Where(upcaster => !names.Contains(upcaster.EventName))];
    }

    static void ReportUnknownUpcasters(
        SourceProductionContext context,
        ImmutableArray<UpcasterModel> upcasters,
        Compilation compilation
    )
    {
        if (upcasters.IsEmpty)
            return;

        var referenced = ReferencedAssemblyEventNames(compilation, context.CancellationToken);

        foreach (var upcaster in upcasters)
        {
            if (!referenced.Contains(upcaster.EventName))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    UnknownUpcasterEventName, upcaster.Location.ToLocation(), upcaster.TypeName, upcaster.EventName));
            }
        }
    }

    static void ReportDuplicateDiscriminators(SourceProductionContext context, ImmutableArray<EventModel> events)
    {
        foreach (var group in events.GroupBy(ev => (ev.Name, ev.Version))
                     .Where(group => group.Select(ev => ev.TypeName).Distinct().Count() > 1))
        {
            var declarations = group.GroupBy(ev => ev.TypeName).Select(types => types.First()).ToArray();
            var original = declarations[0];

            foreach (var duplicate in declarations.Skip(1))
            {
                context.ReportDiagnostic(Diagnostic.Create(DuplicateDiscriminator, duplicate.Location.ToLocation(),
                    original.TypeName, duplicate.TypeName, group.Key.Name, group.Key.Version));
            }
        }
    }

    static void GenerateCatalog(
        GeneratedOutput context,
        ImmutableArray<EventRegistration> events,
        string assemblyIdentity,
        ImmutableArray<CatalogCall> calls
    )
    {
        var locations = calls.Where(call => call.Location is not null).Select(call => call.Location!.Value).ToArray();

        if (events.IsDefaultOrEmpty && locations.Length == 0)
            return;


        var helperType = "PortiaEventCatalogHelpers_" + GeneratedSource.Identity(assemblyIdentity);
        var builder = new StringBuilder();
        _ = builder.AppendLine("// <auto-generated />");
        _ = builder.AppendLine("namespace Cntryl.Portia.Generated;");
        _ = builder.AppendLine();
        _ = builder.Append("internal static partial class ").AppendLine(helperType);
        _ = builder.AppendLine("{");
        _ = builder.AppendLine(
            "    public static global::Cntryl.Portia.DomainEventTypeCatalog AddPortiaGeneratedDomainEvents(global::Cntryl.Portia.DomainEventTypeCatalog catalog)");
        _ = builder.AppendLine("    {");
        _ = builder.AppendLine("        global::System.ArgumentNullException.ThrowIfNull(catalog);");

        var statements = events.Distinct().Select(ev =>
            "catalog.Register<global::" + ev.TypeName + ">(" + ev.Version + ", "
            + RequestTransportDiscovery.FormatStringLiteral(ev.Name) + ");").ToArray();
        var rootMethod = GeneratedSource.StatementTree(context, "Cntryl.Portia.Generated",
            helperType, "RegisterEvents", "global::Cntryl.Portia.DomainEventTypeCatalog",
            "catalog", statements, "PortiaEventCatalog", internalMethods: true);
        builder.Append("        ").Append(helperType).Append('.').Append(rootMethod).AppendLine("(catalog);");

        _ = builder.AppendLine("        return catalog;");
        _ = builder.AppendLine("    }");
        _ = builder.AppendLine("}");

        GeneratedSource.Add(context, "DomainEventTypeCatalogGeneratedExtensions.g.cs", builder.ToString());

        if (locations.Length == 0)
            return;

        builder = InterceptsLocationPolyfill.AppendTo(new StringBuilder("// <auto-generated />\n"), true)
            .AppendLine("namespace Cntryl.Portia.Generated")
            .AppendLine("{")
            .AppendLine("    file static class PortiaEventCatalogInterceptors")
            .AppendLine("    {");

        foreach (var location in locations)
        {
            builder.Append("        [global::System.Runtime.CompilerServices.InterceptsLocation(")
                .Append(location.Version).Append(", ")
                .Append(RequestTransportDiscovery.FormatStringLiteral(location.Data)).AppendLine(")]");
        }

        builder.AppendLine(
                "        public static global::Cntryl.Portia.DomainEventTypeCatalog Register(this global::Cntryl.Portia.DomainEventTypeCatalog catalog)")
            .Append("            => ").Append(helperType).AppendLine(".AddPortiaGeneratedDomainEvents(catalog);")
            .AppendLine("    }").AppendLine("}");
        GeneratedSource.Add(context, "PortiaEventCatalogInterceptors.g.cs", builder.ToString());
    }

    static EventModel? GetEventModel(GeneratorSyntaxContext context)
    {
        var declaration = (TypeDeclarationSyntax)context.Node;

        if (context.SemanticModel.GetDeclaredSymbol(declaration) is not INamedTypeSymbol symbol
            || symbol.IsAbstract
            || !IsCatalogable(symbol)
            || !InheritsFrom(symbol, DomainEventMetadataName))
        {
            return null;
        }

        var (name, version) = GetSchemaIdentity(symbol);
        return name is null
            ? null
            : new EventModel(GetTypeName(symbol), name, version,
                DiagnosticLocation.From(declaration.Identifier.GetLocation()));
    }

    static ImmutableArray<EventModel> GetReferencedEventModels(GeneratorSyntaxContext context, CancellationToken ct)
    {
        var models = ImmutableArray.CreateBuilder<EventModel>();
        var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);

        foreach (var (symbol, syntax) in ReferencedEventNames.ExternalTypes(context, ct))
        {
            if (!seen.Add(symbol) || !IsCatalogable(symbol) || !InheritsFrom(symbol, DomainEventMetadataName))
                continue;

            var (name, version) = GetSchemaIdentity(symbol);

            if (name is not null)
            {
                models.Add(new EventModel(GetTypeName(symbol), name, version,
                    DiagnosticLocation.From(syntax.GetLocation())));
            }
        }

        return models.ToImmutable();
    }

    // Roslyn annotates the type inferred for `var` independently from the same type as written in
    // an object creation. Nullable reference annotations do not identify different CLR event types,
    // so normalize the top-level annotation before de-duplicating discriminator declarations.
    static string GetTypeName(INamedTypeSymbol symbol) =>
        symbol.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString();

    static InvalidEventDiscriminator? GetInvalidEventDiscriminator(GeneratorSyntaxContext context)
    {
        var declaration = (TypeDeclarationSyntax)context.Node;

        if (context.SemanticModel.GetDeclaredSymbol(declaration) is not INamedTypeSymbol symbol
            || symbol.IsAbstract
            || !IsCatalogable(symbol)
            || !InheritsFrom(symbol, DomainEventMetadataName))
        {
            return null;
        }


        var (name, version) = GetSchemaIdentity(symbol);
        return !string.IsNullOrWhiteSpace(name) && version > 0
            ? null
            : new InvalidEventDiscriminator(symbol.ToDisplayString(),
                DiagnosticLocation.From(declaration.Identifier.GetLocation()));
    }

    static UpcasterModel? GetUpcasterEventName(GeneratorSyntaxContext context)
    {
        var declaration = (ClassDeclarationSyntax)context.Node;

        if (context.SemanticModel.GetDeclaredSymbol(declaration) is not INamedTypeSymbol symbol
            || symbol.IsAbstract
            || !ImplementsInterface(symbol, JsonDomainEventUpcasterMetadataName))
        {
            return null;
        }

        var eventNameProperty = symbol.GetMembers("EventName").OfType<IPropertySymbol>().FirstOrDefault();

        return eventNameProperty?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not
                   PropertyDeclarationSyntax propertySyntax
               || propertySyntax.ExpressionBody?.Expression is not LiteralExpressionSyntax literal
               // The property may live in another part of a partial upcaster, outside this model's tree.
               || literal.Token.Value is not string eventName
            ? null
            : new UpcasterModel(symbol.ToDisplayString(), eventName,
                DiagnosticLocation.From(declaration.Identifier.GetLocation()));
    }

    static (string? Name, int Version) GetSchemaIdentity(INamedTypeSymbol symbol)
    {
        var attribute = symbol.GetAttributes()
            .FirstOrDefault(a =>
                a.AttributeClass is { } attributeType &&
                SymbolNames.Is(attributeType, DiscriminatorAttributeMetadataName));

        if (attribute is null || attribute.ConstructorArguments.Length != 2)
            return (null, 0);

        var name = attribute.ConstructorArguments[0].Value as string;
        var version = attribute.ConstructorArguments[1].Value as int? ?? 0;
        return (name, version);
    }

    static bool InheritsFrom(INamedTypeSymbol symbol, string baseTypeMetadataName)
    {
        for (var type = symbol.BaseType; type is not null; type = type.BaseType)
        {
            if (SymbolNames.Is(type, baseTypeMetadataName))
                return true;
        }

        return false;
    }

    static bool ImplementsInterface(INamedTypeSymbol symbol, string interfaceMetadataName) =>
        symbol.AllInterfaces.Any(i => SymbolNames.Is(i, interfaceMetadataName));

    // A type the generated catalog can name as a closed generic argument. An open generic event
    // cannot be one — Register<T> needs a closed type, and one [Discriminator] cannot identify a
    // schema shared by every closed form — so emitting it would produce source that does not
    // compile rather than a registration.
    static bool IsCatalogable(INamedTypeSymbol symbol) =>
        !symbol.IsGenericType && GeneratedTypeShape.InaccessibleReason(symbol) is null;

    sealed record EventModel(string TypeName, string Name, int Version, DiagnosticLocation Location);

    sealed record EventRegistration(string TypeName, string Name, int Version);

    sealed record CatalogCall(InterceptableLocationModel? Location, DiagnosticLocation DiagnosticLocation);

    sealed record UpcasterModel(string TypeName, string EventName, DiagnosticLocation Location);

    sealed record InvalidEventDiscriminator(string TypeName, DiagnosticLocation Location);
}
