namespace Cntryl.Portia;

/// <summary>Builds Portia's internal projector and reactor over typed handlers, as hosting does.</summary>
static class BenchmarkProcessors
{
    public static Projector Projector<T>(T application, IProjectionStore store, EventStreamPattern source, string name)
        where T : class, IProjector
        => ProjectorDispatch<T>.Create(application, store, new CheckpointIdentity(name, source));

    public static Reactor Reactor<T>(
        T application,
        IProjectionCheckpointStore checkpoints,
        EventStreamPattern source,
        string name
    )
        where T : class, IReactor
        => ReactorDispatch<T>.Create(application, checkpoints, name, source);
}
