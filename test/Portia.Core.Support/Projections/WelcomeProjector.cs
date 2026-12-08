namespace Cntryl.Portia;

// AddProjector activates projectors with their store; this fixture records into a list, so the store is optional.
sealed class WelcomeProjector(List<Uuid> users, IProjectionStore? store = null) : IProjectorHandler<UserCreated>
{
    /// <summary>The store AddProjector supplied, if any.</summary>
    public IProjectionStore? Store { get; } = store;

    public const string Name = "welcome-projector";

    public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("test", "users");

    public static EventStreamPattern TenantSource { get; } = EventStreamPattern.ForTenant("users");

    /// <summary>Builds the runnable processor over a store, as hosting does for the registered projector.</summary>
    public static Projector Create(
        WelcomeProjector handler,
        IProjectionStore store,
        EventStreamPattern? source = null
    ) => TestProcessors.Projector(handler, store, source ?? Source, Name);

    public List<string> StreamResources { get; } = [];

    public ValueTask<Result> HandleAsync(IProjectorContext<UserCreated> context, CancellationToken ct)
    {
        StreamResources.Add(context.Source.Stream.Resource);
        users.Add(context.Trigger.UserId);
        return ValueTask.FromResult(Result.Success);
    }
}
