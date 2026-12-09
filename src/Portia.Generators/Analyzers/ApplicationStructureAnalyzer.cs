using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cntryl.Portia;

/// <summary>Checks the explicit Common/Core/Api/Worker application layout.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ApplicationStructureAnalyzer : DiagnosticAnalyzer
{
    static readonly DiagnosticDescriptor OneType = new("PORTIA200", "File declares multiple types",
        "File '{0}' declares more than one type; put each type in its own file", "PortiaStructure",
        DiagnosticSeverity.Warning, true);

    static readonly DiagnosticDescriptor FileName = new("PORTIA201", "Filename does not identify its type",
        "Type '{0}' belongs in '{1}'; generic filenames use the OfT suffix", "PortiaStructure",
        DiagnosticSeverity.Warning, true);

    static readonly DiagnosticDescriptor Namespace = new("PORTIA202", "Namespace does not follow folders",
        "Type '{0}' belongs in namespace '{1}'", "PortiaStructure", DiagnosticSeverity.Warning, true);

    static readonly DiagnosticDescriptor FeaturePath = new("PORTIA203", "File is outside the closed feature layout",
        "File '{0}' is outside the feature layout; {1}",
        "PortiaStructure", DiagnosticSeverity.Warning, true);

    static readonly DiagnosticDescriptor FolderRole = new("PORTIA204", "Type does not belong in its folder",
        "Type '{0}' does not belong in '{1}'; {2}", "PortiaStructure", DiagnosticSeverity.Warning, true);

    static readonly DiagnosticDescriptor HandlerRequests = new("PORTIA205", "Handler handles multiple requests",
        "Handler '{0}' handles more than one request; use one handler per command or query", "PortiaStructure",
        DiagnosticSeverity.Warning, true);

    static readonly DiagnosticDescriptor ProjectRole = new("PORTIA213", "Unsupported application project role",
        "Application project '{0}' must use Common, Core, Adapter, Api, Worker, Mcp, Host, or Shared, via PortiaProjectRole or portia_project_role; mark test projects with IsTestProject",
        "PortiaStructure", DiagnosticSeverity.Warning, true, customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    static readonly string[] CommonFolders = ["Commands", "Queries", "Events", "Models", "Values", "Serialization"];

    static readonly string[] CoreFolders =
    [
        "Aggregates", "Handlers", "Capabilities", "Reactors", "Projectors", "Repositories", "Authorization", "Events",
        "Ports", "Values", "Models", "Execution", "Actions", "Errors", "Serialization", "Rules", "Settings"
    ];

    // An adapter holds provider implementations of Core's ports and nothing else.
    static readonly string[] AdapterFolders = ["Repositories"];

    static readonly string[] CoreSharedFolders = ["Events", "Execution", "Hosting"];

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        [OneType, FileName, Namespace, FeaturePath, FolderRole, HandlerRequests, ProjectRole];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (ApplicationProject.From(start.Options.AnalyzerConfigOptionsProvider) is not { } project)
                return;

            if (!project.IsTest && project.Role is not ("Common" or "Core" or "Adapter" or "Api" or "Worker" or "Mcp" or "Host" or "Shared"))
            {
                start.RegisterCompilationEndAction(end => end.ReportDiagnostic(
                    Diagnostic.Create(ProjectRole, Location.None, project.Name)));
            }

            var aggregateReferences = new AggregateReferenceIndex(start.Compilation, project);
            start.RegisterSemanticModelAction(model => AnalyzeFile(model, project, aggregateReferences));
        });
    }

    static void AnalyzeFile(
        SemanticModelAnalysisContext context,
        ApplicationProject project,
        AggregateReferenceIndex aggregateReferences
    )
    {
        var tree = context.SemanticModel.SyntaxTree;
        var root = tree.GetRoot(context.CancellationToken);
        var declarations = root.DescendantNodes()
            .Where(node => node is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax)
            .Where(node => node.Parent is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).ToArray();

        if (!project.IsTest && project.Role is "Api" or "Worker" or "Mcp" or "Host" or "Shared")
        {
            foreach (var declaration in root.DescendantNodes().Where(node => node is BaseTypeDeclarationSyntax))
            {
                if (context.SemanticModel.GetDeclaredSymbol(declaration, context.CancellationToken) is not INamedTypeSymbol type
                    || !(ApplicationProject.IsRequest(type) || ApplicationProject.DerivesFrom(type, "DomainEvent")
                         || ApplicationProject.DerivesFrom(type, "Aggregate") || PortiaComponentRoles.IsComponent(type)
                         || ApplicationProject.IsProjector(type) || ApplicationProject.IsReactor(type)
                         || PortiaComponentRoles.IsBootstrap(type)))
                {
                    continue;
                }

                context.ReportDiagnostic(Diagnostic.Create(FolderRole, Identifier(declaration).GetLocation(), type.Name,
                    project.Role, "hosts compose application features; authored aggregates, contracts, projectors, reactors, bootstrap handlers, and Portia business components belong in Common or Core"));
            }
        }


        if (declarations.Length == 0)
            return;

        var typeDeclarations = new List<SyntaxNode>(declarations.Length);
        var declaredTypes = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);

        foreach (var declaration in declarations)
        {
            if (context.SemanticModel.GetDeclaredSymbol(declaration, context.CancellationToken) is not INamedTypeSymbol
                    type
                || declaredTypes.Add(type))
            {
                typeDeclarations.Add(declaration);
            }
        }


        var path = project.RelativePath(tree);
        var filename = tree.FilePath.Replace('\\', '/').Split('/').Last();
        var keeper = typeDeclarations.FirstOrDefault(declaration => MatchesFilename(declaration, filename,
                         context.SemanticModel.GetDeclaredSymbol(declaration, context.CancellationToken) as
                             INamedTypeSymbol)) ??
                     typeDeclarations[0];

        foreach (var declaration in typeDeclarations.Where(declaration => declaration != keeper))
        {
            var type =
                context.SemanticModel.GetDeclaredSymbol(declaration, context.CancellationToken) as INamedTypeSymbol;
            var properties = ImmutableDictionary<string, string?>.Empty.Add("ExpectedFileName", Filename(type));
            context.ReportDiagnostic(Diagnostic.Create(OneType, Identifier(declaration).GetLocation(), properties,
                filename));
        }


        var folders = project.Role switch
        {
            "Common" => CommonFolders,
            "Adapter" => AdapterFolders,
            _ => CoreFolders
        };
        var featureProject = !project.IsTest && project.Role is "Common" or "Core" or "Adapter";
        var entityFile = project.Role == "Core" && path.Length >= 5 && path[0] == "Features"
                         && path[2] == "Aggregates" && path[3] == "Entities";
        var featureRole = ApplicationProject.FeatureRole(path);
        var featureFile = featureRole is not null && Array.IndexOf(folders, featureRole) >= 0;
        var adapterHostingFile = project.IsAdapterHostingFile(path);
        var registrationFile = project.Role == "Core" && path.Length == 3 && path[0] == "Features"
                               && path[2] == path[1] + "PortiaExtensions.cs";
        var featureRegistrationFile = project.Role == "Core" && path.Length == 2 && path[0] == "Features"
                                      && declarations.All(declaration => context.SemanticModel.GetDeclaredSymbol(
                                              declaration,
                                              context.CancellationToken) is INamedTypeSymbol type && type.IsStatic
                                          && type.Name.EndsWith("PortiaExtensions", StringComparison.Ordinal));
        var featureJsonContextFile = project.Role == "Core" && path.Length == 3 && path[0] == "Features"
                                     && declarations.All(declaration => context.SemanticModel.GetDeclaredSymbol(
                                                                            declaration,
                                                                            context.CancellationToken) is
                                                                        INamedTypeSymbol type &&
                                                                        ApplicationSerialization.IsContext(type));
        var sharedCoreFile = project.Role == "Core" && path.Length >= 2
                                                    && Array.IndexOf(CoreSharedFolders, path[0]) >= 0;
        var assemblyContextFile = path.Length == 1 && declarations.All(declaration =>
            context.SemanticModel.GetDeclaredSymbol(declaration, context.CancellationToken) is INamedTypeSymbol type
            && ApplicationSerialization.IsContext(type));

        if (featureProject && path.Length != 0 && !featureFile && !registrationFile && !featureRegistrationFile
            && !featureJsonContextFile && !sharedCoreFile && !assemblyContextFile && !adapterHostingFile)
        {
            var detail = (path.Length >= 3 && path[0] == "Features" ? path[2] : null) switch
            {
                "Sources" => "move external dependency interfaces to Core Ports and their implementations to an Adapters project. " +
                             "Put projection reads in Core Repositories and keep private helpers with their owner",
                string unsupported => $"'{unsupported}' is not a supported role; allowed roles: {string.Join(", ", folders)}",
                _ when project.Role == "Adapter" =>
                    "use Features/{Feature}/Repositories for provider code or Hosting/*HostingExtensions.cs for scoped adapter registration",
                _ => $"use Features/{{Feature}}/{{Role}}; allowed roles: {string.Join(", ", folders)}"
            };
            context.ReportDiagnostic(Diagnostic.Create(FeaturePath, Identifier(declarations[0]).GetLocation(), filename,
                detail));
        }


        foreach (var declaration in declarations)
        {
            context.CancellationToken.ThrowIfCancellationRequested();

            if (context.SemanticModel.GetDeclaredSymbol(declaration, context.CancellationToken) is not INamedTypeSymbol
                symbol)
            {
                continue;
            }

            var identifier = Identifier(declaration);
            var expectedFile = Filename(symbol);

            if (declarations.Length == 1 && !MatchesFilename(declaration, filename, symbol))
            {
                context.ReportDiagnostic(Diagnostic.Create(FileName, identifier.GetLocation(),
                    ImmutableDictionary<string, string?>.Empty.Add("ExpectedFileName", expectedFile), symbol.Name,
                    expectedFile));
            }


            if (path.Length > 0)
            {
                var expectedNamespace =
                    string.Join(".", new[] { project.RootNamespace }.Concat(path.Take(path.Length - 1)));

                if (symbol.ContainingNamespace.ToDisplayString() != expectedNamespace)
                {
                    var properties = ImmutableDictionary<string, string?>.Empty
                        .Add("ExpectedNamespace", expectedNamespace)
                        .Add("Folders", string.Join("/", path.Take(path.Length - 1)));
                    context.ReportDiagnostic(Diagnostic.Create(Namespace, identifier.GetLocation(), properties,
                        symbol.Name, expectedNamespace));
                }
            }

            if (featureProject && featureFile)
            {
                var folder = entityFile ? path[3] : path[2];
                var guidance = entityFile ? EntityPlacementError(symbol) : null;

                if (!entityFile && !BelongsIn(symbol, folder, project, path[1], aggregateReferences, context.CancellationToken))
                {
                    guidance = (project.Role, folder) switch
                    {
                        ("Adapter", "Repositories") =>
                            "keep repository implementations and provider helpers here, register concrete services in Hosting, and declare business components in Core",
                        ("Common", "Values") when symbol.TypeKind == TypeKind.Enum =>
                            "enums are data models; place this enum in the feature's Models folder",
                        ("Common", "Serialization") => "JSON contexts, converters and shared serializer options belong here",
                        _ => FolderResponsibility(folder)
                    };
                }

                if (guidance is not null)
                    context.ReportDiagnostic(Diagnostic.Create(FolderRole, identifier.GetLocation(), symbol.Name, folder, guidance));
            }

            if (featureProject && registrationFile && (!symbol.IsStatic || symbol.Name != path[1] + "PortiaExtensions"))
            {
                context.ReportDiagnostic(Diagnostic.Create(FolderRole, identifier.GetLocation(), symbol.Name,
                    path[1], "the feature registration file holds its static PortiaExtensions class"));
            }

            if (adapterHostingFile && !symbol.IsStatic)
            {
                context.ReportDiagnostic(Diagnostic.Create(FolderRole, identifier.GetLocation(), symbol.Name,
                    "Hosting", "declare a static extension for adapter service registration"));
            }

            if (!project.IsTest && ApplicationProject.Requests(symbol).Select(request => request.TypeArguments[0])
                    .Distinct(SymbolEqualityComparer.Default).Skip(1).Any())
            {
                context.ReportDiagnostic(Diagnostic.Create(HandlerRequests, identifier.GetLocation(), symbol.Name));
            }
        }
    }

    static SyntaxToken Identifier(SyntaxNode declaration) => declaration switch
    {
        BaseTypeDeclarationSyntax type => type.Identifier,
        DelegateDeclarationSyntax @delegate => @delegate.Identifier,
        _ => throw new ArgumentException("Expected a type declaration", nameof(declaration))
    };

    static string Filename(string name, int arity)
    {
        var suffix = arity == 1 ? "OfT" : arity > 1 ? $"OfT{arity}" : "";
        return name + (suffix.Length != 0 && !name.EndsWith(suffix, StringComparison.Ordinal) ? suffix : "") + ".cs";
    }

    static string Filename(INamedTypeSymbol? symbol) => symbol is null ? ".cs" : Filename(symbol.Name, symbol.Arity);

    static bool MatchesFilename(SyntaxNode declaration, string filename, INamedTypeSymbol? symbol)
    {
        var arity = declaration switch
        {
            TypeDeclarationSyntax type => type.TypeParameterList?.Parameters.Count ?? 0,
            DelegateDeclarationSyntax type => type.TypeParameterList?.Parameters.Count ?? 0,
            _ => 0
        };
        var expected = Filename(Identifier(declaration).ValueText, arity);

        if (filename == expected)
            return true;

        return declaration is TypeDeclarationSyntax typeDeclaration && symbol?.DeclaringSyntaxReferences.Length > 1
                                                                    && typeDeclaration.Modifiers.Any(SyntaxKind
                                                                        .PartialKeyword)
                                                                    && filename.StartsWith(
                                                                        expected.Substring(0, expected.Length - 3) +
                                                                        ".", StringComparison.Ordinal)
                                                                    && filename.EndsWith(".cs",
                                                                        StringComparison.Ordinal)
                                                                    && filename.Length > expected.Length + 1;
    }

    static bool BelongsIn(
        INamedTypeSymbol symbol,
        string folder,
        ApplicationProject project,
        string feature,
        AggregateReferenceIndex aggregateReferences,
        CancellationToken cancellationToken
    )
    {
        var request = ApplicationProject.IsRequest(symbol);
        var domainEvent = ApplicationProject.DerivesFrom(symbol, "DomainEvent");
        var handler = ApplicationProject.Requests(symbol).Length != 0;
        var reactor = ApplicationProject.IsReactor(symbol);
        var projector = ApplicationProject.IsProjector(symbol);
        var aggregate = ApplicationProject.DerivesFrom(symbol, "Aggregate");
        var authorizer =
            symbol.AllInterfaces.Any(iface => PortiaComponentRoles.Is(iface, PortiaComponentRoles.Authorizer));
        var executionComponent = symbol.AllInterfaces.Any(iface =>
            PortiaComponentRoles.Is(iface, PortiaComponentRoles.Guard)
            || PortiaComponentRoles.Is(iface, PortiaComponentRoles.Behavior));
        var component = PortiaComponentRoles.IsComponent(symbol);
        var bootstrap = PortiaComponentRoles.IsBootstrap(symbol);
        var plain = !request && !domainEvent && !component && !reactor && !projector && !aggregate
                    && !bootstrap;
        return folder switch
        {
            "Commands" or "Queries" => request && !component && !domainEvent,
            "Events" => domainEvent && !component || ApplicationProject.IsDomainEventCatalogAdapter(symbol),
            "Handlers" or "Capabilities" => handler && !reactor && !projector,
            "Reactors" => reactor && !handler && !projector,
            "Projectors" => projector && !handler && !reactor,
            "Authorization" => plain || authorizer && !handler && !reactor && !projector
                && !executionComponent && !aggregate && !bootstrap && !request && !domainEvent,
            "Aggregates" => aggregate || plain && aggregateReferences.Contains(feature, symbol, cancellationToken),
            "Ports" => symbol.TypeKind == TypeKind.Interface && plain,
            "Models" => plain && IsDataOnly(symbol),
            "Repositories" => plain &&
                              (project.Role == "Adapter"
                                  ? IsAdapterRepositoryType(symbol)
                                  : symbol.TypeKind == TypeKind.Interface || IsRepository(symbol, project, feature)),
            "Values" => plain && IsImmutableValue(symbol),
            "Execution" => bootstrap || reactor && !handler && !projector
                           || executionComponent && !handler && !reactor && !projector && !authorizer
                           || plain && symbol.TypeKind == TypeKind.Class && !IsDataOnly(symbol)
                           && !IsErrorType(symbol) && !IsActionType(symbol),
            "Actions" => plain && IsActionType(symbol),
            "Errors" => plain && IsErrorType(symbol),
            "Rules" => plain && symbol.TypeKind is TypeKind.Class or TypeKind.Struct or TypeKind.Enum or TypeKind.Delegate,
            "Settings" => plain && symbol is { TypeKind: TypeKind.Class, IsStatic: false, IsAbstract: false, IsRecord: false },
            "Serialization" => plain && (project.Role == "Core" || ApplicationSerialization.IsSerializationType(symbol)),
            _ => false
        };
    }

    static string? EntityPlacementError(INamedTypeSymbol symbol)
    {
        if (ApplicationProject.DerivesFrom(symbol, "Aggregate"))
            return "move the aggregate root directly into the feature's Aggregates folder";

        if (ApplicationProject.DerivesFrom(symbol, "DomainEvent"))
            return "move the event contract to the feature's Events folder";

        if (ApplicationProject.IsRequest(symbol))
            return "move the request contract to its Common feature's Commands or Queries folder";

        if (ApplicationProject.IsReactor(symbol))
            return "move the reactor to the feature's Reactors folder";

        if (ApplicationProject.IsProjector(symbol))
            return "move the projector to the feature's Projectors folder";

        if (ApplicationProject.Requests(symbol).Length != 0)
            return "move the request handler to the feature's Handlers or Capabilities folder";

        if (symbol.AllInterfaces.Any(iface => PortiaComponentRoles.Is(iface, PortiaComponentRoles.Authorizer)))
            return "move the request authorizer to the feature's Authorization folder";

        if (PortiaComponentRoles.IsComponent(symbol))
            return "move the guard or pipeline behavior to the feature's Execution folder";

        return symbol is { TypeKind: TypeKind.Class, IsStatic: false }
            ? null
            : "place only child entity instance classes or record classes in Entities";
    }

    static bool IsActionType(INamedTypeSymbol symbol)
    {
        if (symbol.Name.EndsWith("Action", StringComparison.Ordinal)
            && (symbol.TypeKind == TypeKind.Enum || symbol.IsRecord))
        {
            return true;
        }

        if (!symbol.IsStatic || !(symbol.Name.EndsWith("Actions", StringComparison.Ordinal)
                                  || symbol.Name.EndsWith("Operations", StringComparison.Ordinal)))
        {
            return false;
        }

        var members = symbol.GetMembers().Where(member => !member.IsImplicitlyDeclared).ToArray();
        return members.Length > 0 && members.All(member => member is IFieldSymbol
        {
            IsConst: true,
            Type.SpecialType: SpecialType.System_String
        });
    }

    static bool IsErrorType(INamedTypeSymbol symbol) => symbol.Name.EndsWith("Errors", StringComparison.Ordinal)
                                                        || symbol.Name.EndsWith("ErrorCodes", StringComparison.Ordinal);

    static bool IsDataOnly(INamedTypeSymbol symbol)
    {
        if (symbol.TypeKind == TypeKind.Interface)
        {
            var interfaces = symbol.DeclaringSyntaxReferences.Select(reference => reference.GetSyntax())
                .OfType<InterfaceDeclarationSyntax>().ToArray();
            return interfaces.Length > 0 && interfaces.All(declaration => declaration.Members.All(member =>
                member is PropertyDeclarationSyntax property
                && property.ExpressionBody is null
                && property.AccessorList is { Accessors.Count: > 0 } accessors
                && accessors.Accessors.All(accessor => accessor.Keyword.IsKind(SyntaxKind.GetKeyword)
                                                       && accessor.Body is null && accessor.ExpressionBody is null)));
        }


        if (symbol.TypeKind == TypeKind.Enum)
        {
            return symbol.DeclaringSyntaxReferences.Select(reference => reference.GetSyntax())
                .OfType<EnumDeclarationSyntax>().All(declaration => declaration.Members.Count > 0);
        }

        if (symbol.TypeKind is not (TypeKind.Class or TypeKind.Struct)
            || symbol.DeclaringSyntaxReferences.Length == 0)
        {
            return false;
        }

        var declarations = symbol.DeclaringSyntaxReferences.Select(reference => reference.GetSyntax())
            .OfType<TypeDeclarationSyntax>().ToArray();
        return declarations.Length > 0 && declarations.All(declaration => declaration.Members.All(member =>
            member switch
            {
                FieldDeclarationSyntax field => field.Modifiers.Any(SyntaxKind.ConstKeyword)
                                                || !field.Modifiers.Any(SyntaxKind.StaticKeyword)
                                                && field.Declaration.Variables.All(variable =>
                                                    variable.Initializer is null),
                PropertyDeclarationSyntax property => !property.Modifiers.Any(SyntaxKind.StaticKeyword)
                                                      && property.ExpressionBody is null
                                                      && property.Initializer is null
                                                      && property.AccessorList is { Accessors.Count: > 0 } accessors
                                                      && accessors.Accessors.All(accessor =>
                                                          accessor.Body is null && accessor.ExpressionBody is null),
                MethodDeclarationSyntax method => IsToStringOverride(method),
                _ => false
            })) && declarations.Any(declaration => declaration.Members.Any(member =>
                                                       member is FieldDeclarationSyntax or PropertyDeclarationSyntax)
                                                   || declaration is RecordDeclarationSyntax
                                                   {
                                                       ParameterList.Parameters.Count: > 0
                                                   });
    }

    static bool IsImmutableValue(INamedTypeSymbol symbol) => symbol.IsRecord
                                                             && symbol.GetMembers()
                                                                 .Where(member => !member.IsImplicitlyDeclared)
                                                                 .All(member => member switch
                                                                 {
                                                                     IFieldSymbol field => field.IsConst ||
                                                                         field.IsReadOnly,
                                                                     IPropertySymbol property =>
                                                                         property.SetMethod is null ||
                                                                         property.SetMethod.IsInitOnly,
                                                                     _ => true
                                                                 });

    static bool IsToStringOverride(MethodDeclarationSyntax method) => method.Modifiers.Any(SyntaxKind.OverrideKeyword)
                                                                      && method.Identifier.ValueText ==
                                                                      nameof(ToString) &&
                                                                      method.ParameterList.Parameters.Count == 0;

    static bool IsAdapterRepositoryType(INamedTypeSymbol symbol) =>
        !PortiaComponentRoles.IsBootstrap(symbol)
        && !symbol.AllInterfaces.Any(iface => SymbolNames.Is(iface, "Cntryl.Portia.IProjector")
                                              || SymbolNames.Is(iface, "Cntryl.Portia.IReactor"))
        && !symbol.GetMembers().OfType<IMethodSymbol>().Any(method =>
            method.IsStatic && method.MethodKind == MethodKind.Ordinary
            && (IsNamedType(method.ReturnType, "Cntryl.Portia.PortiaBuilder")
                || method.Parameters.Any(parameter =>
                    IsNamedType(parameter.Type, "Microsoft.Extensions.DependencyInjection.IServiceCollection")
                    || IsNamedType(parameter.Type, "Cntryl.Portia.PortiaBuilder"))));

    static bool IsNamedType(ITypeSymbol type, string name) => type is INamedTypeSymbol named && SymbolNames.Is(named, name);

    static bool IsRepository(INamedTypeSymbol symbol, ApplicationProject project, string feature) =>
        ApplicationProject.DerivesFrom(symbol, "CassieProjectionStore")
        || symbol.AllInterfaces.Any(iface => SymbolNames.Is(iface, "Cntryl.Portia.IProjectionStore")
                                             || SymbolNames.Is(iface, "Cntryl.Portia.IProjectionCheckpointStore"))
        || symbol.AllInterfaces.Any(iface => ApplicationProject.IsContractIn(iface, "Repositories"))
        || symbol.AllInterfaces.Any(iface => iface.DeclaringSyntaxReferences.Any(reference =>
        {
            var path = project.RelativePath(reference.SyntaxTree);
            return path.Length >= 4 && path[0] == "Features" && path[1] == feature;
        }));

    sealed class AggregateReferenceIndex(Compilation compilation, ApplicationProject project)
    {
        readonly object _gate = new();
        ImmutableDictionary<string, ImmutableHashSet<INamedTypeSymbol>>? _byFeature;

        public bool Contains(string feature, INamedTypeSymbol target, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            while (!Monitor.TryEnter(_gate, 50))
                cancellationToken.ThrowIfCancellationRequested();

            try
            {
                _byFeature ??= Build(cancellationToken);
                return _byFeature.TryGetValue(feature, out var types) && types.Contains(target.OriginalDefinition);
            }
            finally
            {
                Monitor.Exit(_gate);
            }
        }

        ImmutableDictionary<string, ImmutableHashSet<INamedTypeSymbol>> Build(CancellationToken cancellationToken)
        {
            var features = new Dictionary<string, HashSet<INamedTypeSymbol>>(StringComparer.Ordinal);
            var aggregateTrees = new Dictionary<SyntaxTree, (string Feature, SemanticModel Model)>();
            var pending = new Queue<(string Feature, INamedTypeSymbol Type)>();

            foreach (var tree in compilation.SyntaxTrees)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = project.RelativePath(tree);

                if (ApplicationProject.FeatureRole(path) != "Aggregates")
                    continue;

#pragma warning disable RS1030 // The ownership walk binds references across source trees.
                var model = compilation.GetSemanticModel(tree);
#pragma warning restore RS1030
                aggregateTrees.Add(tree, (path[1], model));

                if (path.Length >= 5 && path[3] == "Entities")
                    continue;

                foreach (var declaration in tree.GetRoot(cancellationToken).DescendantNodes().OfType<TypeDeclarationSyntax>())
                {
                    if (declaration.Parent is not (CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                        || model.GetDeclaredSymbol(declaration, cancellationToken) is not INamedTypeSymbol aggregate
                        || !ApplicationProject.DerivesFrom(aggregate, "Aggregate"))
                    {
                        continue;
                    }

                    Visit(path[1], aggregate.OriginalDefinition);
                }
            }

            while (pending.Count != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (feature, type) = pending.Dequeue();

                foreach (var syntax in type.DeclaringSyntaxReferences)
                {
                    if (!aggregateTrees.TryGetValue(syntax.SyntaxTree, out var tree) || tree.Feature != feature)
                        continue;

                    foreach (var node in syntax.GetSyntax(cancellationToken).DescendantNodes().OfType<SimpleNameSyntax>())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var referenced = tree.Model.GetAliasInfo(node, cancellationToken)?.Target
                                         ?? tree.Model.GetSymbolInfo(node, cancellationToken).Symbol;
                        var target = referenced as INamedTypeSymbol ?? referenced?.ContainingType;

                        while (target?.ContainingType is { } outer)
                            target = outer;

                        if (target is null || !target.DeclaringSyntaxReferences.Any(reference =>
                                aggregateTrees.TryGetValue(reference.SyntaxTree, out var targetTree)
                                && targetTree.Feature == feature)
                            || ApplicationProject.IsRequest(target)
                            || ApplicationProject.DerivesFrom(target, "DomainEvent")
                            || PortiaComponentRoles.IsComponent(target) || PortiaComponentRoles.IsBootstrap(target))
                        {
                            continue;
                        }

                        Visit(feature, target.OriginalDefinition);
                    }
                }
            }

            return features.ToImmutableDictionary(pair => pair.Key,
                pair => pair.Value.ToImmutableHashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default),
                StringComparer.Ordinal);

            void Visit(string feature, INamedTypeSymbol type)
            {
                if (!features.TryGetValue(feature, out var types))
                    features.Add(feature, types = [with(SymbolEqualityComparer.Default)]);

                if (types.Add(type))
                    pending.Enqueue((feature, type));
            }
        }
    }

    static string FolderResponsibility(string folder) => folder switch
    {
        "Commands" or "Queries" => "only request contracts belong here",
        "Events" => "domain event contracts and their generated catalog adapter belong here",
        "Handlers" => "only request handlers belong here",
        "Capabilities" => "only request handlers for feature capabilities belong here",
        "Reactors" => "only reactors belong here",
        "Projectors" => "only projectors belong here",
        "Authorization" => "request authorizers and application authorization policies belong here. Move other Portia components to their role folders",
        "Aggregates" => "keep aggregate roots and collaborators they reach inside Aggregates here; use the feature's Rules folder for shared business rules",
        "Ports" => "a port is an application interface to a production dependency",
        "Models" => "data-only models belong here",
        "Values" => "immutable record values belong here",
        "Execution" =>
            "execution coordination and pipeline behavior belong here",
        "Actions" => "feature action types and operation catalogs belong here",
        "Errors" => "feature error factories belong here",
        "Serialization" => "application codecs and serialization helpers belong here. Move Portia components to their role folders",
        "Settings" => "feature configuration classes belong here",
        "Rules" => "shared business rules and their supporting types belong here",
        _ => "move framework component roles to the folder that owns them"
    };
}
