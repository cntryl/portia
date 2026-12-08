using System.Runtime.CompilerServices;

namespace Cntryl.Portia;

/// <summary>Manual execution rejects projection generations before any reactor work begins.</summary>
public sealed class ManualReactorRebuildTests
{
    /// <summary>Neither reactor shape can silently run a projection rebuild against live effects and progress.</summary>
    /// <param name="batch">Whether the manually driven component handles a batch.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRejectRunGivenRebuildGenerationBeforeReadingOrApplyingEffects(bool batch)
    {
        // Arrange
        var reader = new RecordingReader();
        var checkpoints = new RecordingCheckpoints();
        var effects = new List<Uuid>();

        // Act
        var reactor = batch
            ? TestProcessors.Reactor(new RecordingBatchReactor(effects), checkpoints, Source, nameof(RecordingBatchReactor))
            : TestProcessors.Reactor(new RecordingReactor(effects), checkpoints, Source, nameof(RecordingReactor));

        // Assert
        _ = await Assert.ThrowsAsync<ArgumentException>(() => new ReactorRunner(reader).RunPassAsync(
            reactor, ProjectionCheckpoint.Start, new ProjectionRunOptions { RebuildId = "candidate" }, TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(0, reader.Reads);
        Assert.Empty(effects);
        Assert.Equal(0, checkpoints.Writes);
    }

    /// <summary>Both manually driven reactor shapes continue to handle events against live progress.</summary>
    /// <param name="batch">Whether the manually driven component handles a batch.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldHandleLiveEventsGivenNoRebuildGeneration(bool batch)
    {
        // Arrange
        var reader = new RecordingReader();
        var checkpoints = new RecordingCheckpoints();
        var effects = new List<Uuid>();
        var reactor = batch
            ? TestProcessors.Reactor(new RecordingBatchReactor(effects), checkpoints, Source, nameof(RecordingBatchReactor))
            : TestProcessors.Reactor(new RecordingReactor(effects), checkpoints, Source, nameof(RecordingReactor));

        // Act
        var checkpoint = await new ReactorRunner(reader).RunPassAsync(
            reactor, ProjectionCheckpoint.Start, ProjectionRunOptions.Default, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, reader.Reads);
        _ = Assert.Single(effects);
        Assert.Equal(1, checkpoints.Writes);
        Assert.Equal("1", checkpoint.Cursor.Value);
    }

    sealed class RecordingReader : IDomainEventReader
    {
        internal int Reads { get; private set; }

        public async IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamAddress stream,
            ulong fromOffset,
            [EnumeratorCancellation] CancellationToken ct
        )
        {
            Reads++;
            ct.ThrowIfCancellationRequested();
            await Task.CompletedTask;
            yield break;
        }

        public async IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamPattern pattern,
            EventCursor cursor,
            [EnumeratorCancellation] CancellationToken ct = default
        )
        {
            Reads++;
            ct.ThrowIfCancellationRequested();
            var id = Uuid.CreateVersion4();
            var change = new ValueChanged(1);
            change.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), id, 1, DateTimeOffset.UtcNow));
            await Task.CompletedTask;
            yield return new DomainEventRecord(new EventStreamAddress("test", "reactors", id.ToString()),
                change, 0, new EventCursor("1"));
        }
    }

    sealed class RecordingCheckpoints : IProjectionCheckpointStore, IConditionalProjectionCheckpointStore
    {
        internal int Writes { get; private set; }

        public ValueTask<ProjectionCheckpoint> LoadAsync(CheckpointIdentity identity, CancellationToken ct = default)
            => ValueTask.FromResult(ProjectionCheckpoint.Start);

        public ValueTask SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct = default
        )
        {
            Writes++;
            return ValueTask.CompletedTask;
        }

        public ValueTask SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint expected,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct = default
        )
        {
            ct.ThrowIfCancellationRequested();

            if (expected != ProjectionCheckpoint.Start)
                throw new ProjectionConcurrencyException("stale checkpoint");

            Writes++;
            return ValueTask.CompletedTask;
        }
    }

    static readonly EventStreamPattern Source = EventStreamPattern.ForPattern("test", "reactors");

    [Discriminator("manual-reactor-observed", 1)]
    internal sealed record Observed : DomainEvent;

    internal sealed class RecordingReactor(List<Uuid> effects) : IReactorHandler<Observed>
    {
        public ValueTask<Result> HandleAsync(IReactorContext<Observed> context, CancellationToken ct)
        {
            effects.Add(context.Source.Event.Metadata.EventId);
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class RecordingBatchReactor(List<Uuid> effects) : IBatchReactorHandler<Observed>
    {
        public ValueTask<Result> HandleAsync(IReadOnlyList<IReactorContext<Observed>> contexts, CancellationToken ct)
        {
            effects.AddRange(contexts.Select(context => context.Source.Event.Metadata.EventId));
            return ValueTask.FromResult(Result.Success);
        }
    }
}
