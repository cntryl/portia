namespace Cntryl.Portia;

/// <summary>Registers typed projectors over their ordinary test write ports.</summary>
public static class TestPortiaBuilderExtensions
{
    public static PortiaBuilder AddTestProjector<TProjector>(
        this PortiaBuilder builder,
        string name,
        EventStreamPattern source,
        Action<WorkloadOptions>? configure = null
    )
        where TProjector : class, IProjector =>
        builder.AddTestProjector<TProjector>(new CheckpointIdentity(name, source), configure);

    public static PortiaBuilder AddTestProjector<TProjector, TWritePort>(
        this PortiaBuilder builder,
        ProjectorIdentity identity,
        Action<WorkloadOptions>? configure = null
    )
        where TProjector : class, IProjector
        where TWritePort : class
    {
        foreach (var eventType in ProjectorDispatch<TProjector>.EventTypes)
            _ = builder.AddEventStreamSource(eventType, identity.Checkpoint.Pattern);

        return builder.AddProjector<TProjector, TWritePort>(identity, configure);
    }

    public static PortiaBuilder AddTestProjector<TProjector>(
        this PortiaBuilder builder,
        CheckpointIdentity identity,
        Action<WorkloadOptions>? configure = null
    )
        where TProjector : class, IProjector =>
        typeof(TProjector) == typeof(TestProjector)
            ? builder.AddTestProjector<TProjector, ITestProjectionRepository>(new ProjectorIdentity(identity), configure)
            : builder.AddTestProjector<TProjector, IProjectionStore>(new ProjectorIdentity(identity), configure);
}
