using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cntryl.Portia.Consumer;

static class ApplicationAnalyzerCompilation
{
    public static ImmutableArray<Diagnostic> Analyze(
        string projectName,
        DiagnosticAnalyzer analyzer,
        (string Path, string Source)[] files,
        bool enabled = true,
        bool isTest = false,
        string? rootNamespace = null,
        string? projectDirectory = null,
        MetadataReference[]? references = null,
        string? assemblyName = null,
        string? projectRole = null,
        string? editorConfigProjectRole = null
    ) => Analyze(projectName, [analyzer], files, enabled, isTest, rootNamespace, projectDirectory,
        references, assemblyName, projectRole, editorConfigProjectRole);

    public static ImmutableArray<Diagnostic> Analyze(
        string projectName,
        ImmutableArray<DiagnosticAnalyzer> analyzers,
        (string Path, string Source)[] files,
        bool enabled = true,
        bool isTest = false,
        string? rootNamespace = null,
        string? projectDirectory = null,
        MetadataReference[]? references = null,
        string? assemblyName = null,
        string? projectRole = null,
        string? editorConfigProjectRole = null
    )
    {
        var directory = projectDirectory ?? "/workspace/" + projectName;
        var compilation = Create(projectName, files, directory, references, assemblyName);
        Assert.DoesNotContain(compilation.GetDiagnostics(),
            diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        var diagnostics = compilation
            .WithAnalyzers(analyzers, Options(projectName, directory, rootNamespace, enabled, isTest, projectRole,
                editorConfigProjectRole))
            .GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult();
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "AD0001");
        return diagnostics;
    }

    public static CSharpCompilation Create(
        string projectName,
        (string Path, string Source)[] files,
        string directory,
        MetadataReference[]? references = null,
        string? assemblyName = null
    )
    {
        var platformReferences = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => !Path.GetFileName(path).StartsWith("Portia.", StringComparison.Ordinal)
                           && !Path.GetFileName(path).StartsWith("Cntryl.", StringComparison.Ordinal))
            .Append(typeof(Aggregate).Assembly.Location)
            .Concat(projectName.EndsWith(".Common", StringComparison.Ordinal)
                ? []
                : new[] { typeof(PortiaBuilder).Assembly.Location })
            .Distinct(StringComparer.Ordinal)
            .Select(path => TestReferences.For(path));
        return CSharpCompilation.Create(assemblyName ?? projectName,
            files.Select(file => CSharpSyntaxTree.ParseText(file.Source,
                new CSharpParseOptions(LanguageVersion.Preview), file.Path.StartsWith('/')
                    ? file.Path
                    : directory + "/" + file.Path)),
            platformReferences.Concat(references ?? []),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    public static AnalyzerOptions Options(
        string projectName,
        string directory,
        string? rootNamespace = null,
        bool enabled = true,
        bool isTest = false,
        string? projectRole = null,
        string? editorConfigProjectRole = null
    )
    {
        var values = new Dictionary<string, string>
        {
            ["build_property.PortiaProjectStructure"] = enabled ? "true" : "false",
            ["build_property.MSBuildProjectDirectory"] = directory,
            ["build_property.MSBuildProjectName"] = projectName,
            ["build_property.RootNamespace"] = rootNamespace ?? projectName,
            ["build_property.IsTestProject"] = isTest ? "true" : "false"
        };

        if (projectRole is not null)
        {
            values["build_property.PortiaProjectRole"] = projectRole;
        }

        if (editorConfigProjectRole is not null)
        {
            values["portia_project_role"] = editorConfigProjectRole;
        }

        return new AnalyzerOptions([], new ApplicationAnalyzerOptionsProvider(values.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase)));
    }
}
