using Microsoft.CodeAnalysis.Diagnostics;

namespace Cntryl.Portia;

/// <summary>Qualifies which analyzer diagnostics are carried by the core assembly.</summary>
public sealed class LayoutAnalyzerPackagingTests
{
    /// <summary>The default analyzer assembly carries correctness rules without application layout policy.</summary>
    [Fact]
    public void ShouldExcludeLayoutDiagnosticsGivenOnlyCoreAnalyzers()
    {
        // Arrange
        var core = typeof(ApplicationBoundaryAnalyzer).Assembly;

        // Act
        var rules = core.GetTypes().Where(type => !type.IsAbstract && type.IsPublic &&
                typeof(DiagnosticAnalyzer).IsAssignableFrom(type))
            .SelectMany(type => ((DiagnosticAnalyzer)Activator.CreateInstance(type)!).SupportedDiagnostics)
            .ToArray();

        // Assert
        Assert.Contains(rules, rule => rule.Id == "PORTIA210");
        Assert.Contains(rules, rule => rule.Id == "PORTIA214");
        Assert.DoesNotContain(rules, rule => rule.Category == "PortiaStructure" || rule.Id == "PORTIA211");
    }

    /// <summary>The optional assembly owns the complete application layout rule set.</summary>
    [Fact]
    public void ShouldProvideLayoutDiagnosticsGivenOptionalAssembly()
    {
        // Arrange
        DiagnosticAnalyzer[] optional =
            [new ApplicationStructureAnalyzer(), new ApplicationLayoutBoundaryAnalyzer(), new ApplicationLayoutContractAnalyzer()];

        // Act
        var ids = optional.SelectMany(analyzer => analyzer.SupportedDiagnostics)
            .Select(rule => rule.Id).Order(StringComparer.Ordinal).ToArray();

        // Assert
        string[] expected = ["PORTIA200", "PORTIA201", "PORTIA202", "PORTIA203", "PORTIA204", "PORTIA205",
            "PORTIA206", "PORTIA207", "PORTIA209", "PORTIA211", "PORTIA213", "PORTIA215", "PORTIA216", "PORTIA217"];
        Assert.Equal(expected, ids);
    }
}
