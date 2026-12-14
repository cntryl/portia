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

    /// <summary>A stalled KV request must not keep the membership callback from starting.</summary>
    [Fact]
    public async Task ShouldBoundHintExchangeGivenUnresponsiveKv()
    {
        // Arrange
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(64, clock);
        gate.Register(["events"]);
        var kv = new StalledClient();
        var hints = new FitzAdmissionHints(kv, gate, clock);
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with { WorkerId = "worker" };
        var ct = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act
        var run = new SingleWorkerMembership().RunAsync(options, (observer, token) =>
            hints.RunAsync(options, observer, (_, _) =>
            {
                _ = started.TrySetResult();
                return Task.CompletedTask;
            }, token), ct);
        clock.Advance(TimeSpan.FromSeconds(2));
        var failure = await Record.ExceptionAsync(() => started.Task.WaitAsync(TimeSpan.FromSeconds(2), ct));
        kv.Release.SetResult();
        await run;

        // Assert
        Assert.Null(failure);
        Assert.True(gate.Observe(["events"]).Single().Fallback);
    }

    /// <summary>Revalidate the peer incarnation if a membership changes during the batch read.</summary>
    [Fact]
    public async Task ShouldDiscardSupersededHintGivenPeerRejoinsDuringRead()
    {
        // Arrange
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(64, clock);
        gate.Register(["events"]);
        var now = clock.GetUtcNow();
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with { WorkerId = "worker" };
        var local = new LeaseListItem("lease://portia/members/worker", "self", 1, now, options.LeaseTtl, 0);
        var peer = local with { Route = "lease://portia/members/peer", OwnerId = "peer" };
        await using var inventory = new Inventory(local, peer);
        var old = new AdmissionHint(1, options.MembershipSelector, peer.Route, 1, now, now, new() { ["events"] = 1 });
        var bytes = JsonSerializer.SerializeToUtf8Bytes(old, FitzJsonContext.Default.AdmissionHint);
        var kv = new StalledClient { Results = [new KvFound(bytes)] };
        var hints = new FitzAdmissionHints(kv, gate, clock);

        // Act
        var run = hints.RunAsync(options, inventory, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);
        inventory.Peer = peer with { HolderIncarnation = 2 };
        kv.Release.SetResult();
        await run;

        // Assert
        Assert.Equal(4, gate.Targets()["events"]);
    }

    sealed class Inventory(LeaseListItem local, LeaseListItem peer) : ILeaseInventoryObserver
    {
        internal LeaseListItem Peer { get; set; } = peer;
        public bool IsReady => true;
        public IReadOnlyDictionary<string, LeaseListItem> View => new Dictionary<string, LeaseListItem>
        {
            [local.Route] = local,
            [Peer.Route] = Peer
        };
        public IAsyncEnumerable<LeaseInventoryUpdate> Updates => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class StalledClient : IKvClient
    {
        internal IReadOnlyList<KvGetResult> Results { get; init; } = [];
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<KvGetResult>> GetBatchAsync(
            IReadOnlyList<KvGetBatchRequest> requests,
            CancellationToken ct = default
        )
        {
            await Release.Task;
            return Results;
        }

        public Task<IKvTransaction> BeginAsync(string route, KvMode mode = KvMode.ReadWrite, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<KvSubscription> SubscribeAsync(string pattern, CancellationToken ct = default)
            => throw new NotSupportedException();
    }
}
