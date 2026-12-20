using System.Globalization;
using System.Text;

namespace Cntryl.Portia;

/// <summary>Qualifies publication of independently replayed Fitz KV generations.</summary>
[Collection(FitzBrokerCollectionDefinition.Name)]
[Trait("Category", "BrokerIntegration")]
public sealed class FitzProjectionVersionTests(FitzBrokerFixture broker)
{
    /// <summary>An empty source can publish the initial compatible projection.</summary>
    [Fact]
    public async Task ShouldPublishInitialVersionGivenEmptySource()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await broker.CreateClientAsync();
        var pattern = EventStreamPattern.ForPattern("versioned-" + Uuid.CreateVersion4(), "orders");
        var identity = new ProjectorIdentity("orders", pattern).ForVersion(1);
        var repository = new VersionedOrdersRepository(client.Kv, identity);
        var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()));
        var runner = new ProjectorRunner(events);

        // Act
        var checkpoint = await runner.RunAsync(Bind(repository), ProjectionCheckpoint.Start, ct: ct);

        // Assert
        Assert.Equal(ProjectionCheckpoint.Start, checkpoint);
        var serving = (await repository.ReadAsync(ct)).Value;
        Assert.Equal(identity.Checkpoint, serving.Identity);
        Assert.Null(serving.Value);
    }

    /// <summary>Readers continue to serve the predecessor during replay and pin its rows through activation.</summary>
    [Fact]
    public async Task ShouldPinPredecessorGivenOverlappingPublication()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await broker.CreateClientAsync();
        await using var readClient = await broker.CreateClientAsync();
        var pattern = EventStreamPattern.ForPattern("versioned-" + Uuid.CreateVersion4(), "orders");
        var definition = new ProjectorIdentity("orders", pattern);
        var v1 = definition.ForVersion(1);
        var v2 = definition.ForVersion(1, generation: 2);
        var current = new VersionedOrdersRepository(client.Kv, v1);
        var candidate = new VersionedOrdersRepository(client.Kv, v2, adjustment: 10);
        var reader = new VersionedOrdersRepository(readClient.Kv, v1);
        var incompatible = new VersionedOrdersRepository(readClient.Kv, definition.ForVersion(2, generation: 3));
        var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueChanged>(1, "test.value.changed")));
        await events.AppendAsync(new EventStreamAddress(pattern.Realm, "orders", "one"), 0,
            [DomainEventSeed.Attach(new ValueChanged(7), Uuid.CreateVersion4(), 1)], ct);
        var runner = new ProjectorRunner(events);
        var checkpoint = await runner.RunAsync(Bind(current), ProjectionCheckpoint.Start, ct: ct);
        var owner = new ProjectionVersionOwner();
        await ((IVersionedProjectionStore)candidate).PrepareVersionAsync(v2.Checkpoint, 2, owner, events, ct);
        var whilePreparing = (await reader.ReadAsync(ct)).Value;
        var wrongShape = await incompatible.ReadAsync(ct);
        var pinned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var overlapping = reader.ReadAsync(ct, async token =>
        {
            pinned.SetResult();
            await release.Task.WaitAsync(token);
        }).AsTask();
        await pinned.Task.WaitAsync(ct);
        ProjectionCheckpoint replacement;

        // Act
        try
        {
            replacement = await runner.RunAsync(Bind(candidate), ProjectionCheckpoint.Start,
                new ProjectionRunOptions { VersionOwner = owner }, ct);
        }
        finally
        {
            release.SetResult();
        }

        var pinnedResult = (await overlapping).Value;
        var active = (await reader.ReadAsync(ct)).Value;
        var stale = await Record.ExceptionAsync(async () =>
        {
            await using var batch = await current.BeginAsync(new ProjectionBatchContext(v1.Checkpoint, checkpoint), ct);
        });

        // Assert
        Assert.Equal(v1.Checkpoint, whilePreparing.Identity);
        Assert.Equal("7", whilePreparing.Value);
        Assert.Equal(RequestErrorKind.Unavailable, wrongShape.Error?.Kind);
        Assert.Equal(checkpoint, replacement);
        Assert.Equal(whilePreparing, pinnedResult);
        Assert.Equal(v2.Checkpoint, active.Identity);
        Assert.Equal("17", active.Value);
        Assert.IsType<ProjectionConcurrencyException>(stale);
    }

    /// <summary>Only the current owner can write or publish a candidate after takeover.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ShouldRejectStaleCandidateGivenReplacementOwner(long generation)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await broker.CreateClientAsync();
        await using var successorClient = await broker.CreateClientAsync();
        var pattern = EventStreamPattern.ForPattern("versioned-" + Uuid.CreateVersion4(), "orders");
        var identity = new ProjectorIdentity("orders", pattern).ForVersion(1);
        var first = new VersionedOrdersRepository(client.Kv, identity);
        var replacement = identity.ForVersion(1, generation: generation);
        var successor = new VersionedOrdersRepository(successorClient.Kv, replacement);
        var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()));
        var firstOwner = new ProjectionVersionOwner();
        var nextOwner = new ProjectionVersionOwner();
        var firstVersion = (IVersionedProjectionStore)first;
        var successorVersion = (IVersionedProjectionStore)successor;
        var checkpoint = ProjectionCheckpoint.Start;
        await firstVersion.PrepareVersionAsync(identity.Checkpoint, 1, firstOwner, events, ct);

        // Act
        await successorVersion.PrepareVersionAsync(replacement.Checkpoint, generation, nextOwner, events, ct);
        var oldBatch = await Record.ExceptionAsync(async () =>
        {
            await using var batch = await first.BeginAsync(new ProjectionBatchContext(identity.Checkpoint, checkpoint), ct);
        });
        var oldActivation = await Record.ExceptionAsync(() => firstVersion.ActivateVersionAsync(checkpoint, true, ct).AsTask());
        await successorVersion.ActivateVersionAsync(checkpoint, true, ct);

        // Assert
        Assert.IsType<ProjectionConcurrencyException>(oldBatch);
        Assert.IsType<ProjectionConcurrencyException>(oldActivation);
        Assert.Equal(replacement.Checkpoint, (await successor.ReadAsync(ct)).Value.Identity);
    }

    /// <summary>Matching offsets from a replaced source cannot authorize a new generation.</summary>
    [Fact]
    public async Task ShouldPreserveActiveGivenDifferentSourceAtSameOffset()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await broker.CreateClientAsync();
        var pattern = EventStreamPattern.ForPattern("versioned-" + Uuid.CreateVersion4(), "orders");
        var stream = new EventStreamAddress(pattern.Realm, "orders", "one");
        var original = new InMemoryEventStore();
        var restored = new InMemoryEventStore();
        await original.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(7), Uuid.CreateVersion4(), 1)], ct);
        await restored.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(11), Uuid.CreateVersion4(), 1)], ct);
        var record = (await restored.ReadRecordAsync(stream, 0, ct))!;
        var replacement = new RestoredSource(original, record);
        var declaration = new ProjectorIdentity("orders", pattern);
        var current = new VersionedOrdersRepository(client.Kv, declaration.ForVersion(1));
        var candidate = new VersionedOrdersRepository(client.Kv, declaration.ForVersion(1, generation: 2));
        var before = await new ProjectorRunner(original).RunAsync(Bind(current), ProjectionCheckpoint.Start, ct: ct);

        // Act
        var failure = await Record.ExceptionAsync(() =>
            new ProjectorRunner(replacement).RunAsync(Bind(candidate), ProjectionCheckpoint.Start, ct: ct).AsTask());

        // Assert
        Assert.Equal(before.Cursor, await replacement.CaptureRebuildTargetAsync(pattern, ct));
        Assert.Contains("retained replay source", Assert.IsType<InvalidOperationException>(failure).Message, StringComparison.Ordinal);
        var serving = (await current.ReadAsync(ct)).Value;
        Assert.Equal(current.Declaration.Checkpoint, serving.Identity);
        Assert.Equal("7", serving.Value);
    }

    /// <summary>A prepared build confirms its captured source target before resuming replay.</summary>
    [Fact]
    public async Task ShouldKeepCandidateAtStartGivenReplacedSourceAfterPreparation()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await broker.CreateClientAsync();
        var pattern = EventStreamPattern.ForPattern("versioned-" + Uuid.CreateVersion4(), "orders");
        var stream = new EventStreamAddress(pattern.Realm, "orders", "one");
        var original = new InMemoryEventStore();
        var restored = new InMemoryEventStore();
        await original.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(7), Uuid.CreateVersion4(), 1)], ct);
        await restored.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(11), Uuid.CreateVersion4(), 1)], ct);
        var replacement = new RestoredSource(original, (await restored.ReadRecordAsync(stream, 0, ct))!);
        var identity = new ProjectorIdentity("orders", pattern).ForVersion(1);
        var candidate = new VersionedOrdersRepository(client.Kv, identity);
        var version = (IVersionedProjectionStore)candidate;
        var owner = new ProjectionVersionOwner();
        await version.PrepareVersionAsync(identity.Checkpoint, 1, owner, original, ct);

        // Act
        var failure = await Record.ExceptionAsync(() =>
            new ProjectorRunner(replacement).RunAsync(Bind(candidate), ProjectionCheckpoint.Start,
                new ProjectionRunOptions { VersionOwner = owner }, ct).AsTask());

        // Assert
        Assert.Equal(ProjectionCheckpoint.Start, await candidate.LoadCheckpointAsync(identity.Checkpoint, ct));
        Assert.Contains("retained replay source", Assert.IsType<InvalidOperationException>(failure).Message, StringComparison.Ordinal);
    }

    /// <summary>A durable resource fence governs writes even if the publication record still names the predecessor.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRecoverTakeoverGivenInterruptedManifestCommit(bool commitManifest)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await broker.CreateClientAsync();
        await using var nextClient = await broker.CreateClientAsync();
        var pattern = EventStreamPattern.ForPattern("versioned-" + Uuid.CreateVersion4(), "orders");
        var identity = new ProjectorIdentity("orders", pattern).ForVersion(1);
        var first = new VersionedOrdersRepository(client.Kv, identity);
        var manifestRoute = FitzKvCheckpoints.VersionRoute(VersionedOrdersRepository.Route, identity.Checkpoint);
        var next = new VersionedOrdersRepository(new InterruptManifestCommit(nextClient.Kv, manifestRoute, commitManifest), identity);
        var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()));
        var firstOwner = new ProjectionVersionOwner();
        var nextOwner = new ProjectionVersionOwner();
        var firstVersion = (IVersionedProjectionStore)first;
        var nextVersion = (IVersionedProjectionStore)next;
        var checkpoint = ProjectionCheckpoint.Start;
        await firstVersion.PrepareVersionAsync(identity.Checkpoint, 1, firstOwner, events, ct);

        // Act
        var interrupted = await Record.ExceptionAsync(() =>
            nextVersion.PrepareVersionAsync(identity.Checkpoint, 1, nextOwner, events, ct).AsTask());
        var oldWrite = await Record.ExceptionAsync(async () =>
        {
            await using var batch = await first.BeginAsync(new ProjectionBatchContext(identity.Checkpoint, checkpoint), ct);
        });
        var oldActivation = await Record.ExceptionAsync(() =>
            firstVersion.ActivateVersionAsync(checkpoint, true, ct).AsTask());
        await nextVersion.PrepareVersionAsync(identity.Checkpoint, 1, nextOwner, events, ct);
        await nextVersion.ActivateVersionAsync(checkpoint, true, ct);

        // Assert
        Assert.Equal("Manifest commit interrupted.", Assert.IsType<IOException>(interrupted).Message);
        Assert.IsType<ProjectionConcurrencyException>(oldWrite);
        Assert.IsType<ProjectionConcurrencyException>(oldActivation);
        Assert.Equal(identity.Checkpoint, (await next.ReadAsync(ct)).Value.Identity);
    }

    /// <summary>A retry can recognize the exact publication even if its original owner lost the response.</summary>
    [Fact]
    public async Task ShouldRecognizeDurablePublicationGivenUnconfirmedLocalResult()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await broker.CreateClientAsync();
        var pattern = EventStreamPattern.ForPattern("versioned-" + Uuid.CreateVersion4(), "orders");
        var identity = new ProjectorIdentity("orders", pattern).ForVersion(1);
        var first = new VersionedOrdersRepository(client.Kv, identity);
        var retry = new VersionedOrdersRepository(client.Kv, identity);
        var source = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()));
        var owner = new ProjectionVersionOwner();
        var firstVersion = (IVersionedProjectionStore)first;
        var retryVersion = (IVersionedProjectionStore)retry;
        var checkpoint = ProjectionCheckpoint.Start;
        await firstVersion.PrepareVersionAsync(identity.Checkpoint, 1, owner, source, ct);
        await retryVersion.PrepareVersionAsync(identity.Checkpoint, 1, owner, source, ct);
        await firstVersion.ActivateVersionAsync(checkpoint, true, ct);

        // Act
        await retryVersion.ActivateVersionAsync(checkpoint, true, ct);

        // Assert
        Assert.Equal(identity.Checkpoint, (await retry.ReadAsync(ct)).Value.Identity);
    }

    static Projector Bind(VersionedOrdersRepository repository) =>
        ProjectorDispatch<VersionedOrdersProjector>.Create(new VersionedOrdersProjector(repository), repository,
            repository.Declaration.Checkpoint);

    internal interface IVersionedOrdersWriter
    {
        Task StageAsync(ProjectionWriteBatch batch, int amount, CancellationToken ct);
    }

    sealed class VersionedOrdersRepository(IKvClient kv, ProjectorIdentity identity, int adjustment = 0)
        : FitzKvProjectionStore(kv, Route, identity), IVersionedOrdersWriter
    {
        internal const string Route = "kv://portia/state/versioned-orders";
        static readonly ReadOnlyMemory<byte> Key = "balance"u8.ToArray();

        internal ProjectorIdentity Declaration { get; } = identity;

        public Task StageAsync(ProjectionWriteBatch batch, int amount, CancellationToken ct) =>
            GetBatchTransaction(batch).PutAsync(Key,
                Encoding.UTF8.GetBytes((amount + adjustment).ToString(CultureInfo.InvariantCulture)), ct);

        internal ValueTask<Result<PinnedBalance>> ReadAsync(CancellationToken ct, Func<CancellationToken, Task>? wait = null) =>
            ReadServingAsync<PinnedBalance>(Declaration.Checkpoint, async (transaction, pinned, token) =>
            {
                if (wait is not null)
                    await wait(token);

                var result = await transaction.GetAsync(Key, token);
                return new PinnedBalance(pinned, result is KvFound found ? Encoding.UTF8.GetString(found.Value.Span) : null);
            }, ct);
    }

    internal sealed class VersionedOrdersProjector(IVersionedOrdersWriter store) : IProjectorHandler<ValueChanged>
    {
        public async ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct)
        {
            await store.StageAsync(context.Batch, context.Trigger.Value, ct);
            return Result.Success;
        }
    }

    sealed class RestoredSource(InMemoryEventStore original, DomainEventRecord record) : IDomainEventReader, IProjectionRebuildSource
    {
        readonly IProjectionRebuildSource _original = original;

        public ValueTask<DomainEventRecord?> ReadRecordAsync(EventStreamAddress stream, ulong offset, CancellationToken ct) =>
            stream == record.Stream && offset == record.ResourceOffset
                ? ValueTask.FromResult<DomainEventRecord?>(record)
                : original.ReadRecordAsync(stream, offset, ct);

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamAddress stream, ulong fromOffset, CancellationToken ct) =>
            original.ReadAsync(stream, fromOffset, ct);

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamPattern pattern, EventCursor cursor, CancellationToken ct) =>
            original.ReadAsync(pattern, cursor, ct);

        public int Compare(EventStreamPattern pattern, EventCursor left, EventCursor right) => _original.Compare(pattern, left, right);

        public ValueTask<EventCursor> CaptureRebuildTargetAsync(EventStreamPattern pattern, CancellationToken ct) =>
            _original.CaptureRebuildTargetAsync(pattern, ct);

        public async ValueTask<DomainEventPosition?> ReadRebuildTargetAsync(
            EventStreamPattern pattern,
            EventCursor target,
            CancellationToken ct
        )
        {
            var evidence = await _original.ReadRebuildTargetAsync(pattern, target, ct);
            return evidence is { } position && position.Stream == record.Stream && position.Offset == record.ResourceOffset
                ? DomainEventPosition.FromRecord(record)
                : evidence;
        }
    }

    sealed class InterruptManifestCommit(IKvClient inner, string manifestRoute, bool commitManifest) : IKvClient
    {
        int _interrupted;

        public async Task<IKvTransaction> BeginAsync(string route, KvMode mode = KvMode.ReadWrite, CancellationToken ct = default)
        {
            var transaction = await inner.BeginAsync(route, mode, ct);
            return route == manifestRoute && mode == KvMode.ReadWrite && Interlocked.Exchange(ref _interrupted, 1) == 0
                ? new InterruptedTransaction(transaction, commitManifest)
                : transaction;
        }

        public Task<IReadOnlyList<KvGetResult>> GetBatchAsync(IReadOnlyList<KvGetBatchRequest> requests, CancellationToken ct = default) =>
            inner.GetBatchAsync(requests, ct);

        public Task<KvSubscription> SubscribeAsync(string pattern, CancellationToken ct = default) =>
            inner.SubscribeAsync(pattern, ct);
    }

    sealed class InterruptedTransaction(IKvTransaction inner, bool commitManifest) : IKvTransaction
    {
        public string Route => inner.Route;

        public Task<KvGetResult> GetAsync(ReadOnlyMemory<byte> key, CancellationToken ct = default) => inner.GetAsync(key, ct);

        public Task PutAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value, CancellationToken ct = default) =>
            inner.PutAsync(key, value, ct);

        public Task InsertAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task DeleteAsync(ReadOnlyMemory<byte> key, CancellationToken ct = default) => throw new NotSupportedException();

        public Task DeleteRangeAsync(ReadOnlyMemory<byte> startKey, ReadOnlyMemory<byte> endKey, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<KvScanResult> ScanAsync(KvScanQuery query, CancellationToken ct = default) => throw new NotSupportedException();

        public async Task CommitAsync(KvDurability durability, CancellationToken ct = default)
        {
            if (commitManifest)
                await inner.CommitAsync(durability, ct);

            throw new IOException("Manifest commit interrupted.");
        }

        public Task RollbackAsync(CancellationToken ct = default) => inner.RollbackAsync(ct);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    sealed record PinnedBalance(CheckpointIdentity Identity, string? Value);
}
