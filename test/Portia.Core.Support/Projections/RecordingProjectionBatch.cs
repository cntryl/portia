namespace Cntryl.Portia;

public sealed class RecordingProjectionBatch(
    TestProjection projection,
    List<EventCursor> committedCursors,
    Action<ProjectionCheckpoint> saveCheckpoint) : IProjectionBatch
{
    public TestProjection Projection { get; } = projection;

    public ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        committedCursors.Add(checkpoint.Cursor);
        saveCheckpoint(checkpoint);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
