namespace Cntryl.Portia;

sealed class WelcomeReactor(IRequestBus bus) : IReactorHandler<UserCreated>
{
    public const string Name = "welcome-reactor";

    public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("test", "users");

    public static EventStreamPattern TenantSource { get; } = EventStreamPattern.ForTenant("users");

    /// <summary>Builds the runnable processor over a handler, as hosting does for the registered reactor.</summary>
    public static Reactor Create(
        WelcomeReactor handler,
        IProjectionCheckpointStore? checkpoints = null,
        EventStreamPattern? source = null
    ) => TestProcessors.Reactor(handler, checkpoints ?? new InMemoryProjectionCheckpointStore(), source ?? Source, Name);

    public Uuid? LastEventId { get; private set; }
    public string? LastStreamRealm { get; private set; }
    public List<string> StreamResources { get; } = [];

    public ValueTask<Result> HandleAsync(IReactorContext<UserCreated> context, CancellationToken ct)
    {
        LastEventId = context.Trigger.Metadata.EventId;
        LastStreamRealm = context.Source.Stream.Realm;
        StreamResources.Add(context.Source.Stream.Resource);
        return bus.SendAsync(new SendWelcomeEmail(context.Trigger.UserId), context, ct);
    }
}
