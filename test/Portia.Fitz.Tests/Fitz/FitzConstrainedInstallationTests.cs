namespace Cntryl.Portia;

/// <summary>Qualifies application startup at the processor and route counts of a large installation.</summary>
[Trait("Category", "FleetQualification")]
public sealed class FitzConstrainedInstallationTests
{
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
