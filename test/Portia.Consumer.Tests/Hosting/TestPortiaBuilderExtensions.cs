namespace Cntryl.Portia.Consumer;

/// <summary>Registers typed consumer projectors over the account repository the test host composed.</summary>
static class TestPortiaBuilderExtensions
{
    public static PortiaBuilder AddTestProjector<TProjector>(
        this PortiaBuilder builder,
        string name,
        EventStreamPattern source,
        Action<WorkloadOptions>? configure = null
    )
        where TProjector : class, IProjector =>
        builder.AddProjector<TProjector, IAccountRepository>(new CheckpointIdentity(name, source), configure);
}
