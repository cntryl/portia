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
        Assert.InRange(filtered.EventBodyBytes, 1, full.EventBodyBytes / 2);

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

    /// <summary>Commits one command outcome per operation when a reactor per area dispatches commands.</summary>
    [Fact]
    public async Task ShouldCommitEveryCommandOutcomeOnceGivenConstrainedStartupBurst()
    {
        // Arrange
        const int commandReactors = 40;
        const int commandOutcomes = 10_000;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var ct = deadline.Token;
        var directShape = new ScaleShape(Guid.NewGuid().ToString("N"), 215, 258, 40, 1);
        var commandShape = directShape with { Run = Guid.NewGuid().ToString("N") };
        var broker = await ScaleBroker.EnsureAsync(ct);

        // Act
        var direct = await PatternScaleFleet.QualifyInstallationAsync(directShape, broker.Endpoint, 10_000, 512, null, ct);
        var commands = await PatternScaleFleet.QualifyInstallationAsync(commandShape, broker.Endpoint, 10_000, 512, null, ct,
            commandReactors: commandReactors);

        // Assert
        Assert.Equal(118_250, direct.VerifiedWritesAndEffects);
        Assert.Equal(0, direct.VerifiedCommandOutcomes);
        Assert.Equal(0, direct.Commands.Count);
        Assert.Equal(118_250 - commandOutcomes, commands.VerifiedWritesAndEffects);
        Assert.Equal(commandOutcomes, commands.VerifiedCommandOutcomes);
        Assert.Equal(commandOutcomes, commands.Commands.Count);

        foreach (var (name, installed) in new[] { ("Direct effects", direct), ("Command effects", commands) })
        {
            Assert.Equal(473, installed.Ready);
            Assert.Equal(118_250, installed.Handled);
            Assert.True(installed.LimitsVerified);
            Assert.InRange(installed.PeakMemoryBytes, 1, 512L * 1024 * 1024 - 1);
            Assert.Equal(0, installed.LeaseLosses);
            Assert.Empty(installed.ProcessorErrors);
            Assert.True(installed.ReactorCheckpointCommits >= 258);
            Assert.True(installed.ProjectorCheckpointCommits >= 215);
            TestContext.Current.TestOutputHelper!.WriteLine(
                $"{name}: emission {installed.Emit.TotalSeconds:F2}s, launch to durable tail {installed.CatchUp.TotalSeconds:F2}s, " +
                $"peak {installed.PeakMemoryBytes / 1_048_576.0:F1} MiB, command commits {installed.VerifiedCommandOutcomes:N0}, " +
                $"command completion p50/p95/p99 {installed.Commands.P50}/{installed.Commands.P95}/{installed.Commands.P99} ms, " +
                $"direct effect transactions {installed.EffectBatches:N0}, reactor checkpoint commits " +
                $"{installed.ReactorCheckpointCommits:N0}, projector checkpoint commits {installed.ProjectorCheckpointCommits:N0}.");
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
