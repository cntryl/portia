using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cntryl.Portia;

// Application conventions are opt-in. Portia's own public namespaces and package layout are
// framework contracts, and are not an application of the Common/Core/Api/Worker convention.
sealed class ApplicationProject(
    string directory,
    string name,
    string rootNamespace,
    bool isTest,
    string? explicitRole)
{
    public string Name { get; } = name;
    public string RootNamespace { get; } = rootNamespace;

    // A project named for tests or test fixtures is held to filename and namespace rules only, like one that sets
    // IsTestProject; an explicit role says otherwise.
    public bool IsTest { get; } = isTest || explicitRole is null && name.Split('.').Last() is "Tests" or "Testing";

    // A large application splits Core into layers named {App}.Core.{Layer}; each one is a Core project. A project
    // named {App}.Adapters.{Provider} is an adapter: provider code behind Core's repository ports.
    public string Role { get; } = explicitRole ?? (AdapterApplication(name) is not null ? "Adapter"
        : CoreLayerApplication(name) is null ? name.Split('.').Last() : "Core");

    public string ApplicationName { get; } = AdapterApplication(name) ?? CoreLayerApplication(name)
                                             ?? NameWithoutRole(name, name.Split('.').Last()) ?? name;

    // The application an adapter belongs to, from a project or assembly name such as Shop.Adapters.Cassie.
    public static string? AdapterApplication(string name)
    {
        var adapters = name.IndexOf(".Adapters.", StringComparison.Ordinal);
        return adapters > 0 && adapters + ".Adapters.".Length < name.Length ? name.Substring(0, adapters) : null;
    }

    public static string? NameWithoutRole(string name, string role)
    {
        var suffix = "." + role;

        if (!name.EndsWith(suffix, StringComparison.Ordinal))
            return null;

        var application = name.Substring(0, name.Length - suffix.Length);
        return role is "Api" or "Worker" or "Mcp" && application.EndsWith(".Host", StringComparison.Ordinal)
            ? application.Substring(0, application.Length - ".Host".Length)
            : application;
    }

    // The application a Core layer belongs to, from a project or assembly name such as Shop.Core.Billing. A name
    // that ends in a role names that role, even when the application's own name contains Core: Contoso.Core.Api.
    public static string? CoreLayerApplication(string name)
    {
        var core = name.IndexOf(".Core.", StringComparison.Ordinal);
        return core > 0 && AdapterApplication(name) is null && name.Split('.').Last() is not ("Common" or "Core" or "Api" or "Worker" or "Mcp" or "Host"
            or "Shared" or "Tests" or "Testing")
            ? name.Substring(0, core)
            : null;
    }

    public static ApplicationProject? From(AnalyzerConfigOptionsProvider options)
    {
        var global = options.GlobalOptions;

        if (!global.TryGetValue("build_property.PortiaProjectStructure", out var enabled)
            || !string.Equals(enabled, "true", StringComparison.OrdinalIgnoreCase)
            || !global.TryGetValue("build_property.MSBuildProjectDirectory", out var directory)
            || !global.TryGetValue("build_property.MSBuildProjectName", out var name)
            || !global.TryGetValue("build_property.RootNamespace", out var rootNamespace)
            || string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(name)
            || string.IsNullOrWhiteSpace(rootNamespace))
        {
            return null;
        }


        _ = global.TryGetValue("build_property.IsTestProject", out var isTest);
        var projectRole = global.TryGetValue("build_property.PortiaProjectRole", out var msbuildRole)
            && !string.IsNullOrWhiteSpace(msbuildRole)
            ? msbuildRole.Trim()
            : global.TryGetValue("portia_project_role", out var editorConfigRole)
                && !string.IsNullOrWhiteSpace(editorConfigRole)
                ? editorConfigRole.Trim()
                : null;
        return new ApplicationProject(directory.Replace('\\', '/').TrimEnd('/'), name, rootNamespace,
            string.Equals(isTest, "true", StringComparison.OrdinalIgnoreCase), projectRole);
    }

    public string[] RelativePath(SyntaxTree tree)
    {
        var path = tree.FilePath.Replace('\\', '/');
        // Linked files outside the project have no logical Link path in Roslyn's model.
        // Do not invent one or perform filesystem I/O in an analyzer.
        return path.StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase)
            ? path.Substring(directory.Length + 1).Split('/')
            : [];
    }

    public static string? FeatureRole(string[] path) =>
        path.Length >= 4 && path[0] == "Features" ? path[2] : null;

    public bool IsAdapterHostingFile(string[] path) =>
        Role == "Adapter" && path.Length == 2 && path[0] == "Hosting"
        && path[1].EndsWith("HostingExtensions.cs", StringComparison.Ordinal);

    public static bool DerivesFrom(INamedTypeSymbol symbol, string name)
    {
        for (var current = symbol.BaseType; current is not null; current = current.BaseType)
        {
            if (SymbolNames.Is(current, "Cntryl.Portia." + name))
                return true;
        }

        return false;
    }

    public static INamedTypeSymbol[] Requests(INamedTypeSymbol symbol) =>
        [.. symbol.AllInterfaces.Where(iface => PortiaComponentRoles.Is(iface, PortiaComponentRoles.Handler))];

    public static bool IsRequest(INamedTypeSymbol symbol) =>
        symbol.AllInterfaces.Any(iface => SymbolNames.Is(iface, "Cntryl.Portia.IRequestBase"));

    public static bool IsDomainEventCatalogAdapter(INamedTypeSymbol symbol) => symbol.IsStatic
                                                                               && symbol.Name.EndsWith(
                                                                                   "DomainEventCatalog",
                                                                                   StringComparison.Ordinal)
                                                                               && symbol.GetMembers()
                                                                                   .OfType<IMethodSymbol>()
                                                                                   .Any(method => method.IsStatic &&
                                                                                       method.Name == "AddTo"
                                                                                       && method.Parameters.Length == 1
                                                                                       && method.Parameters[0].Type is
                                                                                           INamedTypeSymbol
                                                                                           parameterType
                                                                                       && SymbolNames.Is(parameterType,
                                                                                           "Cntryl.Portia.DomainEventTypeCatalog")
                                                                                       && method.ReturnType is
                                                                                           INamedTypeSymbol returnType
                                                                                       && SymbolNames.Is(returnType,
                                                                                           "Cntryl.Portia.DomainEventTypeCatalog"));

    public static bool IsReactor(INamedTypeSymbol symbol) => symbol.AllInterfaces.Any(iface =>
                                                                 SymbolNames.Is(iface,
                                                                     "Cntryl.Portia.IReactorHandler`1")
                                                                 || SymbolNames.Is(iface,
                                                                     "Cntryl.Portia.IBatchReactorHandler`1"));

    public static bool IsProjector(INamedTypeSymbol symbol) => symbol.AllInterfaces.Any(iface =>
                                                                   SymbolNames.Is(iface,
                                                                       "Cntryl.Portia.IProjectorHandler`1")
                                                                   || SymbolNames.Is(iface,
                                                                       "Cntryl.Portia.IBatchProjectorHandler`1"));

    public static bool IsContractIn(ITypeSymbol symbol, string folder)
    {
        for (var space = symbol.ContainingNamespace; space is not null; space = space.ContainingNamespace)
        {
            if (space.Name == folder && space.ContainingNamespace?.ContainingNamespace?.Name == "Features")
                return true;
        }

        return false;
    }
}
