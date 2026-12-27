using System.Text.RegularExpressions;

namespace Cntryl.Portia;

/// <summary>Verifies the installable Portia skills as a release and routing package.</summary>
public sealed class SkillContractTests
{
    /// <summary>Every installed skill declares valid, stable metadata.</summary>
    [Fact]
    public void ShouldHaveValidInstalledMetadataGivenEverySkill()
    {
        // Arrange
        var root = RepositoryRoot();
        var skillFiles = Directory.GetFiles(Path.Combine(root, "skills"), "SKILL.md",
            SearchOption.AllDirectories);

        // Act
        var invalid = skillFiles.Select(path => (Path: path, Metadata: ReadMetadata(path)))
            .Where(entry => !IsValidMetadata(entry.Path, entry.Metadata))
            .Select(entry => Path.GetRelativePath(root, entry.Path))
            .ToArray();

        // Assert
        Assert.NotEmpty(skillFiles);
        Assert.Empty(invalid);
    }

    /// <summary>Local skill references resolve after installation.</summary>
    [Fact]
    public void ShouldResolveLocalReferencesGivenEverySkill()
    {
        // Arrange
        var root = RepositoryRoot();
        var skillFiles = Directory.GetFiles(Path.Combine(root, "skills"), "SKILL.md",
            SearchOption.AllDirectories);

        // Act
        var missing = skillFiles.SelectMany(path =>
            MarkdownLinks(path).Select(link => (Source: path, Link: link))
                .Where(entry => !entry.Link.Contains("://", StringComparison.Ordinal) &&
                    !File.Exists(Path.GetFullPath(entry.Link, Path.GetDirectoryName(entry.Source)!))))
            .Select(entry => $"{Path.GetRelativePath(root, entry.Source)} -> {entry.Link}")
            .ToArray();

        // Assert
        Assert.Empty(missing);
    }

