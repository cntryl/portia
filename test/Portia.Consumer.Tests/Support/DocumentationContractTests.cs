using System.Text.RegularExpressions;

namespace Cntryl.Portia.Consumer;

public sealed partial class DocumentationContractTests
{
    static readonly string Root = FindRoot();

    static readonly string[] DiagnosticSourceDirectories =
        ["src/Portia.Generators", "src/Portia.AspNetCore.Generators"];

    static readonly string[] DiagnosticReleaseManifests =
        ["AnalyzerReleases.Shipped.md", "AnalyzerReleases.Unshipped.md"];

    static readonly string[] Maintained =
    [
        "README.md",
        "docs/getting-started.md",
        "docs/application-setup.md",
        "docs/projectors-and-reactors.md",
        "docs/cassie-projections.md",
        "docs/validation-authority.md",
        "docs/request-context.md",
        "docs/request-pipeline.md",
        "docs/observability.md",
        "docs/native-aot.md",
        "docs/scope.md",
        "docs/design-decisions.md"
    ];

    [Fact]
    public void ShouldExposeLeaseLifetimeWithoutFencingProtocolGivenWorkloadContracts()
    {
        // Arrange
        var contextType = typeof(WorkloadContext);

        // Act
        var fencingToken = contextType.GetProperty("FencingToken");
        var exportedTypes = contextType.Assembly.GetExportedTypes();
        var runParameters = typeof(IPartitionWorkload).GetMethod(nameof(IPartitionWorkload.RunAsync))!
            .GetParameters().Select(parameter => parameter.ParameterType);

        // Assert
        Assert.Null(fencingToken);
        Assert.DoesNotContain(exportedTypes, type => type.Name.Contains("Fencing", StringComparison.Ordinal));
        Assert.Equal([typeof(string), typeof(CancellationToken)], runParameters);
    }

    [Fact]
    public void ShouldHaveValidLocalLinksGivenMaintainedMarkdown()
    {
        // Arrange
        var missing = new List<string>();

        // Act
        foreach (var relative in Maintained)
        {
            var source = File.ReadAllText(Path.Combine(Root, relative));

            foreach (Match match in MarkdownLink().Matches(source))
            {
                var target = match.Groups[1].Value;

                if (target.StartsWith("http", StringComparison.OrdinalIgnoreCase) || target.StartsWith('#'))
                {
                    continue;
                }


                var path = target.Split('#')[0];

                if (!File.Exists(Path.GetFullPath(path, Path.GetDirectoryName(Path.Combine(Root, relative))!)))
                {
                    missing.Add($"{relative} links to missing file '{target}'.");
                }
            }
        }

        // Assert
        Assert.Empty(missing);
    }

    [Fact]
    public void ShouldListEveryCompilerDiagnosticGivenAnalyzerManifests()
    {
        // Arrange
        var declared = DiagnosticSourceDirectories
            .SelectMany(directory => Directory.EnumerateFiles(Path.Combine(Root, directory), "*.cs",
                SearchOption.AllDirectories))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}",
                StringComparison.Ordinal))
            .SelectMany(path => DiagnosticId().Matches(File.ReadAllText(path)).Select(match => match.Value))
            .ToHashSet(StringComparer.Ordinal);

        // Act
        var documented = DiagnosticSourceDirectories
            .SelectMany(directory => DiagnosticReleaseManifests.Select(file => Path.Combine(Root, directory, file)))
            .SelectMany(path => DiagnosticId().Matches(File.ReadAllText(path)))
            .Select(match => match.Value).ToHashSet(StringComparer.Ordinal);

        // Assert
        Assert.Subset(documented, declared);
    }

    [Fact]
    public void ShouldRejectLegacyContractsGivenMaintainedDocumentation()
    {
        // Arrange
        var paths = Maintained.Select(path => Path.Combine(Root, path)).ToArray();

        // Act
        var text = string.Join('\n', paths.Select(path => File.ReadAllText(path)));

        // Assert
        Assert.DoesNotContain(".AddWorker()", text, StringComparison.Ordinal);
        Assert.DoesNotContain("EventSchema.For", text, StringComparison.Ordinal);
        Assert.DoesNotContain("DeserializeRequest", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Fitz 0.1.2", text, StringComparison.Ordinal);
        Assert.DoesNotContain("AOT/trim analyzers are not enabled", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("reactors must dispatch", text, StringComparison.OrdinalIgnoreCase);

        // Portia.Fitz bundles FitzEventStore, FitzKvProjectionStore, and FitzKvCheckpointStore, so
        // documentation that still promises durable persistence as future work sends an application
        // to build an adapter it already has.
        Assert.DoesNotContain("until official adapters arrive", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("no database adapter is bundled today", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ShouldContainPublicSafetyContractsGivenGeneratedXml()
    {
        // Arrange
        (Type Contract, string[] Members)[] expected =
        [
            (typeof(ProjectionConcurrencyException), ["T:Cntryl.Portia.ProjectionConcurrencyException"]),
            (typeof(FleetRunOptions),
            [
                "T:Cntryl.Portia.FleetPartitionTerminationTimeoutException",
                "P:Cntryl.Portia.FleetRunOptions.PartitionStopTimeout"
            ]),
            (typeof(ProjectionStoreConformance),
            [
                "T:Cntryl.Portia.Testing.ProjectionStoreConformance",
                "T:Cntryl.Portia.Testing.ReactionDeduplicationConformance",
                "T:Cntryl.Portia.Testing.ConformanceViolationException",
                "T:Cntryl.Portia.Testing.IWorkloadCoordinatorConformanceProbe",
                "T:Cntryl.Portia.Testing.IWorkloadCoordinatorConformanceWorker",
                "T:Cntryl.Portia.Testing.WorkloadCoordinatorConformance"
            ])
        ];

        // Act
        var documentation = expected.Select(item => (item.Members, Xml: File.ReadAllText(
            Path.ChangeExtension(item.Contract.Assembly.Location, ".xml")))).ToArray();

        // Assert
        foreach (var (members, xml) in documentation)
        {
            foreach (var member in members)
                Assert.Contains($"name=\"{member}\"", xml, StringComparison.Ordinal);
        }
    }

    static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Portia.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Could not locate the Portia repository root.");
    }

    [GeneratedRegex(@"\[[^\]]+\]\(([^)]+)\)")]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"PORTIA\d{3}")]
    private static partial Regex DiagnosticId();
}
