using System.IO.Compression;
using Cntryl.Portia.Compiler.Benchmarks;

namespace Cntryl.Portia.Consumer;

public sealed class CompilerSdkQualificationTests
{
    [Fact]
    public async Task ShouldAccountForSdkChildGivenDelegatedCgroup()
    {
        // Arrange
        var delegated = Environment.GetEnvironmentVariable("PORTIA_COMPILER_TEST_CGROUP");
        Assert.SkipUnless(HostMonitor.LinuxArm64Vm && delegated is not null,
            "The SDK accounting smoke test requires a delegated Linux Arm64 cgroup.");
        var ct = TestContext.Current.CancellationToken;

        // Act
        var observation = await SdkBuildCgroup.RunAsync(delegated!, Environment.CurrentDirectory, ["--info"], ct);

        // Assert
        Assert.Contains(".NET SDK", Assert.IsType<SdkBuildCommand>(observation.Command).Log, StringComparison.Ordinal);
        Assert.Contains(observation.Host.Observations, sample => sample.Interval.WorkerCpuMilliseconds > 0);
    }

    [Fact]
    public void ShouldReadCpuAndThrottleCountersGivenExtendedCgroupStatistics()
    {
        // Arrange
        string[] rows = ["usage_usec 13000", "user_usec 10000", "system_usec 3000", "nr_periods 12", "throttled_usec 720"];

        // Act
        var reading = SdkBuildCgroup.ParseCpuStatistics(rows);

        // Assert
        Assert.Equal(13, reading.CpuMilliseconds);
        Assert.Equal(720, reading.ThrottledMicroseconds);
    }

    [Theory]
    [InlineData("usage_usec -1", "throttled_usec 0")]
    [InlineData("usage_usec 100", "throttled_usec invalid")]
    [InlineData("system_usec 100", "throttled_usec 0")]
    public void ShouldRejectInvalidCgroupStatisticsGivenUnverifiableCpuAccounting(string first, string second)
    {
        // Arrange
        string[] rows = [first, second];

        // Act
        var exception = Record.Exception(() => SdkBuildCgroup.ParseCpuStatistics(rows));

        // Assert
        Assert.Contains("cpu.stat", Assert.IsType<InvalidOperationException>(exception).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldRejectCgroupGivenAncestorCpuQuota()
    {
        // Arrange
        using var scratch = new ScratchDirectory();
        var ancestor = Path.Combine(scratch.Path, "ancestor");
        var delegated = Path.Combine(ancestor, "delegated");
        Directory.CreateDirectory(delegated);
        var quota = Path.Combine(ancestor, "cpu.max");
        File.WriteAllText(quota, "200000 100000");
        File.WriteAllText(Path.Combine(delegated, "cpu.max"), "max 100000");
        File.WriteAllText(Path.Combine(delegated, "cgroup.controllers"), "cpu");

        // Act
        var exception = Record.Exception(() => SdkBuildCgroup.ValidateParent(delegated));

        // Assert
        Assert.Contains(quota, Assert.IsType<InvalidOperationException>(exception).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShouldRequireIdenticalPackageEntriesOutsideAnalyzerGivenCandidateChange(bool editProps)
    {
        // Arrange
        using var scratch = new ScratchDirectory();
        var baseline = Path.Combine(scratch.Path, "baseline.nupkg");
        var candidate = Path.Combine(scratch.Path, "candidate.nupkg");
        CreatePackage(baseline, "before", "<Project />");
        CreatePackage(candidate, "after", editProps ? "<Project>changed</Project>" : "<Project />");
        (string Baseline, string Candidate) hashes = default;

        // Act
        var exception = Record.Exception(() => hashes = SdkBuildCampaign.CompareAnalyzerPackages(baseline, candidate));

        // Assert
        if (editProps)
        {
            Assert.Contains("entries must match", Assert.IsType<InvalidOperationException>(exception).Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(exception);
            Assert.NotEqual(hashes.Baseline, hashes.Candidate);
        }
    }

    [Fact]
    public void ShouldRejectStaleAnalyzerGivenRestoredPackageWithMatchingArchiveMetadata()
    {
        // Arrange
        using var scratch = new ScratchDirectory();
        var package = Path.Combine(scratch.Path, "packages", "cntryl.portia.analyzers", "0.24.5", "analyzers", "dotnet", "cs");
        Directory.CreateDirectory(package);
        File.WriteAllText(Path.Combine(package, "Portia.Generators.dll"), "stale assembly");
        var archiveHash = CompilerHost.Hash("pinned assembly");

        // Act
        var exception = Record.Exception(() => SdkBuildCampaign.VerifyRestoredAnalyzer(scratch.Path, "0.24.5", archiveHash));

        // Assert
        Assert.Contains("Restored analyzer does not match the pinned archive",
            Assert.IsType<InvalidOperationException>(exception).Message, StringComparison.Ordinal);
    }

    static void CreatePackage(string path, string analyzer, string props)
    {
        using var package = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteEntry("analyzers/dotnet/cs/Portia.Generators.dll", analyzer);
        WriteEntry("buildTransitive/Cntryl.Portia.Analyzers.props", props);

        void WriteEntry(string name, string content)
        {
            using var writer = new StreamWriter(package.CreateEntry(name).Open());
            writer.Write(content);
        }
    }

    sealed class ScratchDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("portia-sdk-test-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
