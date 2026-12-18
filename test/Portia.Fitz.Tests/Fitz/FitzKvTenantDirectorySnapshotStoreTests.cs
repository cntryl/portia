using System.Collections;

namespace Cntryl.Portia;

/// <summary>Checks conditional tenant snapshot persistence.</summary>
public sealed class FitzKvTenantDirectorySnapshotStoreTests
{
    /// <summary>A large tenant roster is persisted as values that fit comfortably within Fitz frames.</summary>
    [Fact]
    public async Task ShouldBoundSnapshotValuesGivenLargeTenantRoster()
    {
        // Arrange
        var kv = new FakeKvClient();
        var store = new FitzKvTenantDirectorySnapshotStore(kv, "kv://global/tenants/snapshots");
        var pattern = EventStreamPattern.ForPattern("global", "tenants", "registry");
        var tenants = Enumerable.Range(0, 50_000)
            .Select(index => new TenantId($"tenant-{index:D8}-abcdefghijklmnop"))
            .ToArray();
        List<int> writtenValueSizes = [];
        kv.BeforePut = (_, _, value) =>
        {
            writtenValueSizes.Add(value.Length);
            return ValueTask.CompletedTask;
        };
        var snapshot = new TenantDirectorySnapshot(new EventCursor("large-roster"), tenants);

        // Act
        var saved = await store.TrySaveAsync(pattern, null, snapshot, TestContext.Current.CancellationToken);
        var loaded = await store.LoadAsync(pattern, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(saved);
        Assert.Equal(snapshot.Cursor, loaded!.Cursor);
        Assert.Equal(tenants, loaded.ActiveTenants);
        Assert.True(writtenValueSizes.Count > 1);
        Assert.All(writtenValueSizes, size => Assert.InRange(size, 1, 64 * 1024));
    }

    /// <summary>The store writes a completed chunk before traversing the rest of a large roster.</summary>
    [Fact]
    public async Task ShouldStreamRosterChunksGivenLargeTenantSnapshot()
    {
        // Arrange
        var kv = new FakeKvClient();
        var store = new FitzKvTenantDirectorySnapshotStore(kv, "kv://global/tenants/snapshots");
        var pattern = EventStreamPattern.ForPattern("global", "tenants", "registry");
        var tenants = new CountingTenantList(5000);
        var tenantsReadAtFirstPut = 0;
        kv.BeforePut = (_, _, _) =>
        {
            if (tenantsReadAtFirstPut == 0)
                tenantsReadAtFirstPut = tenants.ReadCount;

            return ValueTask.CompletedTask;
        };
        var snapshot = new TenantDirectorySnapshot(new EventCursor("streamed-roster"), tenants);

        // Act
        var saved = await store.TrySaveAsync(pattern, null, snapshot, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(saved);
        Assert.InRange(tenantsReadAtFirstPut, 1, tenants.Count - 1);
    }

    /// <summary>A smaller Fitz frame lowers each snapshot value while preserving the full roster.</summary>
    [Fact]
    public async Task ShouldRespectConfiguredFrameGivenLargeTenantRoster()
    {
        // Arrange
        const int frameSize = 2048;
        var kv = new FakeKvClient();
        var store = new FitzKvTenantDirectorySnapshotStore(kv, "kv://global/tenants/snapshots", frameSize);
        var pattern = EventStreamPattern.ForPattern("global", "tenants", "registry");
        var tenants = Enumerable.Range(0, 3000)
            .Select(index => new TenantId($"tenant-{index:D8}-abcdefghijklmnop"))
            .Append(new TenantId(new string('"', 200)))
            .OrderBy(tenant => tenant.Value, StringComparer.Ordinal)
            .ToArray();
        List<int> writtenValueSizes = [];
        kv.BeforePut = (_, _, value) =>
        {
            writtenValueSizes.Add(value.Length);
            return ValueTask.CompletedTask;
        };
        var snapshot = new TenantDirectorySnapshot(new EventCursor("small-frame"), tenants);

        // Act
        var saved = await store.TrySaveAsync(pattern, null, snapshot, TestContext.Current.CancellationToken);
        var loaded = await store.LoadAsync(pattern, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(saved);
        Assert.Equal(tenants, loaded!.ActiveTenants);
        Assert.True(writtenValueSizes.Count > 1);
        Assert.All(writtenValueSizes, size => Assert.InRange(size, 1, frameSize));
    }

    /// <summary>A failed chunk write cannot publish a cursor for a partially written roster.</summary>
    [Fact]
    public async Task ShouldPreserveCommittedRosterGivenChunkWriteFailure()
    {
        // Arrange
        const int frameSize = 2048;
        var kv = new FakeKvClient();
        var store = new FitzKvTenantDirectorySnapshotStore(kv, "kv://global/tenants/snapshots", frameSize);
        var pattern = EventStreamPattern.ForPattern("global", "tenants", "registry");
        var previous = new TenantDirectorySnapshot(new EventCursor("previous"), [new TenantId("acme")]);
        var previousSaved = await store.TrySaveAsync(pattern, null, previous, TestContext.Current.CancellationToken);
        var writes = 0;
        kv.BeforePut = (_, _, _) =>
        {
            if (Interlocked.Increment(ref writes) == 2)
                throw new IOException("second roster chunk refused");

            return ValueTask.CompletedTask;
        };
        var next = new TenantDirectorySnapshot(new EventCursor("next"), Enumerable.Range(0, 3000)
            .Select(index => new TenantId($"tenant-{index:D8}-abcdefghijklmnop")).ToArray());

        // Act
        var failure = await Record.ExceptionAsync(async () =>
            await store.TrySaveAsync(pattern, previous.Cursor, next, TestContext.Current.CancellationToken));
        var loaded = await store.LoadAsync(pattern, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(previousSaved);
        Assert.IsType<IOException>(failure);
        Assert.Equal(previous.Cursor, loaded!.Cursor);
        Assert.Equal(previous.ActiveTenants, loaded.ActiveTenants);
        Assert.Equal(1, kv.Transactions.Last(transaction => transaction.Mode == KvMode.ReadWrite).Rollbacks);
    }

    /// <summary>Chunks no longer referenced by a committed roster are deleted in the same transaction.</summary>
    [Fact]
    public async Task ShouldDeleteOldChunksGivenSmallerRoster()
    {
        // Arrange
        const int frameSize = 2048;
        var kv = new FakeKvClient();
        var store = new FitzKvTenantDirectorySnapshotStore(kv, "kv://global/tenants/snapshots", frameSize);
        var pattern = EventStreamPattern.ForPattern("global", "tenants", "registry");
        var large = new TenantDirectorySnapshot(new EventCursor("large"), Enumerable.Range(0, 3000)
            .Select(index => new TenantId($"tenant-{index:D8}-abcdefghijklmnop")).ToArray());
        var largeSaved = await store.TrySaveAsync(pattern, null, large, TestContext.Current.CancellationToken);
        var chunksBeforeShrink = kv.Committed.Keys.Count(key => key.StartsWith(
            "tenant-directory-snapshot-v1/chunk/", StringComparison.Ordinal));

        // Act
        var smallSaved = await store.TrySaveAsync(pattern, large.Cursor,
            new TenantDirectorySnapshot(new EventCursor("small"), [new TenantId("acme")]),
            TestContext.Current.CancellationToken);
        var chunksAfterShrink = kv.Committed.Keys.Count(key => key.StartsWith(
            "tenant-directory-snapshot-v1/chunk/", StringComparison.Ordinal));

        // Assert
        Assert.True(largeSaved);
        Assert.True(smallSaved);
        Assert.True(chunksBeforeShrink > 1);
        Assert.Equal(1, chunksAfterShrink);
    }

    /// <summary>Snapshots from an unsupported single-value format are rejected explicitly.</summary>
    [Fact]
    public async Task ShouldRejectUnsupportedSnapshotFormatGivenLegacyRosterValue()
    {
        // Arrange
        var kv = new FakeKvClient();
        var store = new FitzKvTenantDirectorySnapshotStore(kv, "kv://global/tenants/snapshots");
        var pattern = EventStreamPattern.ForPattern("global", "tenants", "registry");
        kv.Committed["tenant-directory-snapshot-v1"] = """{"cursor":"1","tenants":["acme"]}"""u8.ToArray();

        // Act
        var failure = await Record.ExceptionAsync(async () =>
            await store.LoadAsync(pattern, TestContext.Current.CancellationToken));

        // Assert
        Assert.IsType<InvalidDataException>(failure);
    }

    /// <summary>A stale writer is refused before its oversized roster is encoded.</summary>
    [Fact]
    public async Task ShouldReturnStaleGivenOversizedSnapshotFromOutdatedWriter()
    {
        // Arrange
        const int frameSize = 512;
        var kv = new FakeKvClient();
        var store = new FitzKvTenantDirectorySnapshotStore(kv, "kv://global/tenants/snapshots", frameSize);
        var pattern = EventStreamPattern.ForPattern("global", "tenants", "registry");
        var current = new TenantDirectorySnapshot(new EventCursor("current"), [new TenantId("acme")]);
        var currentSaved = await store.TrySaveAsync(pattern, null, current, TestContext.Current.CancellationToken);
        var oversized = new TenantDirectorySnapshot(new EventCursor("stale-large"),
            [new TenantId(new string('"', 500))]);
        bool? saved = null;

        // Act
        var failure = await Record.ExceptionAsync(async () =>
            saved = await store.TrySaveAsync(pattern, new EventCursor("stale"), oversized,
                TestContext.Current.CancellationToken));

        // Assert
        Assert.True(currentSaved);
        Assert.Null(failure);
        Assert.False(saved);
    }

    /// <summary>An older worker cannot replace a newer roster, and patterns remain isolated.</summary>
    [Fact]
    public async Task ShouldKeepNewerRosterGivenStaleWriterWhenSaving()
    {
        // Arrange
        var kv = new FakeKvClient();
        var store = new FitzKvTenantDirectorySnapshotStore(kv, "kv://global/tenants/snapshots");
        var pattern = EventStreamPattern.ForPattern("global", "tenants", "registry");
        var other = EventStreamPattern.ForPattern("global", "tenants", "other");
        var first = new TenantDirectorySnapshot(new EventCursor("1"), [new TenantId("acme")]);
        var second = new TenantDirectorySnapshot(new EventCursor("2"), [new TenantId("beta")]);

        // Act
        var firstSaved = await store.TrySaveAsync(pattern, null, first, TestContext.Current.CancellationToken);
        var firstDurability = kv.LastTransaction.Durability;
        var secondSaved = await store.TrySaveAsync(pattern, first.Cursor, second, TestContext.Current.CancellationToken);
        var secondDurability = kv.LastTransaction.Durability;
        var staleSaved = await store.TrySaveAsync(pattern, first.Cursor, first, TestContext.Current.CancellationToken);
        var loaded = await store.LoadAsync(pattern, TestContext.Current.CancellationToken);
        var activeTenants = (await store.LoadAsync(pattern, TestContext.Current.CancellationToken))!.ActiveTenants;
        _ = await store.LoadAsync(other, TestContext.Current.CancellationToken);
        var isolatedRoutes = kv.Transactions[0].Route != kv.Transactions[^1].Route;
        _ = await store.LoadAsync(pattern, TestContext.Current.CancellationToken);
        await using var held = await kv.BeginAsync(kv.LastTransaction.Route,
            ct: TestContext.Current.CancellationToken);
        var savedWhileHeld = await store.TrySaveAsync(pattern, second.Cursor,
            new TenantDirectorySnapshot(new EventCursor("3"), [new TenantId("gamma")]),
            TestContext.Current.CancellationToken);

        // Assert
        Assert.True(firstSaved);
        Assert.Equal(KvDurability.Buffered, firstDurability);
        Assert.True(secondSaved);
        Assert.Equal(KvDurability.Buffered, secondDurability);
        Assert.False(staleSaved);
        Assert.Equal(second.Cursor, loaded!.Cursor);
        Assert.Equal([new TenantId("beta")], activeTenants);
        Assert.True(isolatedRoutes);
        Assert.False(savedWhileHeld);
    }

    sealed class CountingTenantList(int count) : IReadOnlyList<TenantId>
    {
        int _readCount;

        public int Count { get; } = count;

        public int ReadCount => Volatile.Read(ref _readCount);

        public TenantId this[int index]
        {
            get
            {
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count);
                _ = Interlocked.Increment(ref _readCount);
                return new TenantId($"tenant-{index:D8}-abcdefghijklmnop");
            }
        }

        public IEnumerator<TenantId> GetEnumerator()
        {
            for (var index = 0; index < Count; index++)
                yield return this[index];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
