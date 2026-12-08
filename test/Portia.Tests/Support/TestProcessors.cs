namespace Cntryl.Portia;

/// <summary>Builds Portia's internal projector and reactor over typed application handlers, as hosting does.</summary>
static class TestProcessors
{
    public static Projector Projector<T>(T application, IProjectionStore store, EventStreamPattern source, string name)
        where T : class, IProjector
        => ProjectorDispatch<T>.Create(application, store, name, source);

    public static Reactor Reactor<T>(
        T application,
        IProjectionCheckpointStore checkpoints,
        EventStreamPattern source,
        string name
    )
        where T : class, IReactor
        => ReactorDispatch<T>.Create(application, checkpoints, name, source);
}
