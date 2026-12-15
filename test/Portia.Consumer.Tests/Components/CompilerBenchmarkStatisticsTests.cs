using Cntryl.Portia.Compiler.Benchmarks;
using Microsoft.CodeAnalysis;

namespace Cntryl.Portia.Consumer;

public sealed class CompilerBenchmarkStatisticsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShouldDistinguishChangedDiagnosticsGivenTheSameDiagnosticCount(bool changeWholeGraph)
    {
        // Arrange
        var first = new DiagnosticDescriptor("TEST001", "First", "First", "Tests", DiagnosticSeverity.Warning, true);
        var second = new DiagnosticDescriptor("TEST002", "Second", "Second", "Tests", DiagnosticSeverity.Warning, true);
        var sources = new Dictionary<string, string> { ["Generated.cs"] = "class Generated;" };
        Diagnostic[] original = [Diagnostic.Create(first, Location.None)];
        Diagnostic[] changed = [Diagnostic.Create(second, Location.None)];

        // Act
        var baseline = BenchmarkCase.ApplicationSnapshot(sources, original, original, "edit");
        var candidate = BenchmarkCase.ApplicationSnapshot(sources, changeWholeGraph ? original : changed,
            changeWholeGraph ? changed : original, "edit");

        // Assert
        Assert.Equal(baseline.Diagnostics, candidate.Diagnostics);
        Assert.NotEqual(baseline.OutputHash, candidate.OutputHash);
    }

    [Fact]
    public void ShouldResampleWholeProcessPairsGivenPercentileRatio()
    {
        // Arrange
        (double[] Baseline, double[] Candidate)[] pairs =
        [
            ([10, 10], [5, 5]),
            ([100, 100], [80, 80])
        ];

        // Act
        var comparison = Campaign.CompareRatio(pairs, .95);

        // Assert
        Assert.Equal(100, comparison.Baseline);
        Assert.Equal(80, comparison.Candidate);
        Assert.Equal(.8, comparison.Ratio);
        Assert.Equal(.5, comparison.Lower);
        Assert.Equal(.8, comparison.Upper);
    }

    [Fact]
    public void ShouldLeaveRatioUnavailableGivenZeroBaseline()
    {
        // Arrange
        (double[] Baseline, double[] Candidate)[] pairs = [([0, 0], [1, 1])];

        // Act
        var comparison = Campaign.CompareRatio(pairs, .5);

        // Assert
        Assert.Null(comparison.Ratio);
        Assert.Null(comparison.Lower);
        Assert.Null(comparison.Upper);
    }
}
