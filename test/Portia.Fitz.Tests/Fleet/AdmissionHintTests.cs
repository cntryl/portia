using System.Text.Json;

namespace Cntryl.Portia;

/// <summary>Advisory records are valid only during the observed membership incarnation.</summary>
public sealed class AdmissionHintTests
{
    /// <summary>Invalid or expired records cannot lower the local starting target.</summary>
    [Fact]
    public void ShouldIgnoreInvalidHintsGivenReusedWorkerIdentity()
    {
        // Arrange
        var now = DateTimeOffset.UnixEpoch;
        var options = new FleetRunOptions { MembershipSelector = "lease://fleet/workers/*" };
        var member = new LeaseListItem("lease://fleet/workers/a", "owner", 2, now, TimeSpan.FromSeconds(10), 0);
        var valid = new AdmissionHint(1, options.MembershipSelector, member.Route, 2, now, now, new() { ["events"] = 1 });
        var peers = new Dictionary<string, PeerTarget>();
        AdmissionHint[] invalid =
        [
            valid with { Version = 2 }, valid with { Selector = "lease://other/workers/*" },
            valid with { Incarnation = 1 }, valid with { Acquired = now.AddSeconds(-1) },
            valid with { Observed = now.AddSeconds(-3) }, valid with { Observed = now.AddSeconds(1) }
        ];

        // Act
        FitzAdmissionHints.Merge(peers, "invalid"u8, member, options, now);

        foreach (var hint in invalid)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(hint, FitzJsonContext.Default.AdmissionHint);
            FitzAdmissionHints.Merge(peers, bytes, member, options, now);
        }

        // Assert
        Assert.Empty(peers);
    }

    /// <summary>Failure to publish cannot prevent the membership callback from processing.</summary>
    [Fact]
    public async Task ShouldContinueLocallyGivenUnavailableHintStore()
    {
        // Arrange
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(64, clock);
        gate.Register(["events"]);
        var kv = new FakeKvClient { PutFailure = new IOException("unavailable") };
        var hints = new FitzAdmissionHints(kv, gate, clock);
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with { WorkerId = "worker" };
        ProcessorAdmissionStatus? sample = null;

        // Act
        await new SingleWorkerMembership().RunAsync(options, (observer, token) =>
            hints.RunAsync(options, observer, async (_, ct) =>
            {
                using var permit = await gate.EnterAsync(["events"], false, ct);
                sample = gate.Observe(["events"]).Single();
            }, token), TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(sample);
        Assert.Equal(4, sample.Target);
        Assert.True(sample.Fallback);
        Assert.Empty(kv.WriteLocks);
    }
}
