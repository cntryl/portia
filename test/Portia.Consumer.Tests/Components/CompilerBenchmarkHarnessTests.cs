using Cntryl.Portia.Compiler.Benchmarks;

namespace Cntryl.Portia.Consumer;

public sealed class CompilerBenchmarkHarnessTests
{
    [Theory]
    [InlineData("command-boundaries-conditional", 0)]
    [InlineData("command-boundaries-conditional-findings", 50)]
    public async Task ShouldExerciseConditionalSavesGivenCommandBoundaryWorkload(string workload, int findings)
    {
        // Arrange
        var scenario = new CaseSpec("analyzers", workload, nameof(ApplicationBoundaryAnalyzer));
        var ct = TestContext.Current.CancellationToken;

        // Act
        var sample = await BenchmarkCase.MeasureAsync(scenario, "minimal", 0, ct: ct);

        // Assert
        Assert.Contains(scenario, CaseSpec.All());
        Assert.Equal(findings, sample.Evidence.Diagnostics);
    }

    [Fact]
    public void ShouldRejectDifferentAnalyzerAssemblyGivenCalibrationWithIdenticalHarness()
    {
        // Arrange
        var sample = new Sample("analyzers/all/active", "minimal", 0, 1, 1, 0, 0, 0, 0,
            new Evidence("same", 0, 0, 1, "same finding"));
        var baseline = new WorkerReport(Campaign.Format, sample.Case, sample.Size, 0, "none", 1, "fixture", "harness",
            "runtime", "roslyn", "os", "arch", new Dictionary<string, string>
            {
                ["harness-il"] = "same",
                ["fixture-references"] = "same",
                ["System.Text.Json.SourceGeneration"] = "same",
                ["Portia.Generators"] = "original"
            }, [sample]);
        var candidate = baseline with
        {
            ProcessId = 2,
            Assemblies = new Dictionary<string, string>(baseline.Assemblies) { ["Portia.Generators"] = "changed" }
        };
        var pair = new[]
        {
            new WorkerResult(0, "baseline", "base.dll", 1, baseline, null),
            new WorkerResult(0, "candidate", "candidate.dll", 1, candidate, null)
        };

        // Act
        var exception = Record.Exception(() => Campaign.Compare(pair, calibration: true));

        // Assert
        Assert.Contains("A/A calibration", Assert.IsType<InvalidOperationException>(exception).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public void ShouldFlagP95AsDiagnosticGivenCampaignWithoutSufficientCaseComparison(
        bool complete,
        bool hasCaseComparison,
        bool expected
    )
    {
        // Arrange
        const string scenario = "analyzers/all/active";
        Comparison[] comparisons = [new(hasCaseComparison ? scenario : "another case", "p95-ms", 0, 0, 0, 1, "within-margin")];

        // Act
        var diagnosticOnly = Campaign.P95IsDiagnosticOnly(scenario, complete, comparisons);

        // Assert
        Assert.Equal(expected, diagnosticOnly);
    }

    [Fact]
    public void ShouldRejectDifferentWarmupGivenPairedWorkerReports()
    {
        // Arrange
        var sample = new Sample("probe/all/body", "minimal", 0, 1, 1, 0, 0, 0, 0,
            new Evidence("same", 1, 1, 0, "probe"));
        var baseline = new WorkerReport(Campaign.Format, sample.Case, sample.Size, 0, "none", 1, "fixture", "harness",
            "runtime", "roslyn", "os", "arch", new Dictionary<string, string>
            {
                ["harness-il"] = "same",
                ["fixture-references"] = "same",
                ["System.Text.Json.SourceGeneration"] = "same"
            }, [sample]);
        var candidate = baseline with { Warmup = 1, WarmupSize = "minimal", ProcessId = 2 };
        var pairs = new[]
        {
            new WorkerResult(0, "baseline", "base.dll", 1, baseline, null),
            new WorkerResult(0, "candidate", "candidate.dll", 1, candidate, null)
        };

        // Act
        var exception = Record.Exception(() => Campaign.Compare(pairs));

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
    }

    [Fact]
    public void ShouldActivateDiagnosticGeneratorsGivenInvalidComponentAndMetadata()
    {
        // Arrange
        Action verify = GeneratorChecks.Verify;

        // Act
        var exception = Record.Exception(verify);

        // Assert
        Assert.Null(exception);
    }

    [Fact]
    public async Task ShouldCountWorkerThreadAllocationGivenAsynchronousOperation()
    {
        // Arrange
        using var operation = new BenchmarkCase(async () =>
        {
            var buffer = await Task.Run(() => new byte[1024 * 1024]);
            GC.KeepAlive(buffer);
        }, () => Task.FromResult(new Evidence("verified", 0, 0, 0, "allocation probe")));

        // Act
        var sample = await BenchmarkCase.MeasurePreparedAsync(operation, new CaseSpec("probe", "async"), "minimal", 0);

        // Assert
        Assert.True(sample.AllocatedBytes >= 1024 * 1024);
    }

    [Fact]
    public async Task ShouldRejectSecondExecutionGivenPreparedIndependentCase()
    {
        // Arrange
        using var operation = await BenchmarkCase.PrepareAsync(new CaseSpec("generators", "body"), "minimal", TestContext.Current.CancellationToken);
        await operation.ExecuteAsync();

        // Act
        var exception = await Record.ExceptionAsync(() => operation.ExecuteAsync().AsTask());

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
    }

    [Theory]
    [InlineData("split")]
    [InlineData("rename")]
    public async Task ShouldRouteRealDiagnosticsGivenProjectFixAll(string fix)
    {
        // Arrange
        var spec = new CaseSpec("fixes", "fix-all", fix);

        // Act
        var sample = await BenchmarkCase.MeasureAsync(spec, "minimal", 0, ct: TestContext.Current.CancellationToken);

        // Assert
        Assert.True(sample.Evidence.Files > 0);
    }

    [Fact]
    public void ShouldRejectInvalidObservationsGivenNonfiniteComparison()
    {
        // Arrange
        var pairs = new[] { (1.0, double.NaN) };

        // Act
        var exception = Record.Exception(() => Campaign.CompareMetric("test", "ms", pairs, 1));

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
    }

    [Fact]
    public void ShouldIdentifyRegressionGivenConsistentlySlowerWorkers()
    {
        // Arrange
        var pairs = Enumerable.Repeat((100.0, 125.0), 10).ToArray();

        // Act
        var comparison = Campaign.CompareMetric("test", "ms", pairs, 1);

        // Assert
        Assert.Equal("regression", comparison.Result);
        Assert.True(comparison.Lower > comparison.Allowance);
    }

    [Fact]
    public void ShouldCoverShippedComponentsGivenBenchmarkManifest()
    {
        // Arrange
        var components = CompilerHost.Generators.Concat(CompilerHost.Analyzers).Concat(CompilerHost.Suppressors).Concat(CompilerHost.CodeFixes)
            .ToArray();

        // Act
        var exception = Record.Exception(CompilerHost.VerifyInventory);

        // Assert
        Assert.Null(exception);
        Assert.Equal(18, components.Length);
    }

    [Theory]
    [InlineData("FeatureNamespaceKeywordSuppressor", 1)]
    [InlineData("JsonCallSuppressor", 2)]
    public async Task ShouldVerifySuppressionGivenMatchingAndNonmatchingDiagnostics(string component, int suppressed)
    {
        // Arrange
        var spec = new CaseSpec("analyzers", "active", component);

        // Act
        var sample = await BenchmarkCase.MeasureAsync(spec, "minimal", 0, ct: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(suppressed * 2, sample.Evidence.Diagnostics);
    }

    [Theory]
    [InlineData("body")]
    [InlineData("metadata")]
    [InlineData("route")]
    public async Task ShouldVerifyIncrementalOutputsGivenIndependentEdit(string edit)
    {
        // Arrange
        var spec = new CaseSpec("generators", edit);

        // Act
        var sample = await BenchmarkCase.MeasureAsync(spec, "minimal", 0, ct: TestContext.Current.CancellationToken);

        // Assert
        Assert.True(sample.Evidence.Files > 0);
        Assert.NotEmpty(sample.Evidence.OutputHash);
    }

    [Theory]
    [InlineData("cold")]
    [InlineData("body")]
    public async Task ShouldVerifyPortiaOutputsGivenJsonGeneratorControl(string operation)
    {
        // Arrange
        var spec = CaseSpec.All().Single(item => item.Id == "generators/portia-only/" + operation);
        using var benchmark = await BenchmarkCase.PrepareAsync(spec, "minimal", TestContext.Current.CancellationToken);
        await benchmark.ExecuteAsync();

        // Act
        var evidence = await benchmark.VerifyAsync();

        // Assert
        Assert.True(evidence.Files > 0);
        Assert.Contains("System.Text.Json disabled", evidence.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("split")]
    [InlineData("rename")]
    [InlineData("namespace")]
    [InlineData("version")]
    public async Task ShouldCompileCorrectedConsumerGivenCompleteCodeFix(string fix)
    {
        // Arrange
        var spec = new CaseSpec("fixes", "complete", fix);

        // Act
        var sample = await BenchmarkCase.MeasureAsync(spec, "minimal", 0, ct: TestContext.Current.CancellationToken);

        // Assert
        Assert.True(sample.Evidence.Files > 0);
    }

    [Fact]
    public void ShouldPreserveUnchangedSyntaxTreesGivenIncrementalEdit()
    {
        // Arrange
        var fixture = CompilerFixture.Create("minimal");
        var old = fixture.Compilation.SyntaxTrees.ToArray();

        // Act
        var changed = fixture.Edit("body").Compilation.SyntaxTrees.ToArray();

        // Assert
        Assert.Equal(1, old.Zip(changed).Count(pair => !ReferenceEquals(pair.First, pair.Second)));
    }

    [Fact]
    public void ShouldRejectSkippedGeneratorGivenIncompleteRun()
    {
        // Arrange
        var expected = new[] { "Registration", "Http" };

        // Act
        var exception = Record.Exception(() => Verification.Coverage(expected, ["Registration"]));

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
    }

    [Fact]
    public void ShouldRejectMissingActionGivenFastEmptyDiscovery()
    {
        // Arrange
        var expected = new[] { "Portia.MakeProcessorPartial" };

        // Act
        var exception = Record.Exception(() => Verification.Actions(expected, []));

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
    }

    [Fact]
    public void ShouldRejectStaleOutputGivenContractEdit()
    {
        // Arrange
        var before = new Dictionary<string, string> { ["metadata"] = "old" };

        // Act
        var exception = Record.Exception(() => Verification.Changes(before, before, ["metadata"]));

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
    }

    [Fact]
    public void ShouldRejectUnrelatedOutputChangesGivenLocalEdit()
    {
        // Arrange
        var before = new Dictionary<string, string> { ["metadata"] = "old", ["binding"] = "stable" };
        var after = new Dictionary<string, string> { ["metadata"] = "new", ["binding"] = "changed" };

        // Act
        var exception = Record.Exception(() => Verification.Changes(before, after, ["metadata"]));

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
    }
}
