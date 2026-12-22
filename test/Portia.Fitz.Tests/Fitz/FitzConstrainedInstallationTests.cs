namespace Cntryl.Portia;

/// <summary>Qualifies application startup at the processor and route counts of a large installation.</summary>
[Trait("Category", "FleetQualification")]
public sealed class FitzConstrainedInstallationTests
{
    /// <summary>Filters a sparse mixed installation without changing the durable outcomes.</summary>
    [Fact]
    public async Task ShouldReduceTransferredPayloadGivenMixedConstrainedInstallation()
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(8));
        var ct = deadline.Token;
        var fullShape = new ScaleShape(Guid.NewGuid().ToString("N"), 215, 258, 40, 1);
        var filteredShape = fullShape with { Run = Guid.NewGuid().ToString("N") };
        var broker = await ScaleBroker.EnsureAsync(ct);

        // Act
        var full = await PatternScaleFleet.QualifyInstallationAsync(fullShape, broker.Endpoint, 10_000, 512, null, ct,
            InstallationReadMode.Full);
        var filtered = await PatternScaleFleet.QualifyInstallationAsync(filteredShape, broker.Endpoint, 10_000, 512, null, ct,
            InstallationReadMode.Filtered);

        // Assert
        Assert.Equal(0, full.FilteredReads);
        Assert.True(filtered.FilteredReads > 0);
        Assert.InRange(filtered.EventBodyBytes, 1, full.EventBodyBytes - 1);

        foreach (var (name, installed) in new[] { ("Full replay", full), ("Filtered replay", filtered) })
        {
            Assert.Equal(512, installed.Routes);
            Assert.Equal(473, installed.Ready);
            Assert.Equal(23_650, installed.VerifiedWritesAndEffects);
            Assert.Equal(installed.VerifiedWritesAndEffects, installed.Handled);
            Assert.True(installed.LimitsVerified);
            Assert.InRange(installed.PeakMemoryBytes, 1, 512L * 1024 * 1024 - 1);
            Assert.Equal(0, installed.LeaseLosses);
            Assert.Empty(installed.ProcessorErrors);
            TestContext.Current.TestOutputHelper!.WriteLine(
                $"{name} received {installed.EventBodyBytes:N0} event-body bytes across {installed.FilteredReads:N0} filtered reads. " +
                $"Emission took {installed.Emit.TotalSeconds:F2}s and startup through durable catch-up took {installed.CatchUp.TotalSeconds:F2}s. " +
                $"Peak worker memory was {installed.PeakMemoryBytes / 1_048_576.0:F1} MiB.");
        }
    }

    /// <summary>A constrained worker settles a large installation while hosting the application routes.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(8)]
    [InlineData(24)]
    public async Task ShouldSettleInstallationGivenHundredsOfProcessorsAndRoutes(int? maximumConcurrentPasses)
    {
        // Arrange
        const int reactorEffects = 64_500;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(8));
        var ct = deadline.Token;
        var shape = new ScaleShape(Guid.NewGuid().ToString("N"), 215, 258, 40, 1);
        var broker = await ScaleBroker.EnsureAsync(ct);

        // Act
        var installed = await PatternScaleFleet.QualifyInstallationAsync(shape, broker.Endpoint, 10_000, 512, maximumConcurrentPasses, ct);

        // Assert
        Assert.Equal(512, installed.Routes);
        Assert.Equal(473, installed.Ready);
        Assert.Equal(118_250, installed.VerifiedWritesAndEffects);
        Assert.Equal(installed.VerifiedWritesAndEffects, installed.Handled);
        Assert.InRange(installed.EffectBatches, shape.Reactors, reactorEffects - 1);
        Assert.InRange(installed.PeakMemoryBytes, 1, 512L * 1024 * 1024 - 1);
        Assert.True(installed.LimitsVerified);
        Assert.Equal(0, installed.LeaseLosses);
        Assert.Empty(installed.ProcessorErrors);
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"10,000 installation events committed in {installed.Emit.TotalSeconds:F2}s. " +
            $"Checkpoint catch-up in {installed.CatchUp.TotalSeconds:F2}s with {installed.PeakMemoryBytes / 1_048_576.0:F1} MiB peak. " +
            $"{reactorEffects:N0} reactor effects committed in {installed.EffectBatches:N0} buffered transactions.");
    }
}
