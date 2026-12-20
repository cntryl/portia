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

    /// <summary>Readers keep the predecessor snapshot open through publication and cleanup of its rows.</summary>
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
            await using var cleanup = await client.Kv.BeginAsync(
                FitzKvCheckpoints.ProjectionRoute(VersionedOrdersRepository.Route, v1.Checkpoint), KvMode.ReadWrite, ct);
            await cleanup.DeleteAsync(VersionedOrdersRepository.Key, ct);
            await cleanup.CommitAsync(KvDurability.Sync, ct);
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

    /// <summary>An empty replay target cannot hide the replacement of history the predecessor later processed.</summary>
    [Fact]
    public async Task ShouldPreservePredecessorGivenReplacedSourceAfterEmptyCapture()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await broker.CreateClientAsync();
        var pattern = EventStreamPattern.ForPattern("versioned-" + Uuid.CreateVersion4(), "orders");
        var stream = new EventStreamAddress(pattern.Realm, "orders", "one");
        var declaration = new ProjectorIdentity("orders", pattern);
        var current = new VersionedOrdersRepository(client.Kv, declaration.ForVersion(1));
        var candidate = new VersionedOrdersRepository(client.Kv, declaration.ForVersion(1, generation: 2));
        var original = new InMemoryEventStore();
        var restored = new InMemoryEventStore();
        var liveRun = new ProjectionRunOptions { VersionOwner = new ProjectionVersionOwner() };
        var liveRunner = new ProjectorRunner(original);
        var start = await liveRunner.RunAsync(Bind(current), ProjectionCheckpoint.Start, liveRun, ct);
        var nextOwner = new ProjectionVersionOwner();
        var nextIdentity = candidate.Declaration.Checkpoint;
        await ((IVersionedProjectionStore)candidate).PrepareVersionAsync(nextIdentity, 2, nextOwner, original, ct);
        await original.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(7), Uuid.CreateVersion4(), 1)], ct);
        var liveCheckpoint = await liveRunner.RunAsync(Bind(current), start, liveRun, ct);
        await restored.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(11), Uuid.CreateVersion4(), 1)], ct);
        var replacement = new RestoredSource(original, (await restored.ReadRecordAsync(stream, 0, ct))!);

        // Act
        var failure = await Record.ExceptionAsync(() => new ProjectorRunner(replacement)
            .RunAsync(Bind(candidate), start, new ProjectionRunOptions { VersionOwner = nextOwner }, ct).AsTask());

        // Assert
        var reason = Assert.IsType<InvalidOperationException>(Assert.IsType<ProcessorFailureException>(failure).InnerException);
        Assert.Contains("retained replay source", reason.Message, StringComparison.Ordinal);
        Assert.Equal(new PinnedBalance(current.Declaration.Checkpoint, "7"), (await current.ReadAsync(ct)).Value);
        await using var oldBatch = await current.BeginAsync(new ProjectionBatchContext(current.Declaration.Checkpoint, liveCheckpoint), ct);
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

    /// <summary>An old worker cannot claim a successful idle pass after the native fence has moved.</summary>
    [Fact]
    public async Task ShouldRejectIdleOwnerGivenInterruptedActiveTakeover()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await broker.CreateClientAsync();
        await using var nextClient = await broker.CreateClientAsync();
        var pattern = EventStreamPattern.ForPattern("versioned-" + Uuid.CreateVersion4(), "orders");
        var identity = new ProjectorIdentity("orders", pattern).ForVersion(1);
        var first = new VersionedOrdersRepository(client.Kv, identity);
        var manifestRoute = FitzKvCheckpoints.VersionRoute(VersionedOrdersRepository.Route, identity.Checkpoint);
        var next = new VersionedOrdersRepository(new InterruptManifestCommit(nextClient.Kv, manifestRoute, false), identity);
        var source = new InMemoryEventStore();
        var runner = new ProjectorRunner(source);
        var options = new ProjectionRunOptions { VersionOwner = new ProjectionVersionOwner() };
        var checkpoint = await runner.RunAsync(Bind(first), ProjectionCheckpoint.Start, options, ct);
        var nextOwner = new ProjectionVersionOwner();
        var nextVersion = (IVersionedProjectionStore)next;
        var interrupted = await Record.ExceptionAsync(() =>
            nextVersion.PrepareVersionAsync(identity.Checkpoint, 1, nextOwner, source, ct).AsTask());

        // Act
        var idle = await Record.ExceptionAsync(() => runner.RunAsync(Bind(first), checkpoint, options, ct).AsTask());
        var oldActivation = await Record.ExceptionAsync(() =>
            ((IVersionedProjectionStore)first).ActivateVersionAsync(checkpoint, true, ct).AsTask());

        // Assert
        Assert.Equal("Manifest commit interrupted.", Assert.IsType<IOException>(interrupted).Message);
        Assert.IsType<ProjectionConcurrencyException>(idle);
        Assert.IsType<ProjectionConcurrencyException>(oldActivation);
        Assert.Equal(identity.Checkpoint, (await first.ReadAsync(ct)).Value.Identity);
    }

    /// <summary>A retry recovers publication whether the manifest write committed before its response was lost.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRecoverPublicationGivenInterruptedActivation(bool commitManifest)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await broker.CreateClientAsync();
        await using var nextClient = await broker.CreateClientAsync();
        var pattern = EventStreamPattern.ForPattern("versioned-" + Uuid.CreateVersion4(), "orders");
        var declaration = new ProjectorIdentity("orders", pattern);
        var v1 = declaration.ForVersion(1);
        var v2 = declaration.ForVersion(1, generation: 2);
        var current = new VersionedOrdersRepository(client.Kv, v1);
        var manifestRoute = FitzKvCheckpoints.VersionRoute(VersionedOrdersRepository.Route, v2.Checkpoint);
        var interceptor = new InterruptManifestCommit(nextClient.Kv, manifestRoute, commitManifest, armed: false);
        var candidate = new VersionedOrdersRepository(interceptor, v2, adjustment: 10);
        var events = new InMemoryEventStore();
        await events.AppendAsync(new EventStreamAddress(pattern.Realm, "orders", "one"), 0,
            [DomainEventSeed.Attach(new ValueChanged(7), Uuid.CreateVersion4(), 1)], ct);
        var runner = new ProjectorRunner(events);
        var currentCheckpoint = await runner.RunAsync(Bind(current), ProjectionCheckpoint.Start, ct: ct);
        var options = new ProjectionRunOptions
        {
            VersionOwner = new ProjectionVersionOwner(),
            ObserveStage = stage =>
            {
                if (stage == "activate_version")
                    interceptor.Arm();
            }
        };

        // Act
        var interrupted = await Record.ExceptionAsync(() =>
            runner.RunAsync(Bind(candidate), ProjectionCheckpoint.Start, options, ct).AsTask());
        var beforeRetry = (await current.ReadAsync(ct)).Value;
        var oldBatch = await Record.ExceptionAsync(async () =>
        {
            await using var batch = await current.BeginAsync(new ProjectionBatchContext(v1.Checkpoint, currentCheckpoint), ct);
        });
        var durable = await candidate.LoadCheckpointAsync(v2.Checkpoint, ct);
        await ((IVersionedProjectionStore)candidate).ActivateVersionAsync(durable, true, ct);

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(interrupted);
        Assert.Equal("Manifest commit interrupted.", Assert.IsType<IOException>(failure.InnerException).Message);
        Assert.Equal(commitManifest ? new PinnedBalance(v2.Checkpoint, "17") : new PinnedBalance(v1.Checkpoint, "7"), beforeRetry);
        Assert.IsType<ProjectionConcurrencyException>(oldBatch);
        Assert.Equal(currentCheckpoint, durable);
        Assert.Equal(new PinnedBalance(v2.Checkpoint, "17"), (await current.ReadAsync(ct)).Value);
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
        internal static readonly ReadOnlyMemory<byte> Key = "balance"u8.ToArray();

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

        public async IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamPattern pattern,
            EventCursor cursor,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct
        )
        {
            await foreach (var prior in original.ReadAsync(pattern, cursor, ct))
            {
                yield return prior.Stream == record.Stream && prior.ResourceOffset == record.ResourceOffset
                    ? record with { NextCursor = prior.NextCursor } : prior;
            }
        }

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

    sealed class InterruptManifestCommit(IKvClient inner, string manifestRoute, bool commitManifest, bool armed = true) : IKvClient
    {
        int _armed = armed ? 1 : 0;

        public void Arm() => Volatile.Write(ref _armed, 1);

        public async Task<IKvTransaction> BeginAsync(string route, KvMode mode = KvMode.ReadWrite, CancellationToken ct = default)
        {
            var transaction = await inner.BeginAsync(route, mode, ct);
            return route == manifestRoute && mode == KvMode.ReadWrite && Interlocked.Exchange(ref _armed, 0) == 1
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
