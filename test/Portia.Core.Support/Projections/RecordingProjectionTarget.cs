namespace Cntryl.Portia;

public sealed class RecordingProjectionTarget : ITestProjectionRepository
{
    ProjectionCheckpoint _checkpoint;

    public List<ProjectionBatchContext> Contexts { get; } = [];

    public List<EventCursor> CommittedCursors { get; } = [];

    public TestProjection Projection { get; } = new();

    public int CheckpointLoads { get; private set; }

    internal Action? BeforeBegin { get; init; }

    public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(
        CheckpointIdentity identity,
        CancellationToken ct = default
    )
    {
        ct.ThrowIfCancellationRequested();
        CheckpointLoads++;
        return ValueTask.FromResult(_checkpoint);
    }

    public ValueTask<IProjectionBatch> BeginAsync(
        ProjectionBatchContext context,
        CancellationToken ct = default
    )
    {
        ct.ThrowIfCancellationRequested();
        Contexts.Add(context);
        BeforeBegin?.Invoke();
        return ValueTask.FromResult<IProjectionBatch>(
            new RecordingProjectionBatch(Projection, CommittedCursors, checkpoint => _checkpoint = checkpoint));
    }
}
