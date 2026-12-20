using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Cntryl.Portia;

/// <summary>Checks application project and feature composition boundaries.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ApplicationLayoutBoundaryAnalyzer : DiagnosticAnalyzer
{
    static readonly DiagnosticDescriptor Dependency = new("PORTIA206",
        "Application dependency crosses its project boundary",
        "Project '{0}' references '{1}'; Common owns contracts, Core depends on Common, Core layers, application *.Abstractions projects, and Portia APIs, Adapters reference provider packages behind Core's ports and never a Host, Shared, or another Adapter, and Host, Shared, Api, Worker, and Mcp compose Adapters and configure concrete infrastructure",
        "PortiaStructure", DiagnosticSeverity.Warning, true, customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    static readonly DiagnosticDescriptor Registration = new("PORTIA207",
        "Component registration is outside its feature registration file",
        "Register {1} feature component(s) in Core at Features/{0}/{0}PortiaExtensions.cs", "PortiaStructure",
        DiagnosticSeverity.Warning, true,
        customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    static readonly DiagnosticDescriptor CommandStub = new("PORTIA211", "Command handler is a stub",
        "Command handler '{0}' only throws NotImplementedException; implement the business operation or remove its surface",
        "PortiaStructure", DiagnosticSeverity.Warning, true);

    static readonly DiagnosticDescriptor LayerHosting = new("PORTIA215",
        "Host does not compose a referenced Core layer",
        "Host '{0}' references Core layer '{1}' but never calls {2}; compose the layer or remove the reference",
        "PortiaStructure", DiagnosticSeverity.Warning, true, customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    static readonly DiagnosticDescriptor SplitFeature = new("PORTIA216", "Feature is split across Core projects",
        "Feature '{0}' is also declared by '{1}'; keep each feature in one Core project",
        "PortiaStructure", DiagnosticSeverity.Warning, true, customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    static readonly DiagnosticDescriptor AdapterComposition = new("PORTIA217",
        "Application composition is owned by the host",
        "Move {0} to shared Host setup. Adapter extensions register their concrete providers and repositories.",
        "PortiaStructure", DiagnosticSeverity.Warning, true);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        [Dependency, Registration, CommandStub, LayerHosting, SplitFeature, AdapterComposition];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (ApplicationProject.From(start.Options.AnalyzerConfigOptionsProvider) is not { IsTest: false } project)
                return;

            var registrations = new ConcurrentBag<(Location Location, string Feature)>();
            var host = project.Role is "Api" or "Worker" or "Mcp" or "Host";
            var calledTypes = host ? new ConcurrentDictionary<(string Assembly, string Type), byte>() : null;
            start.RegisterCompilationEndAction(end =>
            {
                AnalyzeDependencies(end, project);
                ReportRegistrations(end, registrations);

                if (calledTypes is not null)
                    ReportLayerHosting(end, project, calledTypes);

                if (project.Role == "Core")
                    ReportSplitFeatures(end, project);

            });
            start.RegisterOperationAction(operation =>
                    AnalyzeInvocation(operation, project, registrations),
                OperationKind.Invocation);
            start.RegisterSyntaxNodeAction(AnalyzeStub, SyntaxKind.MethodDeclaration);

            if (project.Role == "Adapter")
            {
                var applicationName = ApplicationName(start.Compilation, project);
                start.RegisterOperationAction(operation => AnalyzeAdapterComposition(operation, project, applicationName),
                    OperationKind.Invocation, OperationKind.ObjectCreation);
            }

            if (calledTypes is not null)
            {
                // A method group composes a layer as surely as a call. Only a static *HostingExtensions class can
                // be a layer's, so other calls are never formatted.
                start.RegisterOperationAction(operation =>
                {
                    var target = operation.Operation switch
                    {
                        IInvocationOperation invocation => invocation.TargetMethod,
                        IMethodReferenceOperation reference => reference.Method,
                        _ => null
                    };
                    var type = (target?.ReducedFrom ?? target)?.ContainingType;

                    if (type is { IsStatic: true, ContainingAssembly: { } assembly }
                        && type.Name.EndsWith("HostingExtensions", StringComparison.Ordinal))
                    {
                        calledTypes.TryAdd((assembly.Name, CoreLayers.MetadataName(type)), 0);
                    }

                    if (target is { ContainingAssembly: not null } method)
                    {
                        foreach (var layer in CoreLayers.LayersComposedBy(method))
                            calledTypes.TryAdd(layer, 0);
                    }
                }, OperationKind.Invocation, OperationKind.MethodReference);
            }

        });
    }

    static void AnalyzeDependencies(CompilationAnalysisContext context, ApplicationProject project)
    {
        if (project.Role is not ("Common" or "Core" or "Adapter" or "Api" or "Worker" or "Mcp" or "Host" or "Shared"))
            return;

        var references = context.Compilation.ReferencedAssemblyNames;
        var applicationName = ApplicationName(context.Compilation, project);
        var siblingRoles = project.Role switch
        {
            "Api" => new[] { "Worker", "Mcp" },
            "Worker" => new[] { "Api", "Mcp" },
            "Mcp" => new[] { "Api", "Worker" },
            "Shared" => new[] { "Api", "Worker", "Mcp" },
            "Adapter" => new[] { "Api", "Worker", "Mcp", "Host", "Shared" },
            _ => []
        };

        foreach (var reference in references)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var name = reference.Name;
            var applicationDependency = project.Role is "Common" or "Core"
                                        && name.StartsWith(applicationName + ".", StringComparison.Ordinal)
                                        && !(name.EndsWith(".Abstractions", StringComparison.Ordinal)
                                             || project.Role == "Core" && (name == applicationName + ".Common"
                                                                           || IsCoreLayer(name, applicationName)));
            var frameworkName = name.StartsWith("Cntryl.Portia.", StringComparison.Ordinal) ? name.Substring(7) : name;
            var commonBehavior =
                project.Role == "Common" && frameworkName.StartsWith("Portia.", StringComparison.Ordinal)
                                         && frameworkName is not ("Portia.Abstractions" or "Portia.Storage.Abstractions"
                                             or "Portia.Communications.Abstractions" or "Portia.DataProtection.Abstractions"
                                             or "Portia.Secrets.Abstractions");
            var infrastructure = project.Role is "Common" or "Core"
                                 && (frameworkName is "Portia.Fitz" or "Portia.AspNetCore" or "Portia.Mcp.AspNetCore"
                                     or "Portia.Operations.AspNetCore" or "Portia.Storage.Aws" or "Portia.Storage.Azure"
                                     or "Portia.Storage.Gcp"
                                     or "Portia.Communications.Aws" or "Portia.Communications.Azure"
                                     or "Portia.Communications.Twilio" or "Portia.DataProtection"
                                     or "Portia.DataProtection.Aws" or "Portia.Secrets.Aws" or "Portia.Cassie"
                                     or "Portia.Mcp" or "Portia.Jwt" or "Portia.OpenTelemetry"
                                 || frameworkName.StartsWith("Portia.Testing", StringComparison.Ordinal)
                                 || name is "Cntryl.Fitz.Core" or "Cntryl.Fitz.Extensions" or "Cntryl.Cassie"
                                 || name.StartsWith("Cntryl.Cassie.", StringComparison.Ordinal));
            var siblingHost = siblingRoles.Any(role => ApplicationProject.NameWithoutRole(name, role) == applicationName)
                              || project.Role == "Adapter" && ApplicationProject.AdapterApplication(name) == applicationName;

            if (applicationDependency || commonBehavior || infrastructure || siblingHost)
                context.ReportDiagnostic(Diagnostic.Create(Dependency, Location.None, project.Name, name));
        }
    }

    // A host composes each Core layer through the layer's {Layer}HostingExtensions. A reference it never calls
    // into leaves that layer's features unregistered, which only a running host would otherwise show.
    static void ReportLayerHosting(
        CompilationAnalysisContext context,
        ApplicationProject project,
        ConcurrentDictionary<(string Assembly, string Type), byte> calledTypes
    )
    {
        foreach (var assembly in context.Compilation.SourceModule.ReferencedAssemblySymbols)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var hosting = CoreLayers.HostingClasses(assembly);

            if (hosting.Length != 0 && !hosting.Any(type => calledTypes.ContainsKey((assembly.Name, type))))
            {
                context.ReportDiagnostic(Diagnostic.Create(LayerHosting, Location.None, project.Name, assembly.Name,
                    string.Join(" or ", hosting.Select(type => type.Substring(type.LastIndexOf('.') + 1)))));
            }
        }
    }

    // Each layer owns whole features. A feature folder declared here and in another Core project of this application
    // with the same root namespace is split, whatever the reference direction. Common and other projects may share the
    // root namespace without owning Core features.
    static void ReportSplitFeatures(CompilationAnalysisContext context, ApplicationProject project)
    {
        if (Namespace(context.Compilation.Assembly.GlobalNamespace, project.RootNamespace + ".Features") is not
            { } features)
        {
            return;
        }

        var applicationName = ApplicationName(context.Compilation, project);
        var layers = context.Compilation.SourceModule.ReferencedAssemblySymbols
            .Where(assembly => IsCoreLayer(assembly.Name, applicationName)).ToArray();

        if (layers.Length == 0)
            return;

        var featureNamespace = project.RootNamespace + ".Features.";

        foreach (var feature in features.GetNamespaceMembers().OrderBy(space => space.Name, StringComparer.Ordinal))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var name = featureNamespace + feature.Name;
            var owner = layers.FirstOrDefault(assembly =>
                Namespace(assembly.GlobalNamespace, name) is { } other
                && CoreLayers.HasTypes(other));

            if (owner is null || FirstSourceType(feature) is not { } first)
                continue;

            context.ReportDiagnostic(Diagnostic.Create(SplitFeature, first, feature.Name, owner.Name));
        }
    }

    static INamespaceSymbol? Namespace(INamespaceSymbol global, string name)
    {
        var space = global;

        foreach (var part in name.Split('.'))
        {
            space = space.GetNamespaceMembers().FirstOrDefault(child => child.Name == part);

            if (space is null)
                return null;
        }

        return space;
    }


    // The declaration a reviewer sees first: the earliest in the first file by path.
    static Location? FirstSourceType(INamespaceSymbol feature)
    {
        Location? first = null;
        var pending = new Stack<INamespaceSymbol>();
        pending.Push(feature);

        while (pending.Count > 0)
        {
            var space = pending.Pop();

            foreach (var child in space.GetNamespaceMembers())
                pending.Push(child);

            foreach (var location in space.GetTypeMembers().SelectMany(type => type.Locations)
                         .Where(location => location.IsInSource))
            {
                if (first is null || Earlier(location, first))
                    first = location;
            }
        }

        return first;

        static bool Earlier(Location left, Location right)
        {
            var path = string.CompareOrdinal(left.SourceTree!.FilePath, right.SourceTree!.FilePath);
            return path < 0 || path == 0 && left.SourceSpan.Start < right.SourceSpan.Start;
        }
    }

    // The application identity in assembly names, which can qualify the project name: Example.Shop.Core.
    static string ApplicationName(Compilation compilation, ApplicationProject project)
    {
        var assemblyName = compilation.AssemblyName ?? project.Name;

        if (project.Role == "Adapter")
            return ApplicationProject.AdapterApplication(assemblyName) ?? project.ApplicationName;

        return ApplicationProject.NameWithoutRole(assemblyName, project.Role)
               ?? (project.Role == "Core" ? ApplicationProject.CoreLayerApplication(assemblyName) : null)
               ?? project.ApplicationName;
    }

    // Core and the Core layers above it; project references keep the layers acyclic.
    static bool IsCoreLayer(string name, string applicationName) =>
        name == applicationName + ".Core" || name.StartsWith(applicationName + ".Core.", StringComparison.Ordinal);

    static void AnalyzeAdapterComposition(OperationAnalysisContext context, ApplicationProject project, string applicationName)
    {
        var method = context.Operation switch
        {
            IInvocationOperation invocation => invocation.TargetMethod,
            IObjectCreationOperation creation => creation.Constructor,
            _ => null
        };

        if (method is null)
            return;

        var owner = method.ContainingType;
        var site = context.Operation.Syntax;

        if (method.Name is ".ctor" or "ForVersion" && SymbolNames.Is(owner, "Cntryl.Portia.CheckpointIdentity")
            && project.IsAdapterHostingFile(project.RelativePath(site.SyntaxTree)))
        {
            context.ReportDiagnostic(Diagnostic.Create(AdapterComposition, site.GetLocation(), "checkpoint identity creation"));
        }

        var descriptor = SymbolNames.Is(owner, "Microsoft.Extensions.DependencyInjection.ServiceDescriptor");

        if (!descriptor
            && !SymbolNames.Is(owner, "Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions")
            && !SymbolNames.Is(owner, "Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions"))
        {
            return;
        }

        var name = method.Name;
        var lifetime = name.StartsWith("TryAdd", StringComparison.Ordinal) ? name.Substring(6)
            : name.StartsWith("Add", StringComparison.Ordinal) ? name.Substring(3) : name;

        if (lifetime is not ("Scoped" or "Singleton" or "Transient" or "KeyedScoped" or "KeyedSingleton" or "KeyedTransient")
            && !(descriptor && name is ".ctor" or "Describe" or "DescribeKeyed"))
        {
            return;
        }

        var arguments = context.Operation switch
        {
            IInvocationOperation invocation => invocation.Arguments,
            IObjectCreationOperation creation => creation.Arguments,
            _ => []
        };
        var service = method.TypeArguments.FirstOrDefault()
                      ?? (arguments.FirstOrDefault(argument => argument.Parameter?.Name == "serviceType")?.Value
                          as ITypeOfOperation)?.TypeOperand;

        if (service is INamedTypeSymbol { TypeKind: TypeKind.Interface, ContainingAssembly.Name: var assembly } port
            && (IsCoreLayer(assembly, applicationName)
                || assembly == applicationName + ".Common"
                || assembly.StartsWith(applicationName + ".", StringComparison.Ordinal)
                   && assembly.EndsWith(".Abstractions", StringComparison.Ordinal)
                || SymbolNames.Is(port, "Cntryl.Portia.IProjectionStore")
                || SymbolNames.Is(port, "Cntryl.Portia.IProjectionCheckpointStore")))
        {
            context.ReportDiagnostic(Diagnostic.Create(AdapterComposition, site.GetLocation(), $"the '{port.Name}' port binding"));
        }
    }

    static void AnalyzeInvocation(
        OperationAnalysisContext context,
        ApplicationProject project,
        ConcurrentBag<(Location Location, string Feature)> registrations
    )
    {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;

        // Adapters may register DI services. Portia business registrations belong in Core.
        if (project.Role is "Core" or "Adapter" && IsComponentRegistration(method))
        {
            var path = project.RelativePath(invocation.Syntax.SyntaxTree);
            var feature = ApplicationProject.FeatureNamespace(method.TypeArguments.FirstOrDefault())?.Name
                          ?? (path.Length >= 2 && path[0] == "Features" ? path[1] : "Feature");

            if (project.Role == "Adapter" || path.Length != 3 || path[0] != "Features" || path[1] != feature ||
                path[2] != feature + "PortiaExtensions.cs")
            {
                registrations.Add((invocation.Syntax.GetLocation(), feature));
            }
        }
    }

    static void ReportRegistrations(
        CompilationAnalysisContext context,
        ConcurrentBag<(Location Location, string Feature)> registrations
    )
    {
        foreach (var group in registrations.GroupBy(item => (item.Location.SourceTree, item.Feature)))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var candidates = group.OrderBy(item => item.Location.SourceSpan.Start)
                .Select(item => Diagnostic.Create(Registration, item.Location, item.Feature, 1)).ToImmutableArray();
            var effective = CompilationWithAnalyzers.GetEffectiveDiagnostics(candidates, context.Compilation)
                .Where(diagnostic => !diagnostic.IsSuppressed).ToArray();

            if (effective.Length == 0)
                continue;

            context.ReportDiagnostic(Diagnostic.Create(Registration, effective[0].Location,
                effective.Skip(1).Select(diagnostic => diagnostic.Location), properties: null, group.Key.Feature,
                effective.Length));
        }
    }

    static bool IsComponentRegistration(IMethodSymbol method) =>
        (SymbolNames.Is(method.ContainingType, "Cntryl.Portia.PortiaBuilder") ||
         SymbolNames.Is(method.ContainingType, "Cntryl.Portia.IRequestFeatureRegistration"))
        && method.Name is "AddRequestHandler" or "AddProjector" or "AddReactor" or "AddRequestAuthorizer"
            or "AddRequestGuard" or "AddRequestPipelineBehavior";

    static void AnalyzeStub(SyntaxNodeAnalysisContext context)
    {
        var declaration = (MethodDeclarationSyntax)context.Node;
        var expression = declaration.ExpressionBody?.Expression is ThrowExpressionSyntax thrown
            ? thrown.Expression
            : declaration.Body is { Statements.Count: 1 } body && body.Statements[0] is ThrowStatementSyntax statement
                ? statement.Expression
                : null;

        if (expression is null || context.SemanticModel.GetTypeInfo(expression, context.CancellationToken).Type is not
                                   INamedTypeSymbol exception
                               || !SymbolNames.Is(exception, "System.NotImplementedException")
                               || context.SemanticModel.GetDeclaredSymbol(declaration, context.CancellationToken) is not
                               { } method)
        {
            return;
        }

        var handler = method.ContainingType;
        var commandImplementation = ApplicationProject.Requests(handler).Any(request =>
            ApplicationProject.IsContractIn(request.TypeArguments[0], "Commands")
            && request.GetMembers("HandleAsync").Any(member => SymbolEqualityComparer.Default.Equals(
                handler.FindImplementationForInterfaceMember(member), method)));

        if (commandImplementation)
        {
            context.ReportDiagnostic(Diagnostic.Create(CommandStub, declaration.Identifier.GetLocation(),
                handler.Name));
        }
    }
}
