
namespace Cntryl.Portia;

/// <summary>Checks qualification failures that must produce an unsuccessful command exit.</summary>
public sealed class PatternScaleQualificationTests
{
    /// <summary>Probe timeouts are fatal before and after recovery.</summary>
    [Theory]
    [InlineData("wakeup", 1)]
    [InlineData("wakeup.after_recovery", 2)]
    public void ShouldRejectFailedProbeGivenQualificationPhase(string phase, int failures)
    {
        // Arrange
        IReadOnlyDictionary<string, int> outcomes = new Dictionary<string, int> { ["timed_out"] = failures };

        // Act
        var exception = Record.Exception(() => PatternScaleQualification.RequireAllProbesHandled(phase, 3, outcomes));

        // Assert
        Assert.Contains(phase, Assert.IsType<InvalidOperationException>(exception).Message, StringComparison.Ordinal);
    }

    /// <summary>Every workload must be ready after ownership changes.</summary>
    [Fact]
    public void ShouldRejectIncompleteRecoveryGivenMissingReadyWorkloads()
    {
        // Arrange
        const bool recovered = false;

        // Act
        var exception = Record.Exception(() => PatternScaleQualification.RequireRecovery(recovered, 4, 5));

        // Assert
        Assert.Contains("4/5", Assert.IsType<InvalidOperationException>(exception).Message, StringComparison.Ordinal);
    }

    /// <summary>A fully handled probe phase can complete.</summary>
    [Fact]
    public void ShouldAcceptCompleteProbePhaseGivenNoFailures()
    {
        // Arrange
        IReadOnlyDictionary<string, int> outcomes = new Dictionary<string, int>();

        // Act
        var exception = Record.Exception(() => PatternScaleQualification.RequireAllProbesHandled("wakeup", 3, outcomes));

        // Assert
        Assert.Null(exception);
    }

    /// <summary>Each worker must supply its own peak and limit evidence.</summary>
    [Theory]
    [InlineData(0, true, 1)]
    [InlineData(483183821, true, 1)]
    [InlineData(483183820, false, 1)]
    [InlineData(483183820, true, 2)]
    public void ShouldRejectInsufficientMemoryEvidenceGivenQualification(long peak, bool verified, int workers)
    {
        // Arrange
        (long PeakBytes, bool LimitsVerified)[] readings = [(peak, verified)];

        // Act
        var exception = Record.Exception(() => PatternScaleQualification.RequireMemoryHeadroom(readings, workers));

        // Assert
        Assert.Contains("512 MiB", Assert.IsType<InvalidOperationException>(exception).Message, StringComparison.Ordinal);
    }

    /// <summary>Invalid combinations must fail before provisioning the fleet.</summary>
    [Theory]
    [InlineData("--qualify --smoke")]
    [InlineData("--qualify --areas 1")]
    [InlineData("--qualify --quota 5")]
    [InlineData("--containers")]
    [InlineData("--containers --workers 2 --endpoint ws://localhost:4090/ws")]
    [InlineData("--workers 1 --kill-worker")]
    [InlineData("--smoke --restart-broker")]
    [InlineData("--smoke --workers 2 --restart-broker --endpoint ws://localhost:4090/ws")]
    [InlineData("--smoke --workers 2 --kill-worker --restart-broker --prior-worker prior.dll --victim 0")]
    [InlineData("--workers 0")]
    [InlineData("--samples 0")]
    [InlineData("--startup 0")]
    [InlineData("--probe 0")]
    [InlineData("--areas 999")]
    [InlineData("--smoke --workers 2 --kill-worker --victim 1")]
    public void ShouldRejectOptionsGivenSkippedOrInvalidPhase(string command)
    {
        // Arrange
        var arguments = command.Split(' ');

        // Act
        var exception = Record.Exception(() => PatternScaleOptions.Parse(arguments));

        // Assert
        Assert.IsType<ArgumentException>(exception);
    }

    /// <summary>Either build can be selected as the old owner in a two-worker handoff.</summary>
    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    public void ShouldSelectHandoffDirectionGivenTwoWorkerBuilds(string victim)
    {
        // Arrange
        var assembly = typeof(PatternScaleOptions).Assembly.Location;
        string[] arguments = ["--smoke", "--workers", "2", "--kill-worker", "--prior-worker", assembly, "--victim", victim];

        // Act
        var options = PatternScaleOptions.Parse(arguments);

        // Assert
        var description = System.Text.Json.JsonSerializer.SerializeToElement(options.Describe());
        Assert.Equal(assembly, description.GetProperty("PriorWorkerAssembly").GetString());
        Assert.Equal(victim, description.GetProperty("Victim").GetRawText());
    }

    /// <summary>Record the exact tuning used by the resource-limited containers.</summary>
    [Fact]
    public void ShouldReportWorkerEnvironmentGivenContainerQualification()
    {
        // Arrange
        var options = PatternScaleOptions.Parse(["--qualify"]);

        // Act
        var description = System.Text.Json.JsonSerializer.SerializeToElement(options.Describe());

        // Assert
        Assert.True(description.TryGetProperty("workerEnvironment", out var environment));
        Assert.Equal(["DOTNET_GCConserveMemory=9", "DOTNET_GCHighMemPercent=0x46", "MALLOC_ARENA_MAX=2"],
            environment.EnumerateArray().Select(item => item.GetString()));
    }

    /// <summary>Small smoke runs can also exercise real containers and takeover.</summary>
    [Fact]
    public void ShouldAllowContainerSmokeGivenExplicitWorkerAndRecoveryOptions()
    {
        // Arrange
        string[] arguments = ["--smoke", "--containers", "--workers", "2", "--kill-worker"];

        // Act
        var options = PatternScaleOptions.Parse(arguments);

        // Assert
        Assert.True(options.Containers);
        Assert.Equal(2, options.Workers);
        Assert.True(options.KillWorker);
    }

    /// <summary>A broker restart can be measured on a fleet that uses the dedicated broker.</summary>
    [Fact]
    public void ShouldAllowBrokerRestartGivenFleetOnDedicatedBroker()
    {
        // Arrange
        string[] arguments = ["--smoke", "--workers", "2", "--restart-broker"];

        // Act
        var options = PatternScaleOptions.Parse(arguments);

        // Assert
        Assert.True(options.RestartBroker);
        Assert.False(options.KillWorker);
    }
}
