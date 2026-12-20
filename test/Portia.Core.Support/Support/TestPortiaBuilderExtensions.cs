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

    public static PortiaBuilder AddTestProjector<TProjector>(
        this PortiaBuilder builder,
        CheckpointIdentity identity,
        Action<WorkloadOptions>? configure = null
    )
        where TProjector : class, IProjector =>
        typeof(TProjector) == typeof(TestProjector)
            ? builder.AddProjector<TProjector, ITestProjectionRepository>(new ProjectorIdentity(identity), configure)
            : builder.AddProjector<TProjector, IProjectionStore>(new ProjectorIdentity(identity), configure);
}