    /// <summary>Installed skills never route consumers to the moving source branch.</summary>
    [Fact]
    public void ShouldReferencePinnedSourceGivenEverySkill()
    {
        // Arrange
        var root = RepositoryRoot();
        var skillFiles = Directory.GetFiles(Path.Combine(root, "skills"), "SKILL.md",
            SearchOption.AllDirectories);

        // Act
        var movingReferences = skillFiles
            .Where(path => File.ReadAllText(path).Contains("/blob/main/",
                StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(root, path))
            .ToArray();

        // Assert
        Assert.Empty(movingReferences);
    }

    /// <summary>The router and installation guide cover every installed component skill.</summary>
    [Fact]
    public void ShouldRouteEveryInstalledSkillGivenApplicationRouter()
    {
        // Arrange
        var root = RepositoryRoot();
        var skillsRoot = Path.Combine(root, "skills");
        var skillNames = Directory.GetFiles(skillsRoot, "SKILL.md", SearchOption.AllDirectories)
            .Select(path => Directory.GetParent(path)!.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var router = File.ReadAllText(Path.Combine(skillsRoot, "portia-application-design", "SKILL.md"));
        var recipes = File.ReadAllText(Path.Combine(root, "docs", "agent-recipes.md"));

        // Act
        var unrouted = skillNames.Where(name =>
            !name!.Equals("portia-application-design", StringComparison.Ordinal) &&
            !router.Contains($"`{name}`", StringComparison.Ordinal)).ToArray();
        var undocumented = skillNames.Where(name => !recipes.Contains(name!, StringComparison.Ordinal))
            .ToArray();

        // Assert
        Assert.NotEmpty(skillNames);
        Assert.Empty(unrouted);
        Assert.Empty(undocumented);
    }

    /// <summary>The router exercises the principal task and component combinations.</summary>
    [Fact]
    public void ShouldDefineRepresentativeRoutesGivenApplicationRouter()
    {
        // Arrange
        var root = RepositoryRoot();
        var router = File.ReadAllLines(Path.Combine(root, "skills", "portia-application-design", "SKILL.md"));

        // Act
        var routes = router.Count(line => line.StartsWith("| ", StringComparison.Ordinal) &&
            line.Count(character => character == '|') >= 3) - 1;

        // Assert
        Assert.True(routes >= 10, $"Expected at least 10 representative routes, found {routes}.");
    }

    /// <summary>Every component skill defines the observable evidence needed to finish its work.</summary>
    [Fact]
    public void ShouldDefineEvidenceGivenEveryComponentSkill()
    {
        // Arrange
        var root = RepositoryRoot();
        var skillFiles = Directory.GetFiles(Path.Combine(root, "skills"), "SKILL.md",
            SearchOption.AllDirectories);

        // Act
        var missingEvidence = skillFiles
            .Where(path => !Directory.GetParent(path)!.Name.Equals("portia-application-design",
                StringComparison.Ordinal))
            .Where(path => !File.ReadAllText(path).Contains("## Evidence to produce",
                StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(root, path))
            .ToArray();

        // Assert
        Assert.Empty(missingEvidence);
    }

    /// <summary>Every skill states an objective completion boundary.</summary>
    [Fact]
    public void ShouldDefineCompletionCriteriaGivenEverySkill()
    {
        // Arrange
        var root = RepositoryRoot();
        var skillFiles = Directory.GetFiles(Path.Combine(root, "skills"), "SKILL.md",
            SearchOption.AllDirectories);

        // Act
        var missingCriteria = skillFiles
            .Where(path => !File.ReadAllText(path).Contains("## Completion criteria",
                StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(root, path))
            .ToArray();

        // Assert
        Assert.Empty(missingCriteria);
    }

    /// <summary>Installed skills remain consumer-portable and omit Portia-repository-only paths.</summary>
    [Fact]
    public void ShouldRemainConsumerPortableGivenEverySkill()
    {
        // Arrange
        var root = RepositoryRoot();
        var skillFiles = Directory.GetFiles(Path.Combine(root, "skills"), "SKILL.md",
            SearchOption.AllDirectories);

        // Act
        var leaks = skillFiles.SelectMany(path =>
                RepositoryPaths(path).Select(reference =>
                    $"{Path.GetRelativePath(root, path)} -> {reference}"))
            .ToArray();

        // Assert
        Assert.Empty(leaks);
    }

    /// <summary>Every installed skill declares an explicit activation trigger in its description.</summary>
    [Fact]
    public void ShouldDeclareActivationTriggerGivenEverySkill()
    {
        // Arrange
        var root = RepositoryRoot();
        var skillFiles = Directory.GetFiles(Path.Combine(root, "skills"), "SKILL.md",
            SearchOption.AllDirectories);

        // Act
        var missingTrigger = skillFiles
            .Select(path => (Path: path, Metadata: ReadMetadata(path)))
            .Where(entry => !entry.Metadata.TryGetValue("description", out var description) ||
                !Regex.IsMatch(description, @"\bUse\s+(?:first|when|for|to)\b",
                    RegexOptions.CultureInvariant))
            .Select(entry => Path.GetRelativePath(root, entry.Path))
            .ToArray();

        // Assert
        Assert.Empty(missingTrigger);
    }

    /// <summary>The installed router explicitly combines skills for overlapping Portia work.</summary>
    /// <param name="prompt">A representative task shape.</param>
    /// <param name="skill">The required component skill.</param>
    [Theory]
    [InlineData("New invariant, aggregate root, entity, stream identity, lifecycle, or growing history",
        "portia-aggregate-design")]
    [InlineData("New or changed command, retry, refusal, expected revision, or caller outcome",
        "portia-command-design")]
    [InlineData("Scheduled reconciliation or command fan-out", "portia-command-design")]
    [InlineData("Work crossing aggregates or external participants", "portia-validation-authority")]
    [InlineData("Projection, checkpoint, rebuild, native query, or custom storage adapter",
        "portia-projector-design")]
    [InlineData("Reactor, effect delivery, lost reply, receiver replay, or multiple event handlers",
        "portia-reactor-design")]
    [InlineData("Review a diff, pull request, or production code path", "portia-code-review")]
    [InlineData("Choose unit, component, provider, or hosted test boundaries or split a test project",
        "portia-test-design")]
    [InlineData("Author, structure, fake, or run a chosen test case", "portia-test-authoring")]
    public void ShouldRouteRepresentativePromptGivenSkill(string prompt, string skill)
    {
        // Arrange
        var root = RepositoryRoot();
        var router = File.ReadAllLines(Path.Combine(root, "skills", "portia-application-design", "SKILL.md"));

        // Act
        var route = router.SingleOrDefault(line => line.Contains(prompt, StringComparison.Ordinal));

        // Assert
        Assert.NotNull(route);
        Assert.Contains($"`{skill}`", route, StringComparison.Ordinal);
    }

    /// <summary>Each installed skill remains focused enough to load and apply atomically.</summary>
    [Fact]
    public void ShouldKeepInstalledGuidanceBoundedGivenEverySkill()
    {
        // Arrange
        var root = RepositoryRoot();
        var skillFiles = Directory.GetFiles(Path.Combine(root, "skills"), "SKILL.md",
            SearchOption.AllDirectories);

        // Act
        var oversized = skillFiles.Select(path => (Path: path, Lines: File.ReadAllLines(path).Length))
            .Where(entry => entry.Lines > 180)
            .Select(entry => $"{Path.GetRelativePath(root, entry.Path)} ({entry.Lines} lines)")
            .ToArray();

        // Assert
        Assert.Empty(oversized);
    }

    static bool IsValidMetadata(string path, Dictionary<string, string> metadata)
    {
        var directoryName = Path.GetFileName(Path.GetDirectoryName(path));
        return metadata.TryGetValue("name", out var name) &&
            name.Equals(directoryName, StringComparison.Ordinal) &&
            metadata.TryGetValue("description", out var description) &&
            description.Length >= 40 &&
            metadata.TryGetValue("license", out var license) &&
            license.Equals("Apache-2.0", StringComparison.Ordinal);
    }

    static string[] MarkdownLinks(string path)
    {
        var content = File.ReadAllText(path);
        return Regex.Matches(content, @"\]\(([^)]+)\)", RegexOptions.CultureInvariant)
            .Select(match => match.Groups[1].Value.Split('#')[0])
            .Where(link => link.Length > 0 && !link.StartsWith("https://", StringComparison.Ordinal))
            .ToArray();
    }

    static string[] RepositoryPaths(string path)
    {
        var content = File.ReadAllText(path);
        return Regex.Matches(content,
                @"`((?:docs|example)/[^`\s]+|(?:src|test)/Portia[^`\s]*|CONTRIBUTING\.md|Portia\.slnx)`",
                RegexOptions.CultureInvariant)
            .Select(match => match.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    static Dictionary<string, string> ReadMetadata(string path)
    {
        var lines = File.ReadAllLines(path);

        if (lines.Length < 4 || lines[0] != "---")
        {
            return [];
        }

        var separator = Array.IndexOf(lines, "---", 1);

        if (separator < 0)
        {
            return [];
        }

        return lines.Skip(1).Take(separator - 1)
            .Select(line => line.Split(':', 2))
            .Where(parts => parts.Length == 2)
            .ToDictionary(parts => parts[0].Trim(), parts => parts[1].Trim(), StringComparer.Ordinal);
    }

    static string RepositoryRoot()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (var current = new DirectoryInfo(start); current is not null; current = current.Parent)
            {
                if (Directory.Exists(Path.Combine(current.FullName, "skills")) &&
                    File.Exists(Path.Combine(current.FullName, "Portia.slnx")))
                {
                    return current.FullName;
                }
            }
        }

        throw new InvalidOperationException("Could not locate the Portia repository root.");
    }
}
