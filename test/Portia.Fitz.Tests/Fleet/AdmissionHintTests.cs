using System.Text;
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

    /// <summary>Large worker inventories use a bounded, worker-specific peer sample.</summary>
    [Fact]
    public async Task ShouldBoundPeerReadsGivenLargeFleetMembership()
    {
        // Arrange
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(4, clock);
        gate.Register(["events"]);
        var now = clock.GetUtcNow();
        var baseOptions = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30));
        var firstOptions = baseOptions with { WorkerId = "worker-a" };
        var secondOptions = baseOptions with { WorkerId = "worker-b" };
        var local = new LeaseListItem("lease://portia/members/worker-a", "self-a", 1, now, firstOptions.LeaseTtl, 0);
        var secondLocal = new LeaseListItem("lease://portia/members/worker-b", "self-b", 1, now,
            secondOptions.LeaseTtl, 0);
        var peers = Enumerable.Range(0, 300).Select(index => new LeaseListItem(
            $"lease://portia/members/peer-{index}", $"peer-{index}", 1, now, firstOptions.LeaseTtl, 0)).ToArray();
        await using var inventory = new ManyMemberInventory([local, secondLocal, .. peers]);
        var firstClient = new BatchSizedClient(128, FitzLimits.MaxFrameSize);
        var secondClient = new BatchSizedClient(128, FitzLimits.MaxFrameSize);
        var firstHints = new FitzAdmissionHints(firstClient, gate, clock);
        var secondGate = new WorkerAdmission(4, clock);
        secondGate.Register(["events"]);
        var secondHints = new FitzAdmissionHints(secondClient, secondGate, clock);

        // Act
        await firstHints.RunAsync(firstOptions, inventory, (_, _) => Task.CompletedTask,
            TestContext.Current.CancellationToken);
        await secondHints.RunAsync(secondOptions, inventory, (_, _) => Task.CompletedTask,
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(128, firstClient.BatchSizes.Sum());
        Assert.Equal(128, secondClient.BatchSizes.Sum());
        Assert.All(firstClient.BatchSizes, size => Assert.InRange(size, 1, 128));
        Assert.All(secondClient.BatchSizes, size => Assert.InRange(size, 1, 128));
        Assert.Equal(128, firstClient.BatchKeys.SelectMany(keys => keys).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(128, secondClient.BatchKeys.SelectMany(keys => keys).Distinct(StringComparer.Ordinal).Count());
        Assert.False(firstClient.BatchKeys.SelectMany(keys => keys).ToHashSet(StringComparer.Ordinal)
            .SetEquals(secondClient.BatchKeys.SelectMany(keys => keys)));
        Assert.All(firstClient.BatchFrameBytes, bytes => Assert.True(bytes <= FitzLimits.MaxFrameSize));
        Assert.All(secondClient.BatchFrameBytes, bytes => Assert.True(bytes <= FitzLimits.MaxFrameSize));
    }

    /// <summary>Peer records fit the response frame even when several lookup keys fit the request.</summary>
    [Fact]
    public async Task ShouldFitPeerReadsGivenConfiguredFrameLimit()
    {
        // Arrange
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(4, clock);
        gate.Register(["events"]);
        var now = clock.GetUtcNow();
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with { WorkerId = "worker" };
        var local = new LeaseListItem("lease://portia/members/worker", "self", 1, now, options.LeaseTtl, 0);
        var peers = Enumerable.Range(0, 40).Select(index => new LeaseListItem(
            $"lease://portia/members/peer-{index}", $"peer-{index}", 1, now, options.LeaseTtl, 0)).ToArray();
        await using var inventory = new ManyMemberInventory([local, .. peers]);
        var frameSize = 512;
        var client = new BatchSizedClient(128, frameSize)
        {
            Records = peers.ToDictionary(peer => peer.Route, peer => JsonSerializer.SerializeToUtf8Bytes(
                new AdmissionHint(1, options.MembershipSelector, peer.Route, peer.HolderIncarnation,
                    peer.AcquiredAt, now, new() { ["events"] = 1 }), FitzJsonContext.Default.AdmissionHint))
        };
        var hints = new FitzAdmissionHints(client, gate, clock, frameSize);

        // Act
        await hints.RunAsync(options, inventory, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, gate.Targets()["events"]);
        Assert.Equal(40, client.BatchSizes.Sum());
        Assert.All(client.BatchSizes, size => Assert.Equal(1, size));
        Assert.All(client.BatchFrameBytes, bytes => Assert.True(bytes <= frameSize));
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

    sealed class ManyMemberInventory(LeaseListItem[] members) : ILeaseInventoryObserver
    {
        public bool IsReady => true;
        public IReadOnlyDictionary<string, LeaseListItem> View => members.ToDictionary(member => member.Route);
        public IAsyncEnumerable<LeaseInventoryUpdate> Updates => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class BatchSizedClient(int maximumBatchSize, int frameSize) : IKvClient
    {
        public IReadOnlyDictionary<string, byte[]> Records { get; init; } = new Dictionary<string, byte[]>();
        public List<int> BatchSizes { get; } = [];
        public List<int> BatchFrameBytes { get; } = [];
        public List<string[]> BatchKeys { get; } = [];

        public Task<IReadOnlyList<KvGetResult>> GetBatchAsync(
            IReadOnlyList<KvGetBatchRequest> requests,
            CancellationToken ct = default
        )
        {
            ct.ThrowIfCancellationRequested();
            BatchSizes.Add(requests.Count);
            BatchFrameBytes.Add(FitzOperationalFrames.BatchHeaderBytes + requests.Sum(FitzOperationalFrames.BatchItemBytes));
            BatchKeys.Add(requests.Select(request => Encoding.UTF8.GetString(request.Key.Span)).ToArray());
            var records = BatchKeys[^1].Select(key => Records.GetValueOrDefault(key)).ToArray();
            var replyBytes = FitzOperationalFrames.BatchHeaderBytes + records.Sum(record => 5 + (record?.Length ?? 0));

            return requests.Count > maximumBatchSize || BatchFrameBytes[^1] > frameSize || replyBytes > frameSize
                ? Task.FromException<IReadOnlyList<KvGetResult>>(
                    new InvalidOperationException("KV batch exceeds the frame budget."))
                : Task.FromResult<IReadOnlyList<KvGetResult>>(
                    records.Select<byte[]?, KvGetResult>(record => record is null ? KvNotFound.Instance : new KvFound(record)).ToArray());
        }

        public Task<IKvTransaction> BeginAsync(
            string route,
            KvMode mode = KvMode.ReadWrite,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<KvSubscription> SubscribeAsync(string pattern, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
